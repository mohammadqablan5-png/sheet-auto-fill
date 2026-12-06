# Protocol evidence register — Bosch ME17.9.11.1 / TC1762

Every fact the program relies on is listed here with one of four statuses:

| Status | Meaning | What the program does with it |
|---|---|---|
| **VERIFIED** | Proven by a raw capture (file + line) or by the ECU's own response | May open a safety gate |
| **INFERRED** | Plausible from the brief, a data sheet or a pattern, but not proven on this ECU | Used for read-only diagnostics only; never opens a memory gate |
| **UNKNOWN** | No information | Feature disabled |
| **TEST REQUIRED** | Must be proven by a controlled test before use | Feature disabled until then |

> **Baseline (2026-12-06).** No raw capture file was received; only the written project brief was. Every fact
> below that comes from the brief is therefore **INFERRED**. Importing the captures (IMPORT LOG or `me17 analyze`)
> produces per-capture findings with file and line references. Those findings are the evidence used to promote
> entries in `ECU_PROFILE.json` and `MEMORY_MAP.json` to VERIFIED, and that promotion is done by a person.

## Bus

| Fact | Value | Status | Source / how to verify |
|---|---|---|---|
| Bitrate | 500 kbit/s | INFERRED | Brief. Analyzer: `bus.bitrate` (trc header + frame timing) |
| Frame format | classic CAN (no CAN FD) | INFERRED | Brief. Analyzer: DLC ≤ 8 on every frame |
| Identifier length | 11-bit | INFERRED | Brief. Analyzer: `bus.idLength` |
| Bitrate change during a session | none | INFERRED | Brief reports none. Analyzer: `bus.bitrate` per phase, error-frame bursts |
| GPT / BSL / external bootloader | not used | INFERRED | Nothing in the brief. **Not assumed or implemented.** |

## KWP2000 on ISO-TP

| Fact | Value | Status | Source / how to verify |
|---|---|---|---|
| Tester → ECU ID | 0x7E0 | INFERRED | Brief. Analyzer: `channel.kwp2000` |
| ECU → tester ID | 0x7E8 | INFERRED | Brief |
| ISO-TP padding byte | — | UNKNOWN | Analyzer: `isotp.padding` (histogram of unused bytes) |
| Flow control BS / STmin | 0 / 0 (sent by tester) | INFERRED | ISO 15765-2 default. Analyzer lists the observed FC frames |
| Tester Present | `3E` → `7E` | INFERRED | Brief |
| Serial number | `1A 8C` → `5A 8C` + ASCII | INFERRED | Brief |
| Hardware number | `1A 91` → `5A 91` + ASCII | INFERRED | Brief |
| Software number | `1A 94` → `5A 94` + ASCII | INFERRED | Brief |
| Identification table | `1A 80` → `5A 80` + records | INFERRED | Brief. **Record layout UNKNOWN**: shown as raw hex plus printable runs |
| CVN | `09 06` → `49 06` | INFERRED | Brief. Parser accepts the payload with or without the count byte |
| VIN | `09 02` → `49 02` | TEST REQUIRED | Standard OBD-II read-only request. Not in the brief |
| Read DTC | `18 00 FF 00` → `58 N [hi lo st]×N` | INFERRED | Brief + ISO 14230-3 layout. Count checked against length on every read |
| DTC status bit meanings | ISO 14230 status byte | INFERRED | Shown with an INFERRED label |
| Clear DTC session | `10 90` → `50 90` | INFERRED | Brief |
| Clear DTC | `14 FF 00` → `54 FF 00` | INFERRED | Brief |
| Clear DTC duration | ≈ 9.13 s, with NRC 0x78 pending | INFERRED | Brief. Timeout 15 s, P2 extended window restarted on each 0x78 |
| NRC 0x37 required time delay | — | UNKNOWN | Write capture. Analyzer: `programming.nrc37RetryDelayMs` |
| NRC 0x72 meaning | generalProgrammingFailure | INFERRED | ISO 14230-3 |
| Programming session / security / erase / download sequence | — | UNKNOWN | Write capture. Analyzer: `programming.*` |
| Security access algorithm | — | **never derived** | An authorised key provider plug-in is required (`plugins/README.md`) |
| RequestDownload address / format / size layout | — | UNKNOWN | Analyzer interprets candidate layouts as INFERRED (`programming.requestDownload`) |
| Transfer block size | — | UNKNOWN | From the RequestDownload response |
| Checksum / signature handling | — | UNKNOWN | — |
| Recovery procedure | — | UNKNOWN | — |

## CCP 2.1

| Fact | Value | Status | Source / how to verify |
|---|---|---|---|
| CRO ID (tester → ECU) | 0x6A0 | INFERRED | Brief. Analyzer: `channel.ccp` (counter-echo pairing) |
| DTO ID (ECU → tester) | 0x6A1 | INFERRED | Brief |
| Station address | — | UNKNOWN | Read capture: CONNECT CRO (`ccp.stationAddress`) |
| Address byte order | — | UNKNOWN | Analyzer infers it from SET_MTA continuity (`ccp.addressByteOrder`, INFERRED); confirm by review |
| Address extension | — | UNKNOWN | SET_MTA CRO |
| Upload method | — | UNKNOWN | `ccp.uploadMethod` (SET_MTA + UPLOAD vs SHORT_UP) |
| Seed/key required | — | UNKNOWN | `ccp.seedKeyUsed` |
| Seed resource mask | — | UNKNOWN | `ccp.seedResource` (GET_SEED CRO) |
| PFLASH logical start (CCP address of offset 0) | — | UNKNOWN | `ccp.pflashLogicalStart` (INFERRED by alignment); **never assumed equal to 0x80000000** |
| DFLASH logical start | — | UNKNOWN | Not in the brief |
| Memory-modifying commands (DNLOAD, PROGRAM, CLEAR_MEMORY, …) | blocked | — | The engine refuses them unless the write gate is open |

## Memory (TC1762)

| Fact | Value | Status | Source |
|---|---|---|---|
| PFLASH size | 1,048,576 B (0x100000) | INFERRED | Brief + TC1762 data sheet |
| PFLASH physical base | 0x80000000 (cached) / 0xA0000000 (non-cached) | INFERRED | TC1762 user manual |
| PFLASH sectors | 8 × 16 KiB, 128 KiB, 256 KiB, 512 KiB | INFERRED | TC1762 user manual |
| DFLASH size | 16,384 B (0x4000), 2 × 8 KiB | INFERRED | Brief + data sheet |
| DFLASH physical base | 0xAFE00000 | INFERRED | TC1762 user manual |
| EEPROM emulation in DFLASH | — | UNKNOWN | — |
| LDRAM / SPRAM sizes | — | UNKNOWN | — |
| Logical ↔ physical mapping (CCP, KWP download) | none | UNKNOWN | `MEMORY_MAP.json` `logicalMappings` is empty on purpose |

## Operations

| Operation | Real ECU | Reason |
|---|---|---|
| IDENTIFY | enabled | read-only requests |
| READ DTC | enabled | read-only |
| CLEAR DTC | enabled (with confirmation) | sequence from the brief |
| READ FLASH | **locked** | CCP station / byte order / extension / logical start / access requirement not VERIFIED |
| READ DFLASH | **locked** | no DFLASH read in the brief |
| WRITE FLASH | **locked** | sequence, authentication, mapping, checksum and recovery not VERIFIED |
| WRITE DFLASH | **locked** | no DFLASH write in the brief |

## Change log of this register

| Date | Change |
|---|---|
| 2026-12-06 | Initial register from the project brief (no raw capture received). |
