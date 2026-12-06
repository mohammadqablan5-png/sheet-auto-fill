# ME17 Suite

A Windows desktop program for diagnosing, reading and (once verified) programming the **Bosch ME17.9.11.1**
engine ECU (Infineon TriCore **TC1762**) over CAN. It is built on **J2534** adapters (Scanmatik 2 / Scanmatik 3
preferred) and **PEAK PCAN**. The architecture is protocol- and profile-driven, so other ECUs can be added later.

> **Current state (read this first)**
>
> - **No PCAN capture files and no reference BIN reached this repository.** Every protocol fact taken
>   from the project brief is therefore stored as **INFERRED**, not VERIFIED. See `PROTOCOL_EVIDENCE.md` and
>   `CAPTURE_ANALYSIS.md`.
> - **Enabled on a real ECU:** IDENTIFY, READ DTC and CLEAR DTC. They only use the read-only and diagnostic requests
>   named in the brief.
> - **Locked on a real ECU:** READ FLASH / WRITE FLASH / READ DFLASH / WRITE DFLASH. Their **safety gates** open only
>   when the raw captures have VERIFIED every fact they need, and an authorised seed/key provider plug-in is
>   installed where authentication is required.
> - **ECU Simulator:** every function, including flash read and write with read-back verification, can be tried
>   safely against the built-in simulator. Select *ECU Simulator* in the device list.

## Features

| Area | What it does |
|---|---|
| Connection | J2534 v04.04 (registry discovery, Scanmatik preferred), PCAN-Basic, simulator. Bus-off, adapter loss and late responses are detected. **Passive** mode opens the adapter listen-only (PCAN) or never transmits (J2534 / engine-level block). |
| Protocol engines | Independent engines for Raw CAN, ISO 15765-2 (ISO-TP), KWP2000, CCP 2.1, OBD-II and UDS (UDS only for future ECUs; nothing is treated as UDS by default). |
| Identification | `3E`, `1A 8C` (serial), `1A 91` (HW), `1A 94` (SW), `1A 80` (table), `09 06` (CVN), `09 02` (VIN, TEST REQUIRED). Every value shows its **origin** (ECU / profile / capture / computed) and **evidence status**. Shows connection status and response time. |
| Read DTC | `18 00 FF 00` → `58 N [hi lo status]×N`. Checks the count against the response length, keeps and flags duplicates, gives a description only when the dictionary has a reliable one, shows raw hex, and saves TXT / CSV / JSON reports. |
| Clear DTC | `10 90` → `50 90`, then `14 FF 00` → `54 FF 00`. NRC `0x78` is treated as pending (not a failure) with an extended timeout (observed ≈ 9.13 s). DTCs are re-read automatically afterwards. |
| Read flash (CCP) | `CONNECT` / `SET_MTA` / `UPLOAD` on `0x6A0 → 0x6A1`, with counter checks, MTA re-sync after a lost reply (UPLOAD is never blindly retried), a per-byte provenance map, completeness and speed. A backup with a SHA-256 manifest is saved automatically. **Locked** until the CCP facts are VERIFIED. |
| Write flash (KWP2000) | Runs the profile's programming sequence (session, security, erase routine, `34`/`36`/`37`, reset). It handles NRC `0x37` (waits for the measured delay, then retries once), `0x72` (failure report with recovery warning) and `0x78`. **A positive transfer is not proof:** success requires read-back and compare. **Locked** until the sequence, authentication, memory map, checksum and recovery are VERIFIED. |
| Memory manager | PFLASH / DFLASH / EEPROM-emulation (UNKNOWN) / RAM regions, true-scale sector band, hex viewer with provenance letters, compare / next difference, SHA-256 + CRC32, backups with integrity check, "complete from reference" (bytes marked as reference fill, never as ECU data). Logical (protocol) addresses are **never** assumed to equal physical addresses. |
| Capture analyzer | Imports PCAN `.trc` (v1.x / v2.x), CSV and text logs. Re-analyses the raw frames independently of any labels: IDs, roles, protocols, ISO-TP reassembly and padding, transactions, latency, pending responses, NRCs, phases, protocol switches, bitrate, CCP reconstruction (duplicates / conflicts / missing / order / reference compare), programming analysis and unknown traffic. Findings accumulate across captures in an evidence store, with conflict detection. |

## Build and run

Requirements:

- Windows 10/11
- [.NET 8 SDK](https://dotnet.microsoft.com/download)
- [WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/) (already present on current Windows)
- J2534 driver for the Scanmatik, and/or PCAN-Basic (`PCANBasic.dll`), installed by the device vendor

```bash
dotnet build Me17Suite.sln -c Release
```

```bash
dotnet run --project src/Me17.App -c Release
```

```bash
dotnet test tests/Me17.Tests
```

The desktop app (`src/Me17.App`) is built **x86** because J2534 drivers (including Scanmatik's) are 32-bit DLLs.

### Command line (`src/Me17.Cli`, executable `me17`)

```bash
dotnet run --project src/Me17.Cli -- analyze captures/*.trc --ref original.bin --out analysis
```

```bash
dotnet run --project src/Me17.Cli -- devices
```

```bash
dotnet run --project src/Me17.Cli -- serve --port 8417
```

```bash
dotnet run --project src/Me17.Cli -- record-sim sim-captures
```

- `analyze`: writes a Markdown and a JSON report per capture, plus `CAPTURE_ANALYSIS.generated.md`, `evidence-store.json` and a reconstructed BIN for CCP reads.
- `devices`: lists J2534 and PCAN adapters.
- `serve`: runs the same UI in a browser (http://localhost:8417) against the real engines. Useful on non-Windows machines with the simulator.
- `record-sim`: produces clearly labelled **SIMULATED** `.trc` captures, used to validate the analyzer.

## How to unlock real memory operations (the verification path)

1. **Import the captures.** Use IMPORT LOG in the app, or `me17 analyze`, with the raw PCAN logs: Identification, Read DTC, Clear DTC, Read Flash and Write Flash. Add the reference BIN with `--ref` / *Open reference BIN*.
2. **Review the generated reports.** Every finding lists the capture file and line it came from.
3. **Promote facts in `ECU_PROFILE.json` and `MEMORY_MAP.json`.** Set a value to `"status": "VERIFIED"` only when a raw capture proves it, and put the capture file and line in `source`. This step is deliberately manual: the program never promotes a fact on its own.
   - For READ FLASH: CCP station address, address byte order, address extension, upload method, access requirement, and the logical start of the region (a `ccp-read` logical mapping).
   - For WRITE FLASH: the full programming sequence, security-access levels, `kwp-download` mapping, checksum handling, recovery procedure, block size and NRC `0x37` delay.
4. **Install the key provider.** If authentication is required, put the authorised seed/key provider DLL in `plugins/` (see `plugins/README.md`). Nothing is built in, and the simulator key is refused on real hardware.
5. **Check and run.** Open the **Safety gates** tab: it lists every check and why it is open or closed. Run the non-destructive read first, and verify the backup before any write.

## Repository layout

```text
me17-suite/
├─ ECU_PROFILE.json        ECU facts with evidence status (VERIFIED / INFERRED / UNKNOWN / TEST REQUIRED)
├─ MEMORY_MAP.json         TC1762 regions, sectors, logical↔physical mappings (empty until verified)
├─ profiles/               dtc_descriptions.json (generic SAE J2012 only)
├─ plugins/                authorised seed/key provider plug-ins (none shipped)
├─ src/Me17.Core           CAN engine, ISO-TP, KWP2000, CCP, OBD-II, UDS, profiles, memory, diagnostics,
│                          programming engines + safety gates, capture & binary analyzers, simulator
├─ src/Me17.Hardware       J2534 (native interop, registry), PCAN-Basic, hardware manager
├─ src/Me17.Services       AppController (UI command API), simulator profile overlay
├─ src/Me17.App            WinForms + WebView2 desktop host (x86)
├─ src/Me17.Cli            me17 analyze / serve / record-sim / devices
├─ ui/                     HTML / CSS / JS user interface
└─ tests/Me17.Tests        automated tests (xUnit)
```

Data folder: `Documents\ME17Suite`, which holds `Backups\`, `Reports\`, `Imported\` and `evidence-store.json`.

## Adding another ECU

Copy `ECU_PROFILE.json` and `MEMORY_MAP.json` into `profiles/<Name>/` and fill them in with evidence statuses.
Protocol channels, identification requests, DTC requests, clear steps, timing, the CCP parameters and the
programming sequence are all data, so no code change is needed for an ECU that uses the existing protocol engines.
UDS ECUs use `UdsClient`.

## Safety notes

- The program does not contain or derive any security-access algorithm. It does not guess commands, addresses or
  keys, and it does not assume GPT, BSL, an external bootloader or a bitrate change.
- Before any write it requires an intact backup, a correct file size with no missing bytes, battery ≥ the profile
  minimum and a typed confirmation. Afterwards it requires read-back verification.
- Modifying safety or emissions functions is outside the scope of this tool.

## ملخص بالعربية

برنامج ME17 Suite لتشخيص وحدة Bosch ME17.9.11.1 (TC1762) وقراءتها وبرمجتها عبر J2534 (Scanmatik 2/3) وPCAN.
لم تصل ملفات PCAN ولا ملف BIN المرجعي إلى المستودع، لذلك صُنِّفت كل معلومة مأخوذة من وصف المشروع **INFERRED**.
عمليات التعريف وقراءة الأعطال ومسحها مفعّلة. أما قراءة الذاكرة وكتابتها فمقفلة على الوحدة الحقيقية حتى تُستورد
التسجيلات الخام وتُثبت كل المعطيات المطلوبة (VERIFIED)، ويُثبَّت مزوّد مفتاح مصادقة مصرّح به. يمكن تجربة كل
الوظائف بأمان على المحاكي المدمج.
