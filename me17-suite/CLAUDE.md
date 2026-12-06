# CLAUDE.md — working rules for ME17 Suite

## Build / test

- SDK: .NET 8. In the cloud container use `/root/.dotnet/dotnet`.
- Build: `dotnet build Me17Suite.sln`. The App project builds on Linux thanks to `EnableWindowsTargeting`, but it only runs on Windows.
- Test: `dotnet test tests/Me17.Tests`. All tests must pass before a commit.
- UI without Windows: `dotnet run --project src/Me17.Cli -- serve --port 8417`, then open http://localhost:8417 and pick *ECU Simulator*.
- Simulated captures: `me17 record-sim <dir>`. Analysis: `me17 analyze <files> --out <dir>`.

## Non-negotiable safety rules

1. **No guessing.** Never add programming commands, memory addresses, address mappings, resource masks or
   authentication algorithms that are not proven by a raw capture or the ECU's own response. Unknown values stay
   `null` with status `UNKNOWN`; code must refuse to run instead of defaulting them.
2. **Evidence status.** Every fact in `ECU_PROFILE.json` / `MEMORY_MAP.json` carries VERIFIED / INFERRED / UNKNOWN /
   TEST REQUIRED and a `source`.
   - Facts from the brief are INFERRED.
   - Only a person promotes a fact to VERIFIED, citing the capture file and line.
   - Code never promotes a fact on its own.
   - The capture analyzer may report VERIFIED only for what the frames prove directly: bytes on the wire, counts, timings. Interpretations (region, byte order, base address, download layout) are INFERRED.
3. **Gates.** Memory read and write go through `Programming/Gates.cs`. Never bypass a gate, and never let INFERRED facts open one.
4. **Authentication.** Only through `ISeedKeyProvider` plug-ins. `SimulatorSeedKeyProvider` must stay refused on real hardware. Seeds and keys are never written to traces, reports or evidence (`Hex.FormatRedacted`, `Hex.FormatCcpRedacted`).
5. **Passive mode never transmits.** Keep `PassiveModeNeverTransmits` green.
6. **Writes need read-back.** A positive transfer is not success. `KwpProgrammingEngine` must compare a read-back.
7. **Addresses.** Logical (protocol) addresses are never assumed to equal TC1762 physical addresses. Use `logicalMappings`.
8. **No assumed GPT, BSL, external bootloader or bitrate change.**
9. **The simulator overlay** (`SimulatorProfile.Overlay`) works on a deep copy and must never change the real profile.

## Layout

- `src/Me17.Core`: engines (no Windows dependency).
- `src/Me17.Hardware`: J2534 / PCAN.
- `src/Me17.Services`: `AppController` (UI command API).
- `src/Me17.App`: WebView2 host (x86).
- `src/Me17.Cli`: command line.
- `ui/`: front end. `bridge.js` hides whether the host is WebView2 or WebSocket.

## Documentation to keep in step

When a fact changes, update `PROTOCOL_EVIDENCE.md`. When captures are analysed, update `CAPTURE_ANALYSIS.md`.
Update `TEST_PLAN.md` for new tests, and `CHANGELOG.md` for every change.
