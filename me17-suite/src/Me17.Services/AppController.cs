using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Me17.Core.Binary;
using Me17.Core.Can;
using Me17.Core.Capture;
using Me17.Core.Diagnostics;
using Me17.Core.Engine;
using Me17.Core.Evidence;
using Me17.Core.Memory;
using Me17.Core.Profiles;
using Me17.Core.Programming;
using Me17.Core.Simulation;
using Me17.Hardware;

namespace Me17.Services;

public sealed class AppPaths
{
    public string AppDir { get; init; } = AppContext.BaseDirectory;
    public string DataDir { get; init; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "ME17Suite");
    public string ProfilesDir => Path.Combine(AppDir, "profiles");
    public string BackupsDir => Path.Combine(DataDir, "Backups");
    public string ReportsDir => Path.Combine(DataDir, "Reports");
    public string UploadsDir => Path.Combine(DataDir, "Imported");
    public string PluginsDir => Path.Combine(AppDir, "plugins");
    public string EvidencePath => Path.Combine(DataDir, "evidence-store.json");
    public string DtcDictionaryPath => Path.Combine(ProfilesDir, "dtc_descriptions.json");
}

/// <summary>
/// Single entry point for the UI. Commands arrive as (name, JSON args); results and events leave as JSON.
/// The WebView2 desktop host and the browser development host both use this class unchanged.
/// </summary>
public sealed class AppController : IDisposable
{
    private readonly AppPaths _paths;
    private readonly TraceLog _log = new();
    private readonly HardwareManager _hw = new();
    private readonly ConcurrentQueue<TraceEntry> _logQueue = new();
    private readonly Timer _flush;
    private readonly BackupManager _backups;
    private readonly DtcDictionary _dtcDict;
    private readonly EvidenceStore _evidence;
    private readonly List<ISeedKeyProvider> _keyProviders = new();
    private readonly List<string> _pluginErrors = new();

    private EcuProfile _realProfile;
    private EcuSession? _session;
    private string? _deviceId, _deviceName;
    private SimulatorConfig? _simConfig;
    private CancellationTokenSource? _cts;
    private string? _busy;
    private OperationProgress? _progress;

    private MemoryImage? _image;          // current working image (opened or read)
    private MemoryImage? _lastRead;       // last image read from the ECU
    private byte[]? _reference;            // reference BIN for padding/compare
    private string? _referenceName;
    private IdentificationResult? _identity;
    private DtcReport? _lastDtc;
    private CaptureAnalysis? _lastAnalysis;
    private BackupEntry? _lastBackup;
    private ISeedKeyProvider? _activeKey;

    public event Action<string>? Emit;
    public JsonSerializerOptions Json { get; } = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = false };

    /// <summary>Native file pickers, set by the desktop host. Null in the browser host (the UI uploads instead).</summary>
    public Func<string, string, string?>? PickOpenFile { get; set; }
    public Func<string, string, string?>? PickSaveFile { get; set; }

    public AppController(AppPaths paths)
    {
        _paths = paths;
        Directory.CreateDirectory(paths.DataDir);
        Directory.CreateDirectory(paths.ReportsDir);
        Directory.CreateDirectory(paths.UploadsDir);
        _backups = new BackupManager(paths.BackupsDir);
        _dtcDict = DtcDictionary.Load(paths.DtcDictionaryPath);
        _evidence = EvidenceStore.Load(paths.EvidencePath);
        _realProfile = LoadProfile();
        var (prov, errs) = SeedKeyPlugins.Load(paths.PluginsDir);
        _keyProviders.AddRange(prov);
        _pluginErrors.AddRange(errs);
        _log.Entry += e => _logQueue.Enqueue(e);
        _flush = new Timer(_ => FlushLog(), null, 100, 100);
        _log.Info("APP", $"ME17 Suite started. Profile: {_realProfile.DisplayName} ({_realProfile.SourcePath})");
        if (_evidence.ImportedCaptures.Count > 0) _log.Info("APP", $"Evidence store: {_evidence.Entries.Count} findings from {_evidence.ImportedCaptures.Count} capture(s)");
        foreach (var e in errs) _log.Warn("PLUGIN", e);
    }

    public TraceLog Log => _log;
    public string? BusyOperation => _busy;

    private EcuProfile LoadProfile()
    {
        var list = EcuProfile.Discover(_paths.ProfilesDir, _paths.AppDir);
        return list.FirstOrDefault(p => p.Id.Contains("me17", StringComparison.OrdinalIgnoreCase)) ?? list.FirstOrDefault()
               ?? throw new FileNotFoundException("No ECU_PROFILE.json found in " + _paths.ProfilesDir);
    }

    private EcuProfile Profile => _session?.Profile ?? _realProfile;

    // ------------------------------------------------------------------ dispatch
    public async Task<string> HandleJsonAsync(string message)
    {
        JsonNode? id = null;
        try
        {
            var node = JsonNode.Parse(message)!;
            id = node["id"]?.DeepClone();
            var cmd = node["cmd"]!.GetValue<string>();
            var args = node["args"] as JsonObject ?? new JsonObject();
            var result = await HandleAsync(cmd, args);
            return JsonSerializer.Serialize(new { type = "reply", id, ok = true, result }, Json);
        }
        catch (Exception ex)
        {
            var err = ex is OperationException oe ? $"{oe.Message}" : ex.InnerException?.Message ?? ex.Message;
            _log.Error("APP", err);
            return JsonSerializer.Serialize(new { type = "reply", id, ok = false, error = err, code = (ex as OperationException)?.Code }, Json);
        }
    }

    public Task<object?> HandleAsync(string cmd, JsonObject a) => cmd switch
    {
        "getState" => Sync(State),
        "listDevices" => Sync(() => _hw.Enumerate()),
        "connect" => Run("CONNECT", ct => Connect(Str(a, "deviceId") ?? "sim", Bool(a, "passive"), ct)),
        "disconnect" => Sync(Disconnect),
        "identify" => Run("IDENTIFY", ct => { _identity = Diag().Identify(ct); return _identity; }),
        "readDtc" => Run("READ DTC", ct => { _lastDtc = Diag().ReadDtc(ct); return _lastDtc; }),
        "clearDtc" => Run("CLEAR DTC", ct => { var r = Diag().ClearDtc(ct); if (r.After != null) _lastDtc = r.After; return r; }),
        "saveDtcReport" => Sync(() => SaveDtc(Str(a, "format") ?? "txt", Str(a, "path"))),
        "readFlash" => Run("READ FLASH", ct => ReadRegion("PFLASH", ct)),
        "readDflash" => Run("READ DFLASH", ct => ReadRegion("DFLASH", ct)),
        "writeFlash" => Run("WRITE FLASH", ct => WriteRegion("PFLASH", Str(a, "confirm"), ct)),
        "writeDflash" => Run("WRITE DFLASH", ct => WriteRegion("DFLASH", Str(a, "confirm"), ct)),
        "openBin" => Sync(() => OpenBin(a)),
        "openReference" => Sync(() => OpenReference(a)),
        "completeFromReference" => Sync(CompleteFromReference),
        "saveBin" => Sync(() => SaveBin(a)),
        "verify" => Run("VERIFY", Verify),
        "importLog" => Run("IMPORT LOG", ct => ImportLog(a, ct)),
        "hexPage" => Sync(() => HexPage(Int(a, "offset"), Math.Clamp(Int(a, "rows", 32), 1, 256), Str(a, "which") ?? "image")),
        "compare" => Sync(Compare),
        "gates" => Sync(GateStates),
        "evidence" => Sync(() => new { captures = _evidence.ImportedCaptures, entries = _evidence.Entries.Values.OrderBy(e => e.Key) }),
        "captureReport" => Sync(() => _lastAnalysis == null ? null : CaptureReport.ToMarkdown(_lastAnalysis, 200)),
        "selectKeyProvider" => Sync(() => SelectKey(Str(a, "name"))),
        "backups" => Sync(() => _backups.List()),
        "saveLog" => Sync(() => { var p = Path.Combine(_paths.ReportsDir, $"trace_{DateTime.Now:yyyyMMdd_HHmmss}.txt"); _log.SaveTo(p); return p; }),
        "cancel" => Sync(() => { _cts?.Cancel(); return (object)"cancel requested"; }),
        "profile" => Sync(() => new { profile = Profile, memoryMap = Profile.MemoryMap }),
        _ => throw new OperationException("UNKNOWN_CMD", "Unknown command " + cmd),
    };

    private static Task<object?> Sync(Func<object?> f) => Task.FromResult(f());

    private async Task<object?> Run(string name, Func<CancellationToken, object?> work)
    {
        if (_busy != null) throw new OperationException("BUSY", $"{_busy} is still running.");
        _busy = name;
        _cts = new CancellationTokenSource();
        _progress = null;
        PushState();
        try
        {
            _log.Info("OP", $"{name} started");
            var r = await Task.Run(() => work(_cts.Token));
            _log.Info("OP", $"{name} finished");
            return r;
        }
        catch (OperationCanceledException) { _log.Warn("OP", $"{name} cancelled"); throw new OperationException("CANCELLED", $"{name} cancelled by user"); }
        finally
        {
            _busy = null; _progress = null;
            PushState();
        }
    }

    // ------------------------------------------------------------------ events
    private void FlushLog()
    {
        if (_logQueue.IsEmpty) return;
        var batch = new List<object>();
        int dropped = 0;
        while (_logQueue.TryDequeue(out var e))
        {
            if (batch.Count < 400) batch.Add(new { t = e.Time.ToString("HH:mm:ss.fff"), k = e.Kind.ToString(), c = e.Channel, m = e.Text });
            else dropped++;
        }
        if (dropped > 0) batch.Add(new { t = DateTime.Now.ToString("HH:mm:ss.fff"), k = "Info", c = "LOG", m = $"… {dropped} entries not displayed (full trace: Save Log)" });
        Send("log", batch);
        if (_busy != null) PushState();
    }

    private void Send(string name, object? data)
    {
        try { Emit?.Invoke(JsonSerializer.Serialize(new { type = "event", name, data }, Json)); } catch { }
    }

    private void PushState() => Send("state", State());

    private void OnProgress(OperationProgress p) { _progress = p; }

    // ------------------------------------------------------------------ state
    public object State()
    {
        var p = Profile;
        var conn = _session?.Connection;
        var gates = GateStates();
        bool connected = conn != null;
        bool active = connected && !conn!.Passive && conn.EcuResponding;
        bool idle = _busy == null;
        return new
        {
            app = new { version = typeof(AppController).Assembly.GetName().Version?.ToString(3), dataDir = _paths.DataDir },
            busy = _busy,
            progress = _progress == null ? null : new
            {
                _progress.Operation, _progress.Done, _progress.Total, percent = Math.Round(_progress.Percent, 2), remaining = _progress.Remaining,
                bytesPerSecond = Math.Round(_progress.BytesPerSecond), elapsed = _progress.Elapsed.TotalSeconds, _progress.Stage,
            },
            device = new { id = _deviceId, name = _deviceName, open = _session?.Can.IsOpen == true, simulator = _session?.IsSimulator == true },
            connection = conn == null ? null : new { conn.EcuResponding, conn.ResponseMs, conn.BatteryVolts, conn.Passive, conn.Message },
            bus = new
            {
                bitrate = p.Bitrate, bitrateStatus = p.Bus.TryGetValue("bitrate", out var b) ? b.Status : "UNKNOWN",
                state = _session?.Can.LastBusState.ToString() ?? "—", framesRx = _session?.Can.FramesRx ?? 0, framesTx = _session?.Can.FramesTx ?? 0,
                format = "Classic CAN, 11-bit",
            },
            protocol = _session?.ActiveProtocol ?? "—",
            ecu = new
            {
                profileId = p.Id, name = p.DisplayName,
                family = Fact(p, "family"), manufacturer = Fact(p, "manufacturer"), mcu = Fact(p, "mcu"),
                pflash = Fact(p, "pflashSize"), dflash = Fact(p, "dflashSize"),
                kwp = new { tx = p.Kwp2000.Channel.TxId, rx = p.Kwp2000.Channel.RxId, status = p.Kwp2000.Channel.Status },
                ccp = new { tx = p.Ccp.Channel.TxId, rx = p.Ccp.Channel.RxId, status = p.Ccp.Channel.Status },
            },
            identity = _identity,
            dtc = _lastDtc,
            image = _image == null ? null : ImageSummary(_image),
            lastRead = _lastRead == null ? null : ImageSummary(_lastRead),
            reference = _reference == null ? null : new { name = _referenceName, size = _reference.Length, sha256 = Hashing.Sha256(_reference) },
            backup = _lastBackup,
            gates,
            buttons = new Dictionary<string, object>
            {
                ["connect"] = Btn(idle && !connected, connected ? "already connected" : null),
                ["disconnect"] = Btn(idle && connected, connected ? null : "not connected"),
                ["identify"] = Btn(idle && active, active ? null : "requires an active connection"),
                ["readDtc"] = Btn(idle && active && p.Policy("readDtc").Enabled, active ? p.Policy("readDtc").Reason : "requires an active connection"),
                ["clearDtc"] = Btn(idle && active && p.Policy("clearDtc").Enabled, active ? p.Policy("clearDtc").Reason : "requires an active connection"),
                ["readFlash"] = Btn(idle && gates["readFlash"].Open, gates["readFlash"].Summary),
                ["readDflash"] = Btn(idle && gates["readDflash"].Open, gates["readDflash"].Summary),
                ["writeFlash"] = Btn(idle && gates["writeFlash"].Open, gates["writeFlash"].Summary),
                ["writeDflash"] = Btn(idle && gates["writeDflash"].Open, gates["writeDflash"].Summary),
                ["openBin"] = Btn(idle, null), ["saveBin"] = Btn(idle && _image != null, _image == null ? "no image loaded" : null),
                ["verify"] = Btn(idle && _image != null, _image == null ? "no image loaded" : null),
                ["importLog"] = Btn(idle, null),
            },
            keyProviders = KeyProviderList(),
            activeKeyProvider = ActiveKey()?.Name,
            pluginErrors = _pluginErrors,
            evidence = new { captures = _evidence.ImportedCaptures.Count, findings = _evidence.Entries.Count, conflicts = _evidence.Entries.Values.Count(e => e.Conflict) },
            analysis = _lastAnalysis == null ? null : AnalysisSummary(_lastAnalysis),
        };
    }

    private List<object> KeyProviderList()
    {
        var list = _keyProviders.Select(k => (object)new { name = k.Name, simulatorOnly = k.SimulatorOnly }).ToList();
        if (_session?.IsSimulator == true) list.Add(new { name = new SimulatorSeedKeyProvider().Name, simulatorOnly = true });
        return list;
    }

    private static object Btn(bool enabled, string? reason) => new { enabled, reason = enabled ? null : reason };

    private static object Fact(EcuProfile p, string key) =>
        p.Ecu.TryGetValue(key, out var v) ? new { value = v.AsString(), status = v.Status, source = v.Source } : new { value = (string?)null, status = "UNKNOWN", source = (string?)null };

    private object ImageSummary(MemoryImage m) => new
    {
        region = m.Region, size = m.Size, sha256 = Hashing.Sha256(m.Data), crc32 = Hashing.Crc32(m.Data).ToString("X8"), origin = m.Origin,
        coverage = Math.Round(m.CoveragePercent(ByteSource.EcuRead, ByteSource.Capture, ByteSource.File), 3),
        fromReference = m.Count(ByteSource.Reference), missing = m.Count(ByteSource.Missing),
        runs = m.Runs().Take(400).Select(r => new { start = r.start, length = r.length, src = r.src.ToString() }),
        expected = Profile.MemoryMap?.Region(m.Region)?.Length,
    };

    private ISeedKeyProvider? ActiveKey()
    {
        if (_activeKey != null) return _activeKey;
        if (_session?.IsSimulator == true) return new SimulatorSeedKeyProvider();
        return _keyProviders.FirstOrDefault(k => !k.SimulatorOnly);
    }

    private object SelectKey(string? name)
    {
        _activeKey = _keyProviders.FirstOrDefault(k => k.Name == name);
        PushState();
        return new { active = ActiveKey()?.Name };
    }

    private GateContext Ctx(MemoryImage? file = null)
    {
        var conn = _session?.Connection;
        string? serial = SerialNumber();
        var backup = _backups.List().FirstOrDefault(b => b.EcuSerial == serial && serial != null && b.Operation.StartsWith("read") && b.CoveragePercent >= 99.999);
        return new GateContext
        {
            Profile = Profile, Connected = conn != null, Passive = conn?.Passive == true, Simulator = _session?.IsSimulator == true,
            KeyProvider = ActiveKey(), BatteryVolts = conn?.BatteryVolts, FileToWrite = file ?? _image,
            Backup = backup, BackupVerified = backup != null && _backups.VerifyIntegrity(backup), EcuSerial = serial,
        };
    }

    private string? SerialNumber() => _identity?.Fields.FirstOrDefault(f => f.Name == "Serial Number" && f.Origin == "ECU")?.Value;

    private Dictionary<string, GateResult> GateStates()
    {
        var c = Ctx();
        return new()
        {
            ["readFlash"] = Gates.ReadMemory(c, "PFLASH"),
            ["readDflash"] = Gates.ReadMemory(c, "DFLASH"),
            ["writeFlash"] = Gates.WriteMemory(Ctx(_image?.Region == "PFLASH" ? _image : null), "PFLASH"),
            ["writeDflash"] = Gates.WriteMemory(Ctx(_image?.Region == "DFLASH" ? _image : null), "DFLASH"),
        };
    }

    // ------------------------------------------------------------------ operations
    private object Connect(string deviceId, bool passive, CancellationToken ct)
    {
        CloseSession();
        var devices = _hw.Enumerate();
        var dev = devices.FirstOrDefault(d => d.Id == deviceId) ?? throw new OperationException("DEVICE", "Device not found: " + deviceId);
        bool sim = deviceId == "sim";
        EcuProfile profile = _realProfile;
        if (sim)
        {
            _simConfig = SimulatorProfile.DefaultConfig(_realProfile, _reference);
            if (_lastAnalysis != null) _simConfig = SimulatorConfig.FromCapture(_lastAnalysis, _simConfig);
            profile = SimulatorProfile.Overlay(_realProfile, _simConfig);
        }
        var ch = _hw.Create(deviceId, () => _simConfig!);
        _session = new EcuSession(_log, profile);
        _session.Can.BusFault += (state, msg) =>
        {
            _log.Error("BUS", $"{state}: {msg}");
            _cts?.Cancel();
            Send("fault", new { state = state.ToString(), message = msg });
            PushState();
        };
        _deviceId = deviceId; _deviceName = dev.Name;
        try
        {
            var info = _session.Connect(ch, passive, sim, ct);
            _log.Info("CONNECT", info.Message + (info.BatteryVolts is double v ? $"  |  battery {v:F2} V" : ""));
            if (!dev.Tested) _log.Warn("CONNECT", $"{dev.Name} is not one of the validated adapters (Scanmatik 2 / 3).");
            return info;
        }
        catch
        {
            _session.Dispose(); _session = null; _deviceId = null; _deviceName = null;
            throw;
        }
    }

    private object? Disconnect()
    {
        _cts?.Cancel();
        CloseSession();
        PushState();
        return null;
    }

    private void CloseSession()
    {
        if (_session != null) { _session.Dispose(); _log.Info("CONNECT", "Disconnected"); }
        _session = null; _deviceId = null; _deviceName = null;
    }

    private DiagnosticEngine Diag()
    {
        if (_session?.Connection is not { Passive: false }) throw new OperationException("NOT_CONNECTED", "Connect in active mode first.");
        return new DiagnosticEngine(_session, _dtcDict);
    }

    private object ReadRegion(string region, CancellationToken ct)
    {
        var gate = Gates.ReadMemory(Ctx(), region);
        if (!gate.Open) throw new OperationException("GATE", gate.Summary);
        var reader = new CcpFlashReader(_session!, ActiveKey());
        var img = reader.Read(region, OnProgress, ct);
        _lastRead = img;
        _image = img;
        _lastBackup = _backups.Save(img, "read", SerialNumber(), _identity?.Fields.FirstOrDefault(f => f.Name == "Software Number")?.Value,
            _session!.IsSimulator ? "simulator" : null);
        _log.Info("BACKUP", $"Saved {_lastBackup.Path}");
        return new { image = ImageSummary(img), backup = _lastBackup };
    }

    private object WriteRegion(string region, string? confirm, CancellationToken ct)
    {
        if (confirm != "WRITE") throw new OperationException("CONFIRM", "Type WRITE to confirm programming.");
        if (_image == null || _image.Region != region) throw new OperationException("FILE", $"Load a {region} image first.");
        var gate = Gates.WriteMemory(Ctx(_image), region);
        if (!gate.Open) throw new OperationException("GATE", gate.Summary);
        var key = ActiveKey()!;
        var engine = new KwpProgrammingEngine(_session!, key, r => new CcpFlashReader(_session!, key).Read(r, OnProgress, ct));
        var report = engine.Write(_image, gate, OnProgress, ct);
        foreach (var s in report.Steps) _log.Write(report.Success ? TraceKind.Info : TraceKind.Warning, "WRITE", s);
        return report;
    }

    private object OpenBin(JsonObject a)
    {
        var (bytes, name) = LoadFileArg(a, "Open BIN", "Binary (*.bin)|*.bin|All files|*.*");
        long pf = Profile.MemoryMap?.Region("PFLASH")?.Length ?? 0x100000, df = Profile.MemoryMap?.Region("DFLASH")?.Length ?? 0x4000;
        string region = Str(a, "region") ?? (bytes.Length == df ? "DFLASH" : "PFLASH");
        var issues = new MemoryManager(Profile.MemoryMap!).ValidateFile(region, bytes);
        _image = MemoryImage.FromFile(region, bytes, name);
        if (bytes.Length < (region == "DFLASH" ? df : pf))
        {
            // keep the file bytes, mark the rest as missing (not silently padded)
            var m = new MemoryImage(region, (int)(region == "DFLASH" ? df : pf)) { Origin = name };
            m.Write(0, bytes, ByteSource.File);
            _image = m;
            issues.Add("Image extended to region size; the extra bytes are marked MISSING (use the reference BIN to complete them).");
        }
        foreach (var i in issues) _log.Warn("FILE", i);
        var analysis = BinaryAnalyzer.Analyze(name, bytes, region == "DFLASH" ? df : pf, Profile.MemoryMap?.Region(region)?.Sectors,
            _identity?.Fields.Where(f => f.Origin == "ECU").Select(f => f.Value ?? ""));
        _log.Info("FILE", $"Opened {name}: {bytes.Length:N0} B, SHA-256 {analysis.Sha256}");
        PushState();
        return new { image = ImageSummary(_image), issues, analysis };
    }

    private object OpenReference(JsonObject a)
    {
        var (bytes, name) = LoadFileArg(a, "Open reference BIN", "Binary (*.bin)|*.bin|All files|*.*");
        _reference = bytes; _referenceName = name;
        _log.Info("FILE", $"Reference BIN {name}: {bytes.Length:N0} B, SHA-256 {Hashing.Sha256(bytes)}");
        PushState();
        return new { name, size = bytes.Length, sha256 = Hashing.Sha256(bytes) };
    }

    private object CompleteFromReference()
    {
        if (_image == null) throw new OperationException("FILE", "No image loaded.");
        if (_reference == null) throw new OperationException("FILE", "Open a reference BIN first.");
        int n = _image.CompleteFromReference(_reference);
        _log.Info("FILE", $"{n:N0} missing bytes taken from reference {_referenceName}; they stay marked REFERENCE in the coverage map.");
        PushState();
        return ImageSummary(_image);
    }

    private object SaveBin(JsonObject a)
    {
        if (_image == null) throw new OperationException("FILE", "No image loaded.");
        if (_image.Count(ByteSource.Missing) > 0) _log.Warn("FILE", $"Saving image with {_image.Count(ByteSource.Missing):N0} MISSING bytes (filled with 0xFF).");
        var path = Str(a, "path") ?? PickSaveFile?.Invoke("Save BIN", $"{_image.Region}_{DateTime.Now:yyyyMMdd_HHmmss}.bin");
        if (path == null)
            return new { download = Convert.ToBase64String(_image.Data), name = $"{_image.Region}_{DateTime.Now:yyyyMMdd_HHmmss}.bin" };
        File.WriteAllBytes(path, _image.Data);
        File.WriteAllText(path + ".coverage.json", JsonSerializer.Serialize(ImageSummary(_image), new JsonSerializerOptions { WriteIndented = true }));
        _log.Info("FILE", $"Saved {path} (SHA-256 {Hashing.Sha256(_image.Data)}) + coverage map");
        return new { path };
    }

    private object Verify(CancellationToken ct)
    {
        if (_image == null) throw new OperationException("FILE", "No image loaded.");
        var region = _image.Region;
        long? expected = Profile.MemoryMap?.Region(region)?.Length;
        var checks = new List<object>
        {
            new { name = "Size", ok = expected == _image.Size, detail = $"{_image.Size:N0} B / expected {expected:N0} B" },
            new { name = "No missing bytes", ok = _image.Count(ByteSource.Missing) == 0, detail = $"{_image.Count(ByteSource.Missing):N0} missing" },
            new { name = "No reference-filled bytes", ok = _image.Count(ByteSource.Reference) == 0, detail = $"{_image.Count(ByteSource.Reference):N0} from reference" },
        };
        CompareResult? vsRead = null, vsEcu = null, vsRef = null;
        if (_lastRead != null && !ReferenceEquals(_lastRead, _image)) vsRead = BinaryCompare.Compare(_image.Data, _lastRead.Data, 16, 500);
        if (_reference != null) vsRef = BinaryCompare.Compare(_image.Data, _reference, 16, 500);
        if (Gates.ReadMemory(Ctx(), region).Open)
        {
            var back = new CcpFlashReader(_session!, ActiveKey()).Read(region, OnProgress, ct);
            vsEcu = BinaryCompare.Compare(_image.Data, back.Data, 16, 500);
            checks.Add(new { name = "Matches ECU read-back", ok = vsEcu.Identical, detail = vsEcu.Identical ? "identical" : $"{vsEcu.DifferentBytes:N0} bytes differ" });
        }
        else checks.Add(new { name = "Matches ECU read-back", ok = false, detail = "read-back not available: " + Gates.ReadMemory(Ctx(), region).Summary });
        return new { sha256 = Hashing.Sha256(_image.Data), checks, vsLastRead = vsRead, vsReference = vsRef, vsEcu };
    }

    private object ImportLog(JsonObject a, CancellationToken ct)
    {
        var (path, name) = LoadFilePathArg(a, "Import capture", "CAN logs (*.trc;*.csv;*.txt;*.asc)|*.trc;*.csv;*.txt;*.asc|All files|*.*");
        var cap = CaptureParser.Parse(path);
        ct.ThrowIfCancellationRequested();
        _log.Info("CAPTURE", $"{name}: {cap.Frames.Count:N0} frames ({cap.Format}), {cap.UnparsedCount} unparsed lines");
        long pf = Profile.MemoryMap?.Region("PFLASH")?.Length ?? 0x100000;
        long df = Profile.MemoryMap?.Region("DFLASH")?.Length ?? 0x4000;
        var analysis = CaptureAnalyzer.Analyze(cap, _reference, pf, df);
        _lastAnalysis = analysis;
        _evidence.Merge(analysis);
        _evidence.Save(_paths.EvidencePath);
        var stem = Path.Combine(_paths.ReportsDir, Path.GetFileNameWithoutExtension(name) + "_" + DateTime.Now.ToString("yyyyMMdd_HHmmss"));
        File.WriteAllText(stem + ".md", CaptureReport.ToMarkdown(analysis, 400));
        File.WriteAllText(stem + ".json", CaptureReport.ToJson(analysis));
        if (analysis.CcpRead?.Image is { } img && analysis.CcpRead.UploadCount + analysis.CcpRead.ShortUpCount > 0)
        {
            File.WriteAllBytes(stem + "_ccp_reconstructed.bin", img.Data);
            _image = img;
            _log.Info("CAPTURE", $"CCP read reconstructed ({analysis.CcpRead.RegionName}, INFERRED by size): {analysis.CcpRead.CoveragePercent:F2} % coverage → {stem}_ccp_reconstructed.bin");
        }
        foreach (var f in analysis.Findings.Where(f => f.Status == EvidenceStatus.Verified).Take(40))
            _log.Info("EVIDENCE", $"{f.Key} = {f.Value}");
        PushState();
        return new { summary = AnalysisSummary(analysis), report = stem + ".md" };
    }

    private static object AnalysisSummary(CaptureAnalysis a) => new
    {
        file = a.SourceName, format = a.File.Format, frames = a.File.Frames.Count, unparsed = a.File.UnparsedCount,
        durationS = Math.Round(a.File.DurationMs / 1000, 3), bitrate = a.File.HeaderBitrate ?? a.InferredBitrate, a.BitrateReason,
        channels = a.Channels.Select(c => new { tx = $"0x{c.tester:X3}", rx = $"0x{c.ecu:X3}", c.protocol, c.messages }),
        phases = a.Phases.Take(60).Select(p => new { p.Name, p.Protocol, start = Math.Round(p.StartMs / 1000, 3), end = Math.Round(p.EndMs / 1000, 3), p.Transactions, p.Summary }),
        transactions = a.Transactions.Count, ccpTransactions = a.CcpTransactions.Count,
        nrc = a.NrcEvents.GroupBy(n => $"0x{n.Nrc:X2} {n.Name}").Select(g => new { nrc = g.Key, count = g.Count() }),
        ccpRead = a.CcpRead == null ? null : new { region = a.CcpRead.RegionName, a.CcpRead.CoveragePercent, a.CcpRead.UniqueBytes, a.CcpRead.DuplicateBytes, a.CcpRead.ConflictingBytes, missing = a.CcpRead.MissingRanges.Count, a.CcpRead.BytesPerSecond, a.CcpRead.ReferenceMatches, a.CcpRead.ReferenceMismatches },
        programming = a.Programming == null ? null : new { a.Programming.TransferCompletedOk, segments = a.Programming.Segments.Count, problems = a.Programming.Problems.Take(20) },
        timing = a.Timing,
        unknown = a.Unknown.Take(30),
        findings = a.Findings.Select(f => new { f.Key, f.Value, status = EvidenceText.Label(f.Status), f.Source }),
    };

    private object HexPage(int offset, int rows, string which)
    {
        var img = which switch { "read" => _lastRead, _ => _image } ?? throw new OperationException("FILE", "No image.");
        var cmp = which == "image" ? (_lastRead != null && !ReferenceEquals(_lastRead, _image) ? _lastRead.Data : _reference) : null;
        var region = img.Region;
        return new
        {
            size = img.Size, offset, region,
            rows = HexView.Page(img.Data, offset, rows, img.Source, cmp),
            sector = new MemoryManager(Profile.MemoryMap!).SectorAt(region, offset)?.Label,
        };
    }

    private object Compare()
    {
        if (_image == null) throw new OperationException("FILE", "No image loaded.");
        var other = _lastRead != null && !ReferenceEquals(_lastRead, _image) ? _lastRead.Data : _reference
                    ?? throw new OperationException("FILE", ReferenceEquals(_lastRead, _image)
                        ? "The open image is the ECU read itself. Open a reference BIN (Memory tab) to compare against it."
                        : "Nothing to compare with: read the ECU or open a reference BIN.");
        var r = BinaryCompare.Compare(_image.Data, other, 16, 2000);
        return new { r.SizeA, r.SizeB, r.DifferentBytes, r.ShaA, r.ShaB, ranges = r.Ranges.Take(2000), identical = r.Identical };
    }

    private object SaveDtc(string format, string? path)
    {
        if (_lastDtc == null) throw new OperationException("DTC", "Read DTCs first.");
        path ??= PickSaveFile?.Invoke("Save DTC report", $"DTC_{DateTime.Now:yyyyMMdd_HHmmss}.{format}")
                 ?? Path.Combine(_paths.ReportsDir, $"DTC_{DateTime.Now:yyyyMMdd_HHmmss}.{format}");
        DiagnosticEngine.SaveDtcReport(_lastDtc, _identity, path);
        _log.Info("DTC", "Report saved: " + path);
        return new { path, content = File.ReadAllText(path) };
    }

    // ------------------------------------------------------------------ file args
    private (byte[] bytes, string name) LoadFileArg(JsonObject a, string title, string filter)
    {
        var (path, name) = LoadFilePathArg(a, title, filter);
        return (File.ReadAllBytes(path), name);
    }

    private (string path, string name) LoadFilePathArg(JsonObject a, string title, string filter)
    {
        if (Str(a, "base64") is string b64)
        {
            var name = Path.GetFileName(Str(a, "name") ?? "upload.bin");
            var p = Path.Combine(_paths.UploadsDir, DateTime.Now.ToString("yyyyMMdd_HHmmss_") + name);
            File.WriteAllBytes(p, Convert.FromBase64String(b64));
            return (p, name);
        }
        var path = Str(a, "path") ?? PickOpenFile?.Invoke(title, filter) ?? throw new OperationException("CANCELLED", "No file selected.");
        if (!File.Exists(path)) throw new OperationException("FILE", "File not found: " + path);
        return (path, Path.GetFileName(path));
    }

    private static string? Str(JsonObject a, string k) => a[k] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    private static bool Bool(JsonObject a, string k) => a[k] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
    private static int Int(JsonObject a, string k, int d = 0) => a[k] is JsonValue v && v.TryGetValue<int>(out var i) ? i : d;

    public void Dispose()
    {
        _flush.Dispose();
        _session?.Dispose();
    }
}
