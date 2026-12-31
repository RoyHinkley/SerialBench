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
