using System.Diagnostics;

namespace SerialBench.Application;

/// <summary>One outstanding expectation, retained until awaited or disposed.
/// Observe only consumer-delivered payloads, never journal or trace records.</summary>
public sealed class ReceiveExpectation : IDisposable
{
    private readonly object gate = new();
    private readonly byte[] expected;
    private readonly long started;
    private readonly TimeSpan timeout;
    private readonly CancellationTokenSource lifetime = new();
    private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task monitor;
    private bool disposed;

    public ReceiveExpectation(ReadOnlySpan<byte> payload, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (timeout <= TimeSpan.Zero || timeout.TotalMilliseconds > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(timeout));
        expected = payload.ToArray();
        this.timeout = timeout;
        started = Stopwatch.GetTimestamp();
        monitor = MonitorAsync(cancellationToken);
    }

    public Task Completion => completion.Task;

    public void Observe(ReadOnlySpan<byte> payload)
    {
        lock (gate)
        {
            if (disposed || completion.Task.IsCompleted) return;
            if (Stopwatch.GetElapsedTime(started) >= timeout)
                completion.TrySetException(new TimeoutException("Receive expectation timed out."));
            else if (payload.SequenceEqual(expected))
                completion.TrySetResult();
        }
    }

    private async Task MonitorAsync(CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
        try
        {
            await completion.Task.WaitAsync(timeout, linked.Token).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            lock (gate) completion.TrySetException(new TimeoutException("Receive expectation timed out."));
        }
        catch (OperationCanceledException)
        {
            lock (gate) completion.TrySetCanceled(linked.Token);
        }
        catch (Exception) when (completion.Task.IsFaulted)
        {
            // The completion task retains the original failure for the executor.
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            completion.TrySetCanceled();
        }
        lifetime.Cancel();
        // Dispose the source only after the monitor has released its linked registration.
        _ = monitor.ContinueWith(_ => lifetime.Dispose(), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }
}
