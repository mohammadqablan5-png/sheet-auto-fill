# Changelog

## 0.1.0 — 2026-12-06

First version of ME17 Suite.

### Added

- **Hardware layer**
  - J2534 v04.04 interop with registry discovery in both registry views; Scanmatik 2 / 3 preferred.
  - PCAN-Basic, including listen-only.
  - Simulator device.
- **CAN engine:** per-ID receive queues, bus-state polling, bus-off and adapter-loss faults, and passive mode that never transmits.
- **Protocol engines:** ISO 15765-2, KWP2000 (with 0x78 handling in an extended window), CCP 2.1 (counter checks, MTA re-sync, memory-modifying commands blocked), OBD-II helpers and UDS (for future ECUs).
- **Profiles:** ECU profile and memory map with an evidence status on every fact. The Bosch ME17.9.11.1 profile comes from the project brief, with every fact INFERRED.
- **Diagnostics:** identification with value origins; Read DTC with count/length check and duplicates kept; Clear DTC with pending handling and automatic re-read; DTC reports in TXT / CSV / JSON.
- **Memory**
  - Per-byte provenance image, SHA-256 / CRC32, binary compare and hex view.
  - Backups with manifest and integrity check.
  - Reference completion, marked as reference.
- **Programming**
  - Safety gates for read and write.
  - CCP flash reader.
  - Profile-driven KWP2000 programming engine with NRC 0x37 / 0x72 / 0x78 handling and mandatory read-back verification.
  - Seed/key provider plug-in interface; no algorithm included.
- **Capture analyzer:** parser for PCAN trc, CSV and text; full re-analysis (IDs, roles, ISO-TP, protocols, transactions, timing, NRCs, phases, switches, CCP reconstruction, programming analysis, unknown traffic); evidence store across captures.
- **Simulator** built from the profile or a capture, with fault injection (dropped replies, bus-off, unplug, NRC 0x72).
- **User interface**
  - HTML / CSS / JS in WebView2: ECU passport, true-scale TC1762 sector band, live trace, and tabs for identification, DTC, memory, capture analysis, safety gates and evidence.
  - Key-provider selector in the Safety gates tab.
- **CLI** `me17`: `analyze`, `serve`, `record-sim`, `devices`.
- **Tests and CI:** 47 automated tests; a Windows CI workflow that builds, tests and publishes the x86 app.

### Security

- Seeds and keys are redacted from the live trace, saved logs, capture reports and the evidence store.
- The CCP seed resource, address extension and logical start must be VERIFIED. They are never defaulted.

### Fixed during development

- CONNECT no longer cancels itself.
- A CSV header is counted as header lines, not as unparsed lines.
- A DFLASH-sized CCP read is matched to DFLASH instead of being scored against the PFLASH size.
- OBD services are named correctly in the trace.
- CAN frame tracing is suspended during full reads, which avoids about 420,000 log lines.
- Toasts are compact, capped at three and dismiss on click.
- The stage keeps the last operation's figures.

### Known limitations

- The real PCAN captures and the reference BIN have not been received, so every memory operation stays locked on a
  real ECU (see `PROTOCOL_EVIDENCE.md`).
- The desktop host has been compiled but not yet run on Windows with a physical Scanmatik. Stages 1–4 of
  `TEST_PLAN.md` are pending.
