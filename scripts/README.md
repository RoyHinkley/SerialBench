# Physical qualification

Use two SerialBench instances on the connected COM6/COM7 hardware pair. COM6 is the leader; COM7 is the responder. Each script disconnects first, sets all operational configuration properties, connects and normally disconnects at completion. Use two already-present serial adapters connected by a null-modem link with crossed TX/RX and RTS/CTS and common ground. Both ports must be available locally. Start either script first, then the other within five minutes. Both arm EXPECT READY before sending READY, await the peer, and send READY again; surplus READY payloads are ordinary recorded traffic. The leader waits an additional second before the test exchange. This is a bench-specific synchronization convention, not a general reliable handshake: it assumes local writes can finish with the peer not yet connected (including CTS availability for test 06). Start with fresh journals for each pair. Tests 05–08 explicitly set presentation filters.

| Pair | Acceptance criteria |
| --- | --- |
| 01-prefix-suffix | Both scripts complete. Ping/Pong payloads delivered; Trace shows prefix 02 and suffix 03 on both directions, no check bytes. |
| 02-valid-crc | Both complete. Ping/Pong delivered, two CRC bytes between payload and 03, valid checks, no suppression. |
| 03-invalid-delivered | Both complete. COM7 receives BadCheck with invalid check and no suppression; COM6 receives valid Ack. COM7 deliberately changes expected residue to 82C1 after synchronization. |
| 04-invalid-suppressed | COM6 completes; COM7 completes after its 120-second observation window. COM7 Trace must show Suppressed with invalid check and suppression, its Communications view must not contain that payload, and its check-failure indicator must be visible. |

For 03 and 04 the wire CRC is generated normally by COM6; the receiver's expected residue is deliberately different. This tests rejection/suppression of a check mismatch, not physical corruption of a wire byte. The valid CRC pair establishes the baseline. Pair 03 assumes expected residue affects validation only, not generation; verify Ack validity. Pair 04 requires journal inspection: the current language has no negative expectation or journal assertion. Completion alone is not a pass. Do not stop COM7 early if testing normal completion.

Pairs 01–04 use 115200 8N1, no handshake, RTS/DTR enabled, no transmit pacing, 20 ms receive silence, and explicit protocol settings. Pairs 03 and 04 synchronize with valid CRC settings before introducing the mismatch; ignore READY traffic when evaluating the test payload. The longer silence is a qualification choice to reduce host scheduling sensitivity, not a production recommendation. A 100 ms post-send wait allows notification/receive processing before disconnect. If a script fails, inspect its journal and disconnect manually if needed before retrying.

Physical scripting smoke tests already passed: basic ASCII/binary transmission, expectation match, timeout during WAIT, operator stop, and coordinated Ping/Pong. 

## Remaining tests

All files are now in scripts, named <test>-leader.txt and <test>-responder.txt. Start either role first under the setup assumptions above. Tests 05–07 enable detailed Trace and text display themselves. Test 05 is fully automated; analyze its Trace after completion. Operator instructions are sent to the leader; enter the requested reply in the same window that displays the instruction. The responder echoes it to satisfy the leader's expectation. Use fresh journals. Do not infer a pass from completion alone.

- 05-pacing: verify actual detailed transport write timestamps and payloads; leader uses 30 ms byte pacing and 500 ms message pacing, both use 100 ms receive silence. After both scripts complete, copy the leader detailed Trace for retrospective analysis; no operator response is required. Check actual timing semantics against library contract, allowing scheduling jitter.
- 06-handshake: requires RTS/CTS cross-wiring. Verify independent CTS and unknown RTS indication, then send PASS from leader. Manual RTS configuration lock cannot be isolated during a script because all configuration is locked; verify separately after script, with hardware handshake selected.
- 07-recovery: unplug only COM6 while idle, observe unavailable then automatic recovery, send Probe from COM6 after recovery. No intentional native close hang. Recovered reply proves bidirectional communication. Deliberate disconnect while unavailable is a separate interactive test.
- 08-sustained: 200 sequential Ping/Pong exchanges, numbered and individually checked. Both must complete, all payloads present, no gap/failure, UI responsive. This is sustained request-response traffic, not saturation or simultaneous independent streams.

## Interactive checks after scripts

Check 04 suppressed payload in Trace only; verify check indicator clears on manual send (reconnect if needed, use valid peer configuration). For historical access, reopen a completed journal, compare received and Trace evidence, toggle filters, browse and switch sessions. Verify disconnect while unavailable with an idle unplug, then reconnect hardware and confirm no unintended connection. Recording failure and shutdown require controlled fault injection or a safe reproducible storage fault; do not deliberately induce the known native close hang. These are not expressible as self-contained scripts with the current language. Record observations separately.

Tests 05–07 use 100 ms receive silence to accommodate USB bridge buffering, driver notification and host scheduling latency. The timeout measures host acquisition gaps, not physical UART silence. Select it for the actual hardware/software and protocol; 100 ms is a conservative bench setting, not a universal guarantee. Explicit suffix framing normally completes reception without waiting for silence.
