# SerialBench

SerialBench is a Windows desktop workbench for communicating with serial devices. It is intended for bringing up unfamiliar equipment, testing commands, investigating protocol behavior, and diagnosing serial links without writing a device-specific application first.

The application lets you configure the serial connection and framing/check rules, send arbitrary byte-oriented commands, inspect received data, watch modem/control signals, and examine detailed transport diagnostics. The reusable communications engine is maintained separately in [SerialCommunications](https://github.com/RoyHinkley/SerialCommunications).

## What SerialBench can do

- Configure port, baud rate, data bits, parity, stop bits, handshake, RTS and DTR behavior.
- Pace transmissions between messages or between individual bytes.
- Receive messages using terminator-based or silence-based framing.
- Configure CRC-16 handling and suppress messages that fail their configured CRC check.
- Enter and display serial data without losing the distinction between text and arbitrary byte values.
- Display RTS, CTS, DTR, DSR, DCD, and RI signal states.
- Show ordinary communications separately from detailed transport diagnostics.
- Maintain an automatic append-only diagnostic session journal.
- Recover automatically when a requested serial connection becomes temporarily unavailable.
- Persist application/configuration settings between sessions.

SerialBench is deliberately protocol-neutral. It does not try to decide what a command means, which response belongs to which request, whether a device should be polled, or when an instrument-level operation should be retried. Those policies belong in device-specific software.

## Using SerialBench

### 1. Configure the connection

Select the serial port and the device's baud rate, data bits, parity, stop bits, handshake, and RTS mode in the **Connection** section. Use the refresh button beside the port list after attaching or removing a USB serial adapter.

The connection settings are locked while a connection is requested, including during automatic recovery. Disconnect before changing them.

### 2. Configure framing and timing

The **Timing** section controls delays between transmitted messages and bytes and the maximum receive silence used when silence framing is selected. A transmit pacing value of `-1` disables that pacing option.

The **Protocol** section provides the current CRC and framing controls. For CRC protocols, enter the polynomial, initial value, expected residue, byte/bit ordering, and other settings required by the device. Select **No term character (silence framed)** when a message ends by silence rather than a terminating byte.

These settings describe transport/message mechanics; they do not encode the higher-level semantics of a particular instrument protocol.

### 3. Connect and send data

Click **Connect**, then enter a command in the **Send** field. Press **Enter** or click **Send** to transmit it. Up/Down recalls previously accepted commands. Acceptance does not guarantee successful transmission; Trace records the outcome.

SerialBench treats the communications boundary as bytes rather than assuming that every device speaks ordinary text. Literal text entry is ASCII; arbitrary byte values can be represented with escapes such as `\x03` or `\xE9`.

### 4. Inspect received data

The **Communications** tab shows received payload bytes in Text or Bytes format. The check-failure indicator also reflects candidates suppressed from Received. Sending clears the indicator. The journal retains the history; switching the display format does not alter it.

### 5. Diagnose the link

The **Trace** tab shows how traffic is transported and processed, including successfully written frames, recognized receive candidates, check/framing evidence, and diagnostic messages. **Include detailed transport events** and **Include signal changes** filter the display only; the journal retains all observations delivered to the recorder. Both tabs show bounded windows over the journal. Use Older, Newer and Latest to stage history outside the current window.

### 6. Manage session journals

The SerialBench Journal extension is `.sbj`. A new `.sbj` file is created at startup. **New** starts another journal; **Open** opens an existing journal for browsing and subsequent append. The Session field identifies the current file. Browsing an existing file does not by itself append records. Session files are not automatically deleted. Recording failure or discarded observations are displayed explicitly. Interactive communication remains available; select another journal to resume recording after a storage failure. A discontinuity marker in the journal identifies discarded observations and their source timestamp range.

A dedicated writer publishes records when caught up, at the staging limit, or approximately every 50 milliseconds under continuous load; the displayed history contains published records only. Publication is to the operating system file cache, not a physical-media durability guarantee. A machine failure can lose the final buffered interval. Session files preserve observation timestamps rather than UI delivery time, and chronological file order reflects application admission order, not an independently measured physical-wire timeline. Shutdown waits for pending library notifications within a bounded application-side budget; an incomplete drain is reported rather than claimed complete. Journal closure is independently bounded; a delay over one second is reported and an incomplete close after five seconds permits exit.

## Session file format (1.0)

The `.sbj` extension identifies SerialBench Journal files. The original binary signature is retained; existing `.sbss` journals of format 1.0 can be renamed to `.sbj` without conversion.

All multibyte integers are little-endian. The file begins with ASCII `SBSS`, then one byte each for major (1) and minor (0).

Every record begins with a 20-byte common header:

| Field | Type |
| --- | --- |
| Record type (1 Tx, 2 Rx, 3 Diagnostic) | UInt8 |
| Total record length (including header) | Int32 |
| UTC DateTime ticks | Int64 |
| TraceFlags | UInt8 |
| Error indication (0 or 1) | UInt8 |
| TraceCategory (255 for none) | UInt8 |
| UTF-8 endpoint byte length | Int32 |

The endpoint bytes follow the header. Then:

- Tx: three Int32 lengths (prefix, payload, suffix), followed by those exact byte segments.
- Rx: check validity (0 invalid, 1 valid, 2 not applicable), framing validity (0/1), delivery suppressed (0/1), each a UInt8; received check code, calculated residue and expected residue (three Int32 values, -1 absent); check-byte length (Int32); then the same three segment lengths and segment bytes as Tx, followed by exact check bytes.
- Diagnostic: UTF-8 diagnostic text, length inferred from the total record length. Non-frame observations retain their rendered diagnostic and common metadata rather than a serialized library object.

Concatenating prefix, payload and suffix reproduces the entire observed frame. Check bytes are also stored explicitly for interpretation independent of the current protocol. Unsupported versions and structural corruption are rejected without modifying the file. An obviously incomplete final append may be truncated to the last complete record. The indexes are rebuilt on opening and not stored in the file.

## Building from source

SerialBench and SerialCommunications are independent repositories but currently use a source-level project reference. Clone them as sibling directories:

```text
<source-root>/
    SerialBench/
    SerialCommunications/
```

Both projects currently target .NET 10. From the `SerialBench` directory:

```text
dotnet restore SerialBench.sln
dotnet build SerialBench.sln
dotnet test SerialBench.sln
```

The sibling `SerialCommunications` repository must be present because `SerialBench.csproj` references `../SerialCommunications/SerialCommunications.csproj` and the solution includes that project.

## Communications model

SerialBench and SerialCommunications intentionally distinguish three different facts:

1. **Connection intent** — whether the user has requested a connection.
2. **Transport availability** — whether the serial transport is actually connected and usable.
3. **Communications health** — whether messages are timely and valid.

A malformed response, failed message check, timeout, or isolated I/O problem is useful diagnostic evidence, but it does not by itself mean that the physical serial transport has disappeared.

Received data is likewise byte-oriented. SerialCommunications preserves the wire and payload bytes and applicable check evidence; SerialBench converts that evidence into human-readable displays and logs.

## Provenance

SerialBench continues the project formerly maintained as `RoyHinkley/SerialPortTerminal`. It began as a fork of the GPL-licensed SerialPortTerminal project and was substantially refactored and extended into a serial communications investigation and diagnostic application.

In October 2026, its reusable communications subsystem was extracted into the independent [SerialCommunications](https://github.com/RoyHinkley/SerialCommunications) repository. This repository retains the earlier development history, including development of the communications library before extraction.

## License

SerialBench is distributed under the GNU General Public License v3.0. See `LICENSE` for the complete license text.
