# Physical qualification

Use two SerialBench instances on the connected COM6/COM7 hardware pair. COM6 is the leader; COM7 is the responder. Each script disconnects first, sets all operational configuration properties, connects and normally disconnects at completion. Start COM7 first and wait until its EXPECT/AWAIT or WAIT is displayed before starting COM6. Start with fresh journals for each pair. The scripts do not change presentation filters.

| Pair | Acceptance criteria |
| --- | --- |
| 01-prefix-suffix | Both scripts complete. Ping/Pong payloads delivered; Trace shows prefix 02 and suffix 03 on both directions, no check bytes. |
| 02-valid-crc | Both complete. Ping/Pong delivered, two CRC bytes between payload and 03, valid checks, no suppression. |
| 03-invalid-delivered | Both complete. COM7 receives BadCheck with invalid check and no suppression; COM6 receives valid Ack. COM7 deliberately uses expected residue 82C1 instead of 82C0. |
| 04-invalid-suppressed | COM6 completes; COM7 completes after its 120-second observation window. COM7 Trace must show Suppressed with invalid check and suppression, its Communications view must not contain that payload, and its check-failure indicator must be visible. |

For 03 and 04 the wire CRC is generated normally by COM6; the receiver's expected residue is deliberately different. This tests rejection/suppression of a check mismatch, not physical corruption of a wire byte. The valid CRC pair establishes the baseline. Pair 03 assumes expected residue affects validation only, not generation; verify Ack validity. Pair 04 requires journal inspection: the current language has no negative expectation or journal assertion. Completion alone is not a pass. Do not stop COM7 early if testing normal completion.

All pairs use 115200 8N1, no handshake, RTS/DTR enabled, no transmit pacing, 20 ms receive silence, and explicit protocol settings. The longer silence is a qualification choice to reduce host scheduling sensitivity, not a production recommendation. A 100 ms post-send wait allows notification/receive processing before disconnect. If a script fails, inspect its journal and disconnect manually if needed before retrying.

Physical scripting smoke tests already passed: basic ASCII/binary transmission, expectation match, timeout during WAIT, operator stop, and coordinated Ping/Pong. The four pairs above are new and have not yet been executed on hardware.

## Remaining tests

All files are now in scripts, named <test>-leader.txt and <test>-responder.txt. Start responder first. For 05–07 enable detailed Trace before running, and use text display. Test 05 is fully automated; analyze its Trace after completion. Operator instructions are sent to the leader; the manual reply must be entered on the responder (the instructions explicitly say where). Use fresh journals. Do not infer a pass from completion alone.

- 05-pacing: verify actual detailed transport write timestamps and payloads; leader uses 30 ms byte pacing and 500 ms message pacing, both use 100 ms receive silence. After both scripts complete, copy the leader detailed Trace for retrospective analysis; no operator response is required. Check actual timing semantics against library contract, allowing scheduling jitter.
- 06-handshake: requires RTS/CTS cross-wiring. Verify independent CTS and unknown RTS indication, then send PASS from responder. Manual RTS configuration lock cannot be isolated during a script because all configuration is locked; verify separately after script, with hardware handshake selected.
- 07-recovery: unplug only COM6 while idle, observe unavailable then automatic recovery, send Probe from COM7 after recovery. No intentional native close hang. Recovered reply proves bidirectional communication. Deliberate disconnect while unavailable is a separate interactive test.
- 08-sustained: 200 sequential Ping/Pong exchanges, numbered and individually checked. Both must complete, all payloads present, no gap/failure, UI responsive. This is sustained request-response traffic, not saturation or simultaneous independent streams.

## Interactive checks after scripts

Check 04 suppressed payload in Trace only; verify check indicator clears on manual send (reconnect if needed, use valid peer configuration). For historical access, reopen a completed journal, compare received and Trace evidence, toggle filters, browse and switch sessions. Verify disconnect while unavailable with an idle unplug, then reconnect hardware and confirm no unintended connection. Recording failure and shutdown require controlled fault injection or a safe reproducible storage fault; do not deliberately induce the known native close hang. These are not expressible as self-contained scripts with the current language. Record observations separately.
