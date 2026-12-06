using Me17.Core.Can;
using Me17.Core.Capture;
using Me17.Core.Engine;
using Me17.Core.Profiles;
using Me17.Core.Simulation;
using Me17.Services;

namespace Me17.Tests;

public static class TestKit
{
    public static string RepoRoot
    {
        get
        {
            var d = new DirectoryInfo(AppContext.BaseDirectory);
            while (d != null && !File.Exists(Path.Combine(d.FullName, "ECU_PROFILE.json"))) d = d.Parent;
            return d?.FullName ?? throw new DirectoryNotFoundException("repo root");
        }
    }

    public static EcuProfile RealProfile() => EcuProfile.Load(Path.Combine(RepoRoot, "ECU_PROFILE.json"), Path.Combine(RepoRoot, "MEMORY_MAP.json"));

    /// <summary>Simulator config with small memories so full reads/writes run in milliseconds.</summary>
    public static SimulatorConfig SmallSim(int pflash = 0x4000, double timeScale = 0.01)
    {
        var p = RealProfile();
        var cfg = SimulatorProfile.DefaultConfig(p, null);
        cfg.Pflash = SimulatorProfile.Synthetic(pflash, 7);
        cfg.TimeScale = timeScale;
        return cfg;
    }

    /// <summary>Overlay + shrink PFLASH in the memory map to the simulator size.</summary>
    public static EcuProfile SimProfile(SimulatorConfig cfg)
    {
        var p = SimulatorProfile.Overlay(RealProfile(), cfg);
        var r = p.MemoryMap!.Region("PFLASH")!;
        r.Size = $"0x{cfg.Pflash.Length:X}";
        r.Sectors = new() { new SectorDef { Index = 0, Offset = "0x0", Size = r.Size, Label = "SIM", Status = "VERIFIED" } };
        p.Ecu["pflashSize"] = EvidenceValue.Of(r.Size, Me17.Core.Evidence.EvidenceStatus.Verified, "test");
        return p;
    }

    public static (EcuSession s, SimulatedEcu ecu, RecordingChannel rec) Connect(SimulatorConfig cfg, EcuProfile? profile = null, TraceLog? log = null)
    {
        var ecu = new SimulatedEcu(cfg);
        var rec = new RecordingChannel(ecu);
        var s = new EcuSession(log ?? new TraceLog(), profile ?? SimProfile(cfg));
        s.Can.TraceFrames = false;
        var info = s.Connect(rec, false, true);
        Assert.True(info.EcuResponding, info.Message);
        return (s, ecu, rec);
    }

    public static CaptureFile ToCapture(RecordingChannel rec, string name = "test.trc")
    {
        var path = Path.Combine(Path.GetTempPath(), "me17tests_" + Guid.NewGuid().ToString("N") + "_" + name);
        List<CanFrame> frames; lock (rec.Frames) frames = rec.Frames.ToList();
        TrcWriter.Write(path, frames, "unit test");
        return CaptureParser.Parse(path);
    }
}
