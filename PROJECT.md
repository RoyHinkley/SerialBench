# SerialBench project notes

> Development handoff for unresolved work and easy-to-lose constraints. Settled user-facing behavior belongs in code, tests, XML documentation, and README.md; completed history belongs in Git.

## Project boundary and working layout

SerialBench is an interactive serial communications investigation/diagnostic application. `SerialCommunications` is the reusable communications foundation. SerialBench is a new application developed directly against `SerialChannel`, and a practical application-development test bed for the library. Do not depend on the transitional HACS-owned `SerialDevice` adapter; it should ultimately be eliminated in HACS.

Ordinary `SerialBench.sln` defaults to the exact SerialCommunications NuGet package version 0.0.0-dev.267 (manual library workflow #267, temporary artifact; replace with first formal release). The user confirmed all 58 tests passed in explicit package mode. Obtain the package from the library workflow artifact and register a local NuGet source. For concurrent source development, keep sibling repositories and open `SerialBench.Development.sln`, which selects the source reference by solution name; command-line builds can explicitly set `-p:UseSerialCommunicationsSource=true` or false. Verify VS dependency selection in both solutions. CI explicitly selects source mode and checks out the sibling until a durable release package is available; later qualify package-mode CI and release deployment. No package binaries committed.

`SerialCommunications` owns faithful serial mechanisms: port configuration, transport lifecycle/recovery, connection intent/state, pacing, receive acquisition, framing/checking, byte-oriented delivery, diagnostics, telemetry, and reusable byte/check helpers. SerialBench owns interactive presentation, command entry/history, configuration editing, persistence/profiles, session-recording policy, diagnostic presentation/filtering, UX, and deployment behavior. Instrument consumers own command/response meaning.

Keep connection intent, transport availability, and communications health independent. Make direct use of `SerialChannel` straightforward; application difficulties that reveal reusable communications gaps should be corrected in the library, rather than duplicating its mechanisms in SerialBench. Keep application-specific policy and presentation here.

## Agreed design rules

- `ReceivedData` is authoritative byte-oriented evidence. Text decoding and presentation belong to SerialBench; recording and visual rendering are derivatives and must not alter or obscure the bytes.
- Live protocol changes apply at receive-message boundaries through the library's staged protocol settings.
- SerialBench exposes the complete `FrameLayout` model plus literal start/end sequences and optional message check. Its historical default is `PCE`, CRC-16, end `\x03`.
- SerialBench alone owns `ByteExpression`: printable ASCII literal; `\\`, `\r`, `\n`, `\t`; all other bytes `\xHH`; no octal. Arbitrary byte arrays round-trip exactly.
- `SerialChannelTelemetry.MessagesReceived` counts decoded/framed messages, including invalid messages suppressed from consumer delivery. `CheckFailures` is independent.
- A logical transmit trace is emitted only after the complete message has been written successfully.
- Subscriber exceptions are consumer faults, not communications errors; isolate them and report only as detailed diagnostics.
- `TraceFlags.Detail` and `TraceFlags.Noisy` are independent inclusion categories.
- Consumer dispatch remains asynchronous and deliberately unbounded. Bounded admission belongs above the faithful communications layer.
- Deliberate transport cycling uses `Disconnect()` / `Connect()`; communications-health failures do not imply transport loss.
- Request/response orchestration stays above `SerialCommunications`.
- Configuration ownership is split by role: reusable library snapshots below, live editing/persistence/profiles/UI defaults in SerialBench.
- Receive decoder/framer/pump/dispatch types remain implementation details. Message-check calculations remain reusable public mechanisms.

## Current checkpoint: live journal and hardware qualification

SerialBench connects directly to SerialChannel and retains one channel across explicit disconnect/reconnect and recovery, preserving abandoned-session accounting. Legacy RTS Toggle requires an explicit replacement choice. The library's optional `NotificationDeliveryCompleted` task permits a bounded application-side drain after channel disposal; the library itself never waits for arbitrary subscribers.

The unpublished 1.0 journal format was revised in place by agreement, with no migration of the provisional format. See README and SessionStore for the actual layout. Capture Trace and Error as complementary observations, once, with source timestamps, endpoint and flags. Tx/Rx use exact source-frame snapshots, not reparsed or reconstructed bytes; invalid/suppressed candidates are preserved. Other observations retain the library's rendered diagnostic and classification. Filters operate only on the view. No second diagnostic sink or independent Received history. The autonomous journal writer owns append, publication and file lifecycle; presentation reads published evidence independently of library dispatchers and the writer. A recording failure stops admission and remains visible; opening the same failed journal or implicitly clearing a newly discovered failure is not recovery.

**Next:** validate the live SerialBench integration using the Windows COM6/COM7 pair; all 31 independent SerialCommunications hardware tests passed, and the subsequent focused close-hang investigation and strengthened physical-loss transmit test are complete. Check actual Tx/Rx wire evidence, framing/check failures and suppression, connection state/recovery and closing diagnostics, deliberate disconnect during unavailability, retrospective filtering, session switch/reopen, and recording-failure visibility. Windows Release CI passed 58/58 hardware-independent tests at `477c864`; the user also confirmed a successful local build and 58/58 tests at documentation revision `5a9edce`. These tests cover journal/application mechanisms, not GUI behavior or physical hardware. Do not require GUI completion for focused hardware tests. The completed close-hang investigation is documented in SerialCommunications PROJECT.md. A quarantined Close can prevent even standalone process termination despite bounded channel Dispose; Task Manager End Task did not resolve the standalone hang. Port enumeration and application restart do not establish port usability; safe USB intervention may be necessary. Verify that shutdown housekeeping and journal flush do not depend on successful native closure, and that operator diagnostics identify the timed-out operation and possible intervention, not a presumed vendor/driver defect. Do not run the opt-in hang scenario automatically. RTS is now unknown when owned by hardware handshaking; verify the gray RTS indication and independent CTS display. Windows Release CI at `d5f8a1a` passed 58/58 tests.

### Scripted hardware qualification (current work)

Manual COM6/COM7 baseline passed bidirectional ASCII/binary payload transmission and PE delimiter framing. Remaining qualification will benefit from reusable external text scripts rather than manually entering each transaction.

Initial TerminalController extraction committed in b170f35 and GUI migration in aa1ae10; build/regression validation pending. Controller owns channel creation, connection operations, send admission, timing/protocol application, configuration diagnostics, trace capture and bounded shutdown. Window retains presentation only; the autonomous journal writer owns capture and file lifecycle. Further work: explicit connect/disconnect operations, physical-setting enforcement independent of UI, asynchronous send completion, receive expectations and script executor. GUI and script executor are peer consumers of UI-independent application operations. Configuration names, types, values, defaults, validation and application semantics are independent of Avalonia; UI owns terminology and presentation only. Physical settings are locked while connection intent is active; timing and protocol retain live application semantics. Review current SerialCommunications API, including ConnectAsync; use newer features where beneficial and qualify package/source dependency accordingly.

Initial linear script commands: SET, CONNECT, DISCONNECT, SEND, WAIT, EXPECT, AWAIT, MARK. Blank lines and whole-line comments (first non-whitespace character #) ignored; no inline comments. Parse and validate entire script before execution; no variables, expressions, loops, branches, subroutines or inclusion. Sequential execution, errors identify script line and terminate, operator cancellation supported. SEND and EXPECT use existing ByteExpression. WAIT and mandatory EXPECT timeout use milliseconds. EXPECT arms a nonblocking byte-exact match on future consumer-delivered payloads only (not journal/Trace or suppressed messages); AWAIT joins the expectation, including an already completed match. One outstanding expectation until AWAIT; timeout terminates execution even before AWAIT; termination cancels outstanding expectation. Arm before SEND to avoid response race. Nonmatching messages continue normal recording. MARK inserts a journal diagnostic. Exact grammar and runtime integration remain to be implemented and tested. Keep README current at functional milestones.

### Session indexing, recovery, and lifetime

The journal is authoritative; rebuild disposable indexes (all events, non-suppressed Rx, filtered Trace) on open. No persisted event IDs, Tx secondary index, per-record checksum, error correction or resynchronization search. Only an obviously incomplete final append may be truncated; preserve structural corruption for possible recovery. No separate historical/read-only mode or Close operation is required. New/Open select the current writable journal; browsing alone does not append. Do not prune session files automatically.

Publish to the OS file cache at an empty queue, the staging limit, or approximately 50 ms under continuous load. No per-record physical-media flush is required; loss to machine failure remains possible.

### Communications and Trace semantics

Communications answers: "What conversation took place with the instrument?" Received presentation is semantic and uncluttered: payload only, with Text and Hex as alternate projections of exactly the same stored bytes.

Trace answers: "What actually happened in the communications machinery?" It includes Tx and Rx wire evidence plus diagnostics such as acquired/discarded bytes, framing/check results, timeouts, connection transitions, errors, and configuration changes. Raw/framing bytes should be unambiguous hex. Diagnostic text is recorded exactly as supplied rather than reinterpreted later.

Both views are projections of one chronological session sequence; neither owns history. Cross-view navigation may later use the common event ordinal.

Normal displayed timestamps use `HH:mm:ss.fff`; the journal retains full 100 ns UTC tick precision.

### Bounded presentation windows

Live views stage bounded windows and expose provisional Older/Newer/Latest controls. Replace these with seamless local scrolling and exact refresh anchoring after manual GUI validation; do not regard the current approximation as final UX. Verify visible-position preservation when following stops, filter/format/wrap changes and window refills. Measure capture backlog, UI latency and large-file behavior before tuning or introducing further machinery.

The session journal, not the Avalonia TextBox, owns history. Each view keeps only a bounded record buffer behind the scenes and renders that relatively small buffer to a string assigned to an ordinary TextBox.

Received keeps a window of Rx records and renders payloads as either strict hex bytes or canonical `ByteExpression` text. Trace keeps a window of all event types and has one diagnostic/wire-oriented rendering path. Changing Text/Hex, Word Wrap, or the staged range rebuilds only the current bounded string. These operations and window refills must feel instantaneous; tune the working-set sizes empirically to preserve that requirement.

Do not impose a rigid target size that causes churn during ordinary appending. A buffer may contain zero records and should be allowed to grow through a broad comfortable range before trimming/shifting. When the visible range approaches an edge, preserve useful overlap and fetch/render only the newly required records. Near file/session boundaries, naturally bias the window rather than insisting on exact centering.

Collect presentation tuning constants such as minimum/nominal/maximum retained records, fetch size, and edge clearance together in one internal class (for example `SessionPresentationLimits`). These are performance knobs, not file-format invariants, and changing them must not affect stored data.

Scrolling is local/pixel-oriented within the TextBox even though staging is record-oriented; records may span arbitrary numbers of rendered lines. The logical refresh anchor is `(projection record ordinal, payload byte offset)` plus any transient viewport offset needed by Avalonia to preserve apparent vertical position. This survives Text/Hex and Word Wrap changes without global rendered-line accounting.

Tail following is visibility-based: if the end of the last current record is visible when new material arrives, keep following and scroll enough to show the new end. If the end is not visible, capture continues but the viewport must not move. Do not infer tail-follow state merely from total record count or a nominal scrollbar position.

### Data Visualizer logging

The separate operator-controlled data log remains a live receive sink, not a session-file projection. Start/Stop affects future Rx messages only; no retrospective dump. Log received payload only, one record per Rx message, with actual reception timestamp. Trim leading/trailing whitespace, collapse internal whitespace runs to one literal TAB, prepend timestamp, and terminate normally. It is independent of Communications display mode; sent messages and session diagnostics are never included.

### Remaining Communications UX decisions

- Session history is authoritative; do not restore old Reset/Clear Communications/Trace semantics. Command history gets its own clear operation.
- Command history is currently capped at 100; make depth configurable and define exact recall/edit/replay behavior.
- Remove the old permanent CRC/check result field. Hovering the Send textbox should show the check bytes that would be generated for the current payload/configuration, in wire order as space-separated hex.
- The live check-failure indicator reflects whether the most recent receive candidate failed its check, including suppressed candidates. Valid or unchecked reception clears it; transmission, configuration, connection and journal changes do not. It is independent of journal recording and historical browsing. Physically verified.
- Keep gross connection/channel state visible during ordinary Communications use; verify the current intent/availability presentation.
- Drop predecessor counters from Communications. Channel telemetry may later appear as optional statistics with independent reset.

### Viewport qualification checkpoint

Interactive proof-in completed: live following, spare-space consumption, historical anchor preservation, automatic staging, resize, format/wrap/filter anchoring and hidden-tab arrivals. Temporary diagnostics and explicit staging buttons removed. Tail alignment uses absolute text height and physical-pixel rounding; hidden panes retain last valid geometry and defer presentation updates. No persistent follow-mode flag.

Deferred: integral rendered-line scrolling and filter-specific line alignment; global scrollbar navigation; aggregate rendered-character budget for unusually large records. Revisit hidden-pane rapid switching and presentation changes during final UI qualification. The Connect button can move under the pointer when its partly visible enclosing group scrolls into view; revisit after drawer redesign.

## Planned later work

### Phase 2 — configuration and workflow

Define named profiles / connection names and their lifecycle, persistence semantics, then redesign the configuration UI around that workflow. Use a flyout/drawer rather than permanently dedicating substantial main-window space to configuration; side-by-side instances establish the practical need. Check-specific option visibility and naming must follow the selected check method; hide check options when None is selected. Review Timing versus Transmit pacing terminology for clarity to unfamiliar operators. Do not design the pane first and force profiles into it.

Distinguish physical port settings, protocol/framing settings, genuine device-required transmit pacing, empirically tuned receive-silence values, and host-side polling/throttling policy. Device-required pacing belongs in communications configuration; host polling frequency does not.

### Phase 3 — diagnostics and general UX

Back-burner: revisit ByteExpression text presentation ergonomics (correct but clumsy for mixed escaped bytes and literal backslashes); preserve exact byte round-trip and unambiguous representation.

After terminal and configuration structures stabilize, clarify live diagnostics versus authoritative recording, reduce visual density, add contextual help/tooltips, improve terminology/labels, and perform product-facing naming cleanup, including the historical main-window title `Serial Port Terminal` -> `SerialBench`.

### Phase 4 — deployment

Validate self-contained Windows deployment on a clean machine and Linux deployment as appropriate: startup, dependencies, writable configuration/session locations, persistence, and serial-port access. Absent newly discovered defects or requirements, completion is the SerialBench 1.0 functional-completeness checkpoint.

## Related SerialCommunications work

Treat `SerialCommunications` as the direct foundation, not a frozen dependency; use development of SerialBench to identify and correct demonstrated reusable requirements. Track those requirements and physical qualification in its PROJECT.md. RTS Toggle was permanently dropped, not deferred. Use generic check terminology where the concept is not inherently CRC-specific.

Future asymmetric Tx/Rx framing may be useful for devices whose commands and responses differ. Do not implement it now, but keep the session taxonomy direction-neutral by retaining distinct Tx/Rx record types.

## Development rules

- Work directly on `main`; use small coherent commits and re-fetch files immediately before writing.
- Commit each tangible cohesive change, but group many such commits between user build/test checkpoints. Stop for build/test only after a substantial change.
- Keep communications behavior testable without Avalonia and GUI behavior in the application layer.
- Preserve characterized behavior while modernizing structure; correctness and explicit ownership/semantics outrank convenience.
- Avoid naive O(N²) work where scale can matter.
- Do not add speculative abstractions or configuration for imagined future devices.
- Proceed autonomously through coherent work; ask for user testing at useful checkpoints rather than after every commit.
- Do not claim tests ran unless they actually ran.


### Controller journal ownership checkpoint

The controller owns JournalWriter (replacing live use of SessionJournalCapture), ordered session creation/opening, publication, diagnostic admission and bounded shutdown. MainWindow's timer only observes published counts and renders its own projections. Windows Release source-mode CI now passes at the autonomous implementation checkpoint below.


### Autonomous journal implementation contract

- Controller owns an autonomous single writer; observation admission is reference-based, ordered, and independent of presentation. Channel Trace/Error evidence is retained read-only. Lifecycle controls share the ordered queue and are never discarded.
- Approximate ingress memory budget 64 MiB including record overhead; on overflow discard oldest queued observations to 75%, preserving controls and recording ordered discontinuities with count and timestamp range. Completeness loss remains observable. Interactive communications continue on overload or recording failure; scripts terminate on either, reporting command/line and known completion status, without automatic disconnect.
- Publish when queue empties, staging reaches 1 MiB, or sustained activity reaches 50 ms. Publication means readable from OS file cache, not physical durability. Optional PublishAsync is an ordered barrier for retained observations already accepted, not channel notification delivery.
- Journal shutdown independent of native channel closure: report pending phase after 1 s, report incomplete after 5 s and permit exit. Never concurrently close or flush a stalled writer.
- Public state snapshot: path, lifecycle state, failure, pending count/bytes, dropped count, published count, completeness. No public session identity. StateChanged for operationally significant changes, dispatched off writer; consumers poll published counts.
- Read-only indexed API: All, Ordinary, Detailed, Noisy, Received; count, read, range, event ordinal translation and lower-bound FindOrdinal (returns count if no successor). Never expose index collections. Lazy range enumeration captures published bounds and journal identity internally, reads independently without holding locks between iterations, and fails explicitly on replacement. Independent read handle; short index synchronization; no file I/O under index lock. Preserve journal 1.0 format and existing filter semantics.
- Presentation retains original authoritative ordinal across filter changes until actual navigation, avoiding anchor drift. No viewport or consumer selection state in journal.

### Autonomous journal implementation checkpoint

JournalWriter now runs on a dedicated background task with a reference-based queue, ordered Open/Publish requests, bounded oldest-observation trimming and in-place coalesced diagnostic gap markers. A gap marker is an ordinary error diagnostic in the existing format and is detected on reopening. DroppedCount is cumulative for the writer lifetime; Complete reflects current journal gaps, queued gaps and recording failure. The live UI obtains only a JournalReader; its projection windows and selection remain UI-thread-owned. The legacy synchronous capture/workspace/store methods remain for existing characterization tests, not live use. The UI polls the latest published invalid-Rx timestamp (including suppressed records) and count projections; no append callback runs UI code on the writer. Interactive serial operations no longer require a healthy recording. Explicit Open/New suspends presentation access while replacement is in progress. The controller reports a pending journal close at one second and permits exit after five seconds without concurrent disposal. Exact pixel-level filter anchoring remains part of the deferred viewport work; provisional browsing retains an authoritative ordinal through filter changes. New tests cover publication and switching, overload/reopen, concurrent published reads, and invalid replacement. Windows Release source-mode CI passed 62/62 tests at both bc55998 and 5695a72 (zero build errors; existing library XML documentation warnings). Local package-mode build and physical/GUI validation remain pending. The follow-up also handles journal replacement initiated outside the window and allows bounded shutdown during an outstanding Open.


### Script implementation checkpoint

Controller operations, configuration setter, receive expectation, parser and executor are implemented. Local validation reported 87 passing tests before UI integration. Script syntax: SET property value, CONNECT, DISCONNECT, SEND byte-expression, WAIT milliseconds, EXPECT timeout-milliseconds byte-expression, AWAIT, MARK text. Commands and property names are case-insensitive; payload whitespace is significant after the first delimiter.

The UI now selects and runs a script file, displays its result and provides Stop Script. During execution the configuration, session and both pane content containers are disabled; tab selection and journal updates remain available. Window closing cancels and awaits script termination before controller shutdown. No controller-level ownership arbitration is required. UI build and physical script qualification remain pending.

### Interactive qualification checkpoint

Local UI and scripting validation passed, including paired Ping/Pong, timeout and operator cancellation. Qualification pairs 01–03 completed normally on both ports; pair 04 completed after the observation interval with check failure indicated; explicit suppressed-payload journal inspection remains to be confirmed. RUN is deferred; concatenate and synchronize via payloads if necessary. Revised script ownership policy: configuration, connection and session controls remain locked; manual command entry/transmission and journal browsing/copying are permitted during execution. Manual transmissions share channel arbitration and may affect protocol expectations. Operator-guided qualification can use received instructions and manual acknowledgments. Local validation of this revised policy is pending.

### Physical qualification: pacing

Test 05 initially exposed independent message pacing being bypassed by byte pacing in SerialCommunications. Corrected in library commit 879ca066; local library tests 305 passed, 32 skipped. Unchanged physical scripts rerun successfully: message gaps 508 and 502 ms (500 ms minimum), 24 intra-frame gaps 30–46 ms (30 ms minimum), mean 33.375 ms. Host-side timing evidence. Test 05 passed. Script presentation SET support also validated locally (94 SerialBench tests passed).

- UI refinement: make asserted, deasserted and unknown signal indicators unambiguously distinguishable, including hardware-owned RTS; do not rely on subtly different gray shades.
