using Me17.Core.Can;
using Me17.Core.Simulation;
using Me17.Hardware.J2534;
using Me17.Hardware.Pcan;

namespace Me17.Hardware;

public sealed record DeviceDescriptor(string Id, string Kind, string Name, string Detail, bool Preferred, bool Tested);

/// <summary>Lists adapters (J2534 PassThru drivers, PCAN, simulator) and opens a channel for the selected one.</summary>
public sealed class HardwareManager
{
    private List<J2534DeviceInfo> _j2534 = new();

    public List<DeviceDescriptor> Enumerate()
    {
        var list = new List<DeviceDescriptor>();
        _j2534 = J2534Registry.Enumerate();
        foreach (var d in _j2534.OrderByDescending(d => d.IsScanmatik))
            list.Add(new DeviceDescriptor("j2534:" + d.FunctionLibrary, "J2534", d.Name,
                $"{d.Vendor} — {d.FunctionLibrary}{(d.SupportsCan ? "" : " (driver does not declare CAN)")}", d.IsScanmatik, d.IsScanmatik));
        if (OperatingSystem.IsWindows())
            list.Add(new DeviceDescriptor("pcan:0x51", "PCAN", "PEAK PCAN-USB (channel 1)", "PCANBasic.dll — supports true listen-only monitoring", false, false));
        list.Add(new DeviceDescriptor("sim", "Simulator", "ECU Simulator", "Built-in ME17.9.11.1 model (captures replayed when imported)", false, true));
        return list;
    }

    public ICanChannel Create(string id, Func<SimulatorConfig> simConfig)
    {
        if (id == "sim") return new SimulatedEcu(simConfig());
        if (id.StartsWith("j2534:"))
        {
            var lib = id[6..];
            var info = _j2534.FirstOrDefault(d => d.FunctionLibrary == lib) ?? new J2534DeviceInfo(Path.GetFileName(lib), "", lib, true, J2534Registry.IsScanmatik(lib), "");
            return new J2534CanChannel(info);
        }
        if (id.StartsWith("pcan:")) return new PcanChannel(Convert.ToUInt16(id[5..], 16));
        throw new ArgumentException("Unknown device " + id);
    }
}
