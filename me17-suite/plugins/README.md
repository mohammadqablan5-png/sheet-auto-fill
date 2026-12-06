# Seed/key provider plug-ins

ME17 Suite contains **no** security-access algorithm, and it never derives one from captures. When a verified
programming or CCP sequence needs authentication, the key comes from a provider supplied by the holder of the
authorised algorithm (the ECU manufacturer or a licensed tool vendor).

## Interface (`Me17.Core.Programming.ISeedKeyProvider`)

```csharp
public interface ISeedKeyProvider
{
    string Name { get; }
    bool SimulatorOnly { get; }                             // must be false for a real provider
    byte[] ComputeKey(string context, byte level, byte[] seed); // context "kwp" or "ccp"
}
```

## Building and installing a provider

1. Build a .NET 8 class library that references `Me17.Core.dll` and implements the interface in a public class with a
   parameterless constructor.
2. Build it **x86** or AnyCPU to match the desktop app.
3. Copy the DLL to the `plugins` folder next to `ME17Suite.exe`. Providers are loaded at start-up; loading errors
   appear in the live trace.
4. Select the provider in the **Safety gates** tab.

Notes:

- The built-in *Simulator key* only answers the simulator, and it is refused on a real adapter.
- The seed and key bytes are never written to logs or reports. Only their lengths are recorded.
