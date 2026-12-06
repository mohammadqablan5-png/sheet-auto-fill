# Capture analysis

## 1. Status: the real captures have not been analysed yet

The brief describes five PCAN capture sets (Identification, Read Flash, Write Flash, Read DTC, Clear DTC) and a
reference BIN. **None of these files reached the repository or this session.** No statement in this repository is
therefore drawn from them. Everything taken from the brief is recorded as **INFERRED** in `PROTOCOL_EVIDENCE.md`.

To analyse them, put the files in a folder and run:

```bash
dotnet run --project src/Me17.Cli -- analyze captures/*.trc captures/*.csv captures/*.txt --ref captures/original.bin --out analysis
```

You can also use **IMPORT LOG** in the app, once per file. Findings accumulate in `Documents\ME17Suite\evidence-store.json`.

Output per capture:

- `<name>.md` and `<name>.json`: the full report.
- `<name>_ccp_reconstructed.bin`: the reconstructed image, for CCP reads.
- `CAPTURE_ANALYSIS.generated.md`: all captures together.
- `evidence-store.json`: findings merged across captures; a conflict is flagged when two captures disagree.

## 2. What the analyzer checks (independently of report labels)

Each transaction is re-derived from the raw frames; labels and comments in the log are ignored.

| Topic | Method |
|---|---|
| Formats | PCAN `.trc` v1.x / v2.x, CSV (any delimiter, seconds / ms / µs timestamps, packed or split data), generic text. Error frames are counted. Unparsed lines are counted and reported. |
| Bitrate | `.trc` header, else inferred from the minimum frame spacing; bus load estimated. |
| IDs and roles | Per-ID counts, DLC histogram, period; tester / ECU roles from ISO-TP flow control and request / response pairing. |
| ISO-TP | SF / FF / CF / FC reassembly, sequence errors, incomplete messages, padding-byte histogram, BS / STmin. |
| Protocol | KWP2000, UDS and OBD-II classified by service sets and responses (voting); CCP by CRO counter echo in DTO `FF`. **Nothing is assumed to be UDS.** |
| Transactions | Request / response pairing, latency, total time, NRCs, pending 0x78 sequences and their final outcome. |
| Identification / DTC | Values observed in responses; DTC count checked against length; duplicates kept. |
| Phases and switches | Sessions grouped into phases (identification, DTC read / clear, CCP read, programming); switches between KWP / CCP / OBD; idle gaps. |
| CCP read | Counters, retransmissions, lost replies, error codes; byte order from SET_MTA continuity; reconstruction with duplicates, conflicts, out-of-order, missing ranges, throughput; region chosen by size (INFERRED); reference-BIN compare. |
| Programming | Sessions, security access (lengths only, values never recorded), routines, RequestDownload layouts (candidate interpretations are INFERRED), block counters, transfer completeness against the reference, NRC 0x37 / 0x72 / 0x78, exit and reset. |
| Unknown traffic | Every ID or service not explained above is listed. Nothing is silently dropped. |

## 3. Validation with simulated captures

The analyzer was validated end-to-end on captures recorded by `me17 record-sim`. These files run the real protocol
engines against the built-in simulator and are clearly labelled **SIMULATED**. They are not the user's captures and
prove nothing about the real ECU.

| Capture (SIMULATED) | Frames | Result |
|---|---|---|
| SIM_identification.trc | 28 | 7 transactions (3E, 1A 8C / 91 / 94 / 80, 09 06, 09 02); KWP2000 + OBD-II phases; identity values recovered |
| SIM_read_dtc.trc | 6 | `18 00 FF 00` → `58 03 …`: 3 DTCs (P0300, P0171, P0300); the duplicate is kept, and the count matches the length |
| SIM_clear_dtc.trc | 13 | `10 90` → `50 90`, `14 FF 00` with 5 × NRC 0x78 then `54 FF 00`; total time measured; re-read detected |
| SIM_read_flash_ccp.trc | 6,562 | CONNECT / SET_MTA / 3,277 × UPLOAD / DISCONNECT; 16,384 unique bytes, 0 duplicate, 0 conflicting; region **DFLASH (INFERRED by size)**, 100 % coverage; byte order inferred big-endian |

The automated tests (`tests/Me17.Tests/CaptureTests.cs`) also cover:

- PFLASH reads with injected lost replies, in both byte orders;
- partial reads completed from a reference BIN, with the filled bytes marked as reference;
- a programming flow with NRC 0x37;
- evidence conflicts across captures.

## 4. Results from the real captures

*To be filled after the captures are imported.* For each capture, record the file name, SHA-256, frame count and
the findings that change a status in `PROTOCOL_EVIDENCE.md`, with file and line.
