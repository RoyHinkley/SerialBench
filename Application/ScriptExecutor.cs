using SerialCommunications.Serial;

namespace SerialBench.Application;

public sealed record ScriptResult(bool Succeeded, int? Line, string Message);

/// <summary>Run on the controller owner context. The host must exclude interactive operations
/// and journal replacement until RunAsync returns. Cancellation does not cancel native operations.</summary>
public sealed class ScriptExecutor(TerminalController controller)
{
    private int running;
    public bool Running => Volatile.Read(ref running) != 0;

    public async Task<ScriptResult> RunAsync(IReadOnlyList<ScriptCommand> commands,
        CancellationToken cancellationToken = default, string? scriptName = null, Action<string>? reportProgress = null)
    {
        if (Interlocked.Exchange(ref running, 1) != 0)
            throw new InvalidOperationException("A script is already running.");

        ReceiveExpectation? expectation = null;
        int? expectationLine = null;
        int expectationMilliseconds = 0;
        bool expectationReported = false;
        ScriptCommand? current = null;
        var initial = controller.JournalState;
        var reader = controller.Journal;
        var gate = new object();
        void Receive(ReceivedData data)
        {
            lock (gate) expectation?.Observe(data.PayloadBytes.Span);
        }
        controller.DataReceived += Receive;
        try
        {
            void Check()
            {
                if (expectation is { } pending && !expectationReported && pending.Completion.IsCompleted)
                {
                    expectationReported = true;
                    if (pending.Completion.IsCompletedSuccessfully)
                        controller.RecordDiagnostic($"Line {expectationLine}: EXPECT satisfied.");
                    else if (pending.Completion.IsFaulted)
                        controller.RecordDiagnostic($"Line {expectationLine}: EXPECT timed out after {expectationMilliseconds} ms.", true);
                    else
                        controller.RecordDiagnostic($"Line {expectationLine}: EXPECT cancelled.");
                }
                cancellationToken.ThrowIfCancellationRequested();
                var state = controller.JournalState;
                if (state.Lifecycle != JournalLifecycle.Recording || !state.Complete ||
                    state.DroppedCount != initial.DroppedCount || !ReferenceEquals(reader, controller.Journal))
                    throw new InvalidOperationException("Journal unavailable, replaced or incomplete.", state.Failure);
                if (expectation?.Completion.IsFaulted == true)
                    throw new InvalidOperationException($"EXPECT on line {expectationLine} timed out after {expectationMilliseconds} ms.",
                        expectation.Completion.Exception!.GetBaseException());
            }

            // Keep ownership until an already submitted operation completes. Observe failures
            // during the wait, but do not abandon the operation or claim it was cancelled.
            async Task<T> ObserveOperation<T>(Task<T> operation, Func<T, string> describe)
            {
                Exception? interruption = null;
                while (!operation.IsCompleted)
                {
                    try { Check(); }
                    catch (Exception e) { interruption ??= e; }
                    await Task.WhenAny(operation, Task.Delay(20));
                }
                var result = await operation;
                if (interruption is not null)
                    throw new InvalidOperationException($"{interruption.Message} Interrupted operation outcome: {describe(result)}.", interruption);
                try { Check(); }
                catch (Exception e)
                {
                    throw new InvalidOperationException($"{e.Message} Operation outcome: {describe(result)}.", e);
                }
                return result;
            }

            async Task ObserveWait(Task task)
            {
                while (!task.IsCompleted)
                {
                    Check();
                    await Task.WhenAny(task, Task.Delay(20));
                }
                Check();
                await task;
                Check();
            }

            Check();
            controller.RecordDiagnostic(scriptName is null ? "Script started." : $"Script started: {scriptName}");
            foreach (var command in commands)
            {
                current = command;
                Check();
                var progress = $"Line {command.Line}: {(command.SourceText.Length == 0 ? command.GetType().Name.ToUpperInvariant() : command.SourceText)}";
                controller.RecordDiagnostic(progress);
                reportProgress?.Invoke(progress);
                switch (command)
                {
                    case ScriptCommand.Set set:
                        controller.ApplySetting(set.Setting);
                        break;
                    case ScriptCommand.Connect:
                        if (!await ObserveOperation(controller.ConnectAsync(), result => result.ToString()))
                            throw new InvalidOperationException("Connect failed.");
                        break;
                    case ScriptCommand.Disconnect:
                        if (!await ObserveOperation(controller.DisconnectAsync(), result => result.ToString()))
                            throw new InvalidOperationException("Disconnect failed.");
                        break;
                    case ScriptCommand.Send send:
                        var result = await ObserveOperation(controller.SendAsync(send.Payload.ToArray()),
                            outcome => $"status={outcome.Status}, writeRequested={outcome.WriteRequested}");
                        if (result.Status != TransmissionStatus.Written)
                            throw new InvalidOperationException($"Send {result.Status}; writeRequested={result.WriteRequested}.", result.Failure);
                        break;
                    case ScriptCommand.Wait wait:
                        using (var delayCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                        {
                            try { await ObserveWait(Task.Delay(wait.Milliseconds, delayCancellation.Token)); }
                            finally { delayCancellation.Cancel(); }
                        }
                        break;
                    case ScriptCommand.Expect expect:
                        lock (gate)
                        {
                            if (expectation is not null) throw new InvalidOperationException("EXPECT already outstanding.");
                            expectationLine = expect.Line;
                            expectationMilliseconds = expect.Milliseconds;
                            expectationReported = false;
                            expectation = new ReceiveExpectation(expect.Payload.Span,
                                TimeSpan.FromMilliseconds(expect.Milliseconds), cancellationToken);
                        }
                        break;
                    case ScriptCommand.Await:
                        if (expectation is null) throw new InvalidOperationException("No outstanding EXPECT.");
                        await ObserveWait(expectation.Completion);
                        lock (gate)
                        {
                            expectation.Dispose();
                            expectation = null;
                            expectationLine = null;
                        }
                        break;
                    case ScriptCommand.Mark mark:
                        controller.RecordDiagnostic(mark.Message);
                        break;
                    default:
                        throw new InvalidOperationException("Unknown script command.");
                }
                Check();
            }
            if (expectation is not null) throw new InvalidOperationException("Unawaited EXPECT.");
            controller.RecordDiagnostic("Script completed.");
            Check();
            return new ScriptResult(true, null, "Script completed.");
        }
        catch (Exception e)
        {
            var expectationFailed = expectation?.Completion.IsFaulted == true;
            var message = cancellationToken.IsCancellationRequested && (e is OperationCanceledException || e.InnerException is OperationCanceledException)
                ? current is null ? "Script stopped by user." : $"Script stopped by user at line {current.Line} ({current.GetType().Name.ToUpperInvariant()})."
                : expectationFailed
                ? $"Script stopped: Line {expectationLine} (EXPECT) timed out after {expectationMilliseconds} ms during line {current?.Line} ({current?.GetType().Name.ToUpperInvariant()})."
                : current is null ? $"Script stopped: {e.Message}" :
                    $"Script stopped at line {current.Line} ({current.GetType().Name.ToUpperInvariant()}): {e.Message}";
            if (e.Message.Contains("operation outcome:", StringComparison.OrdinalIgnoreCase))
                message += $" {e.Message}";
            if (expectation is not null && !expectationReported)
                controller.RecordDiagnostic($"Line {expectationLine}: EXPECT abandoned at script termination.");
            controller.RecordDiagnostic(message, true);
            return new ScriptResult(false, current?.Line, message);
        }
        finally
        {
            controller.DataReceived -= Receive;
            lock (gate)
            {
                expectation?.Dispose();
                expectation = null;
            }
            Volatile.Write(ref running, 0);
        }
    }
}
