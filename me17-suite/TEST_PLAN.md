# Test plan

The rule is **non-destructive first**: each stage must pass before the next one starts. Memory operations come last,
and only after authentication, safety and recovery are verified.

## Stage 0 — Automated tests (every commit; CI on Windows)

Run with `dotnet test tests/Me17.Tests`. There are 47 tests, all passing.

| Area | Tests |
|---|---|
| ISO-TP | STmin conversion, frame types, multi-frame reassembly with padding statistics, sequence-error detection, send / receive through the simulator |
| KWP2000 / OBD | DTC parsing with count vs length check, NRC names, 0x78 pending is not a failure, timeouts reported not thrown, OBD helpers (CVN / VIN / DTC text) |
| CCP | Address byte orders, CRO decoding, memory read with lost replies and MTA re-sync, wrong station gets no answer, memory-modifying commands blocked |
| Capture parser | PCAN trc v1.1 / v2.x, CSV with seconds and packed data, µs CSV with unparsed lines |
| Capture analyzer | Identification + DTC re-analysis from raw frames; Clear-DTC pending sequence and duration; CCP reconstruction (both byte orders) with reference check; partial read + reference completion; DFLASH read matched by size (INFERRED); programming flow with NRC 0x37; evidence accumulation and conflicts |
| Safety | Real profile does not over-claim; logical addresses never assumed physical; memory gates locked on the real profile; simulator write verified by read-back; NRC 0x72 reported as failure; simulator key refused on real hardware; passive mode never transmits; adapter loss and bus-off detected; CCP seed resource must be VERIFIED; seeds and keys never reach the trace or reports |
| Memory | SHA-256 / CRC32 vectors, compare range merging, coverage runs, backup integrity |
| UI API | Full simulator session through the same JSON command API that the UI uses |

## Stage 1 — Bench, adapter only (no ECU)

| # | Test | Pass criteria |
|---|---|---|
| 1.1 | `me17 devices` / device list | Scanmatik 2 / 3 listed under J2534 (32- and 64-bit registry views); PCAN listed if installed |
| 1.2 | CONNECT with no ECU powered | Adapter opens; "ECU not responding" reported; no crash; DISCONNECT works |
| 1.3 | Unplug the adapter while connected | `ADAPTER_LOST` fault shown, operations stop, UI recovers |
| 1.4 | Bus with no other node (no ACK) | Error / bus-off state shown, no hang |

## Stage 2 — Passive monitoring on the vehicle or bench (no transmission)

| # | Test | Pass criteria |
|---|---|---|
| 2.1 | Passive CONNECT (PCAN listen-only) beside a running PCAN or other tool | Traffic visible in the trace; **zero frames transmitted** (check the adapter counter and an independent sniffer) |
| 2.2 | Passive on J2534 (Scanmatik) | Same as 2.1. The J2534 channel opens normally, but the engine refuses every send |
| 2.3 | Record and import | Saved trace imports and analyses like a PCAN capture |

## Stage 3 — Read-only diagnostics on a bench ECU

| # | Test | Pass criteria |
|---|---|---|
| 3.1 | IDENTIFY | Serial / HW / SW / CVN read; values marked ECU; response time shown; compare with a PCAN capture taken at the same time |
| 3.2 | VIN (09 02) | Either a VIN or a clean NRC. Status stays TEST REQUIRED until this run is documented |
| 3.3 | READ DTC | Count equals the number of records; duplicates kept; report saved as TXT / CSV / JSON |
| 3.4 | Timing | Latencies within the profile P2; the trace is complete |

## Stage 4 — Clear DTC (changes ECU fault memory)

| # | Test | Pass criteria |
|---|---|---|
| 4.1 | CLEAR DTC with a known stored fault | `10 90` → `50 90`; `14 FF 00` with 0x78 pending treated as wait, then `54 FF 00` (≈ 9 s); automatic re-read shows the result |
| 4.2 | Ignition off during clear | Timeout / adapter error reported, not "success" |

## Stage 5 — Capture verification (prerequisite for any memory operation)

1. Import every raw capture plus the reference BIN; archive the reports.
2. A second person reviews each finding against the capture lines.
3. Promote the reviewed facts to VERIFIED in `ECU_PROFILE.json` / `MEMORY_MAP.json`, with file and line in `source`.
4. Re-run the Stage 0 tests. `RealProfileReflectsTheCapturesAndNothingIsOverclaimed` must be updated deliberately.

## Stage 6 — Read memory (CCP) on a bench ECU

| # | Test | Pass criteria |
|---|---|---|
| 6.1 | Gates tab | All READ FLASH checks open, and each one explains why |
| 6.2 | READ FLASH | 1,048,576 B, 0 missing; SHA-256 recorded; backup + manifest saved |
| 6.3 | Repeat the read | Identical SHA-256 |
| 6.4 | Compare with the reference BIN and the capture reconstruction | Differences explained (calibration vs code) or none |
| 6.5 | Pull CAN during the read | Read stops with an error and a partial image; no false "complete" |

## Stage 7 — Programming (only with a recovery method proven on the same bench)

Do not start this stage until all of the following hold:

- a recovery procedure has been demonstrated;
- an authorised key provider is installed;
- the programming sequence is VERIFIED;
- the checksum handling is understood.

| # | Test | Pass criteria |
|---|---|---|
| 7.1 | Write the **unmodified** read-back image | Sequence completes; read-back SHA-256 equals the written SHA-256; ECU starts and identifies identically |
| 7.2 | NRC 0x37 / 0x72 / 0x78 handling | Matches the capture: delay respected; 0x72 reported as failure with the recovery warning |
| 7.3 | Power loss during transfer (bench only) | Recovery procedure restores the ECU |
| 7.4 | DFLASH | Only after its own capture evidence exists |
