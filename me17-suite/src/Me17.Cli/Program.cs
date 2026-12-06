using System.Net;
using System.Net.WebSockets;
using System.Text;
using Me17.Core.Can;
using Me17.Core.Capture;
using Me17.Core.Diagnostics;
using Me17.Core.Engine;
using Me17.Core.Profiles;
using Me17.Core.Programming;
using Me17.Core.Simulation;
using Me17.Services;

namespace Me17.Cli;

public static class Program
{
    public static int Main(string[] args)
    {
        if (args.Length == 0) return Usage();
        try
        {
            return args[0] switch
            {
                "analyze" => Analyze(args[1..]),
                "serve" => Serve(args[1..]),
                "record-sim" => RecordSim(args[1..]),
                "devices" => Devices(),
                _ => Usage(),
            };
        }
        catch (Exception ex) { Console.Error.WriteLine("error: " + ex.Message); return 1; }
    }

    static int Usage()
    {
        Console.WriteLine("""
            ME17 Suite command line
              me17 analyze <capture.trc|csv|txt>... [--ref reference.bin] [--out dir] [--evidence store.json]
              me17 serve [--port 8417] [--data dir]          run the UI in a browser against the real engines
              me17 record-sim <out-dir>                      record SIMULATED captures (identify, DTC, clear, CCP read)
              me17 devices                                   list J2534 / PCAN adapters
            """);
        return 2;
    }

    static string? Opt(string[] a, string name) { int i = Array.IndexOf(a, name); return i >= 0 && i + 1 < a.Length ? a[i + 1] : null; }

    static int Analyze(string[] a)
    {
        var files = new List<string>();
        for (int i = 0; i < a.Length; i++) { if (a[i].StartsWith("--")) { i++; continue; } files.Add(a[i]); }
        var refPath = Opt(a, "--ref");
        var outDir = Opt(a, "--out") ?? "analysis";
        var storePath = Opt(a, "--evidence") ?? Path.Combine(outDir, "evidence-store.json");
        Directory.CreateDirectory(outDir);
        var reference = refPath != null ? File.ReadAllBytes(refPath) : null;
        var store = EvidenceStore.Load(storePath);
        var md = new StringBuilder("# Capture analysis\n\n");
        foreach (var f in files)
        {
            Console.WriteLine($"== {f}");
            var cap = CaptureParser.Parse(f);
            var an = CaptureAnalyzer.Analyze(cap, reference);
            store.Merge(an);
            var stem = Path.Combine(outDir, Path.GetFileNameWithoutExtension(f));
            File.WriteAllText(stem + ".md", CaptureReport.ToMarkdown(an, 400));
            File.WriteAllText(stem + ".json", CaptureReport.ToJson(an));
            if (an.CcpRead?.Image is { } img && an.CcpRead.UploadCount + an.CcpRead.ShortUpCount > 0)
                File.WriteAllBytes(stem + "_ccp_reconstructed.bin", img.Data);
            md.AppendLine(CaptureReport.ToMarkdown(an, 120));
            Console.WriteLine($"   {cap.Frames.Count:N0} frames, {an.Transactions.Count} diagnostic transactions, {an.CcpTransactions.Count} CCP transactions, {an.Findings.Count} findings");
            foreach (var p in an.Phases.Take(20)) Console.WriteLine($"   phase: {p.Name,-24} {p.Protocol,-8} {p.StartMs / 1000,8:F3}s  {p.Summary}");
        }
        store.Save(storePath);
        File.WriteAllText(Path.Combine(outDir, "CAPTURE_ANALYSIS.generated.md"), md.ToString());
        Console.WriteLine($"Reports in {Path.GetFullPath(outDir)}; evidence store: {store.Entries.Count} keys from {store.ImportedCaptures.Count} capture(s)");
        foreach (var e in store.Entries.Values.Where(e => e.Conflict)) Console.WriteLine($"   CONFLICT {e.Key}: {string.Join(" | ", e.Values)}");
        return 0;
    }

    static int Devices()
    {
        foreach (var d in new Me17.Hardware.HardwareManager().Enumerate())
            Console.WriteLine($"{d.Kind,-10} {d.Name,-40} {(d.Preferred ? "[Scanmatik]" : "")} {d.Detail}");
        return 0;
    }

    /// <summary>Produces SIMULATED .trc captures by running the real engines against the simulator.</summary>
    static int RecordSim(string[] a)
    {
        var dir = a.Length > 0 ? a[0] : "sim-captures";
        Directory.CreateDirectory(dir);
        var baseDir = AppContext.BaseDirectory;
        var profile = EcuProfile.Load(Path.Combine(baseDir, "profiles", "Bosch_ME17.9.11.1", "ECU_PROFILE.json"));
        var dict = DtcDictionary.Load(Path.Combine(baseDir, "profiles", "dtc_descriptions.json"));

        void Rec(string name, Action<EcuSession, DiagnosticEngine> body, double timeScale = 1.0)
        {
            var cfg = SimulatorProfile.DefaultConfig(profile, null);
            cfg.TimeScale = timeScale;
            var simProfile = SimulatorProfile.Overlay(profile, cfg);
            var rec = new RecordingChannel(new SimulatedEcu(cfg));
            var log = new TraceLog();
            using var s = new EcuSession(log, simProfile);
            s.Connect(rec, false, true);
            body(s, new DiagnosticEngine(s, dict));
            Thread.Sleep(50);
            s.Disconnect();
            List<CanFrame> frames; lock (rec.Frames) frames = rec.Frames.ToList();
            TrcWriter.Write(Path.Combine(dir, name), frames, "SIMULATED capture produced by ME17 Suite simulator — not a real ECU");
            Console.WriteLine($"{name}: {frames.Count} frames");
        }
        Rec("SIM_identification.trc", (s, d) => d.Identify());
        Rec("SIM_read_dtc.trc", (s, d) => d.ReadDtc());
        Rec("SIM_clear_dtc.trc", (s, d) => d.ClearDtc(), 0.2);
        Rec("SIM_read_flash_ccp.trc", (s, d) =>
        {
            var r = new CcpFlashReader(s, new SimulatorSeedKeyProvider());
            r.Read("DFLASH", null, CancellationToken.None); // 16 KiB keeps the sample small
        });
        return 0;
    }

    static int Serve(string[] a)
    {
        int port = int.Parse(Opt(a, "--port") ?? "8417");
        var data = Opt(a, "--data") ?? Path.Combine(Path.GetTempPath(), "ME17Suite");
        var paths = new AppPaths { AppDir = AppContext.BaseDirectory, DataDir = data };
        var ui = Path.Combine(AppContext.BaseDirectory, "ui");
        using var app = new AppController(paths);
        var sockets = new List<(WebSocket ws, SemaphoreSlim gate)>();
        app.Emit += json =>
        {
            List<(WebSocket, SemaphoreSlim)> snap; lock (sockets) snap = sockets.ToList();
            foreach (var (ws, g) in snap) _ = SendAsync(ws, g, json);
        };
        var http = new HttpListener();
        http.Prefixes.Add($"http://localhost:{port}/");
        http.Start();
        Console.WriteLine($"ME17 Suite UI: http://localhost:{port}/   (data: {data})  Ctrl+C to stop");
        while (true)
        {
            var ctx = http.GetContext();
            if (ctx.Request.IsWebSocketRequest) { _ = HandleSocket(ctx, app, sockets); continue; }
            var rel = Uri.UnescapeDataString(ctx.Request.Url!.AbsolutePath.TrimStart('/'));
            if (rel.Length == 0) rel = "index.html";
            var file = Path.GetFullPath(Path.Combine(ui, rel));
            if (!file.StartsWith(Path.GetFullPath(ui)) || !File.Exists(file)) { ctx.Response.StatusCode = 404; ctx.Response.Close(); continue; }
            ctx.Response.ContentType = Path.GetExtension(file) switch
            {
                ".html" => "text/html; charset=utf-8", ".css" => "text/css", ".js" => "application/javascript", ".svg" => "image/svg+xml",
                ".png" => "image/png", ".woff2" => "font/woff2", _ => "application/octet-stream",
            };
            var bytes = File.ReadAllBytes(file);
            ctx.Response.OutputStream.Write(bytes);
            ctx.Response.Close();
        }
    }

    static async Task HandleSocket(HttpListenerContext ctx, AppController app, List<(WebSocket, SemaphoreSlim)> sockets)
    {
        var wsc = await ctx.AcceptWebSocketAsync(null);
        var ws = wsc.WebSocket;
        var gate = new SemaphoreSlim(1);
        lock (sockets) sockets.Add((ws, gate));
        var buf = new byte[1 << 16];
        try
        {
            while (ws.State == WebSocketState.Open)
            {
                using var ms = new MemoryStream();
                WebSocketReceiveResult r;
                do { r = await ws.ReceiveAsync(buf, CancellationToken.None); ms.Write(buf, 0, r.Count); } while (!r.EndOfMessage);
                if (r.MessageType == WebSocketMessageType.Close) break;
                var msg = Encoding.UTF8.GetString(ms.ToArray());
                _ = Task.Run(async () => await SendAsync(ws, gate, await app.HandleJsonAsync(msg)));
            }
        }
        catch { }
        finally { lock (sockets) sockets.RemoveAll(s => s.Item1 == ws); }
    }

    static async Task SendAsync(WebSocket ws, SemaphoreSlim gate, string json)
    {
        await gate.WaitAsync();
        try { if (ws.State == WebSocketState.Open) await ws.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, CancellationToken.None); }
        catch { }
        finally { gate.Release(); }
    }
}
