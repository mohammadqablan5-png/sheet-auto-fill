using System.Reflection;

namespace Me17.Core.Programming;

/// <summary>
/// Authentication is never built into the tool. An authorised key provider (supplied by the ECU owner /
/// licence holder as a .NET assembly in the plugins folder) implements this interface.
/// </summary>
public interface ISeedKeyProvider
{
    string Name { get; }
    /// <summary>True for the simulator provider: it is refused on real hardware.</summary>
    bool SimulatorOnly { get; }
    /// <param name="context">"kwp" or "ccp"</param>
    /// <param name="level">KWP security level (odd seed level) or CCP resource mask</param>
    byte[] ComputeKey(string context, byte level, byte[] seed);
}

/// <summary>Key function of the built-in ECU simulator. It has no relation to any real ECU.</summary>
public sealed class SimulatorSeedKeyProvider : ISeedKeyProvider
{
    public string Name => "Simulator key (simulator only)";
    public bool SimulatorOnly => true;
    public byte[] ComputeKey(string context, byte level, byte[] seed)
    {
        if (seed.Length != 4) throw new ArgumentException("simulator seeds are 4 bytes");
        uint s = (uint)(seed[0] << 24 | seed[1] << 16 | seed[2] << 8 | seed[3]);
        uint k = Simulation.SimulatorConfig.SimulatorKey(s);
        return new[] { (byte)(k >> 24), (byte)(k >> 16), (byte)(k >> 8), (byte)k };
    }
}

public static class SeedKeyPlugins
{
    /// <summary>Loads providers from *.dll in <paramref name="folder"/>. Errors are returned, not thrown.</summary>
    public static (List<ISeedKeyProvider> providers, List<string> errors) Load(string folder)
    {
        var list = new List<ISeedKeyProvider>();
        var errors = new List<string>();
        if (!Directory.Exists(folder)) return (list, errors);
        foreach (var dll in Directory.EnumerateFiles(folder, "*.dll"))
        {
            try
            {
                var asm = Assembly.LoadFrom(dll);
                foreach (var t in asm.GetTypes().Where(t => typeof(ISeedKeyProvider).IsAssignableFrom(t) && !t.IsAbstract && t.GetConstructor(Type.EmptyTypes) != null))
                    list.Add((ISeedKeyProvider)Activator.CreateInstance(t)!);
            }
            catch (Exception ex) { errors.Add($"{Path.GetFileName(dll)}: {ex.Message}"); }
        }
        return (list, errors);
    }
}
