using System.Runtime.InteropServices;
using Me17.Services;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace Me17.App;

internal static class Program
{
    [DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint ms);
    [DllImport("winmm.dll")] private static extern uint timeEndPeriod(uint ms);

    [STAThread]
    private static void Main()
    {
        timeBeginPeriod(1); // 1 ms scheduler resolution for CAN polling and ISO-TP STmin
        try
        {
            ApplicationConfiguration.Initialize();
            Application.Run(new MainForm());
        }
        finally { timeEndPeriod(1); }
    }
}

/// <summary>Native window hosting the HTML/CSS/JS interface in WebView2 and bridging it to <see cref="AppController"/>.</summary>
internal sealed class MainForm : Form
{
    private readonly WebView2 _web = new() { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.FromArgb(0x12, 0x15, 0x18) };
    private readonly AppController _app;

    public MainForm()
    {
        Text = "ME17 Suite — Bosch ME17.9.11.1";
        MinimumSize = new Size(1200, 760);
        WindowState = FormWindowState.Maximized;
        BackColor = Color.FromArgb(0x12, 0x15, 0x18);
        Controls.Add(_web);
        _app = new AppController(new AppPaths());
        _app.PickOpenFile = (title, filter) => OnUi(() =>
        {
            using var d = new OpenFileDialog { Title = title, Filter = filter };
            return d.ShowDialog(this) == DialogResult.OK ? d.FileName : null;
        });
        _app.PickSaveFile = (title, name) => OnUi(() =>
        {
            using var d = new SaveFileDialog { Title = title, FileName = name, Filter = "All files|*.*" };
            return d.ShowDialog(this) == DialogResult.OK ? d.FileName : null;
        });
        _app.Emit += json => Post(json);
        Load += async (_, _) => await InitAsync();
        FormClosing += (_, e) =>
        {
            if (_app.BusyOperation?.StartsWith("WRITE") == true)
            {
                MessageBox.Show(this, "Programming is in progress. Closing now would leave the ECU unprogrammed.", "ME17 Suite", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                e.Cancel = true;
                return;
            }
            _app.Dispose();
        };
    }

    private async Task InitAsync()
    {
        try
        {
            var env = await CoreWebView2Environment.CreateAsync(null,
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ME17Suite", "WebView2"));
            await _web.EnsureCoreWebView2Async(env);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Microsoft Edge WebView2 Runtime is required.\n\n" + ex.Message, "ME17 Suite", MessageBoxButtons.OK, MessageBoxIcon.Error);
            Close();
            return;
        }
        var core = _web.CoreWebView2;
        core.Settings.AreDevToolsEnabled = System.Diagnostics.Debugger.IsAttached;
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.AreDefaultContextMenusEnabled = false;
        core.SetVirtualHostNameToFolderMapping("app.me17", Path.Combine(AppContext.BaseDirectory, "ui"), CoreWebView2HostResourceAccessKind.Deny);
        core.WebMessageReceived += async (_, e) =>
        {
            var msg = e.TryGetWebMessageAsString();
            var reply = await _app.HandleJsonAsync(msg);
            Post(reply);
        };
        core.NewWindowRequested += (_, e) => e.Handled = true; // no pop-ups
        core.Navigate("https://app.me17/index.html");
    }

    private void Post(string json)
    {
        if (IsDisposed) return;
        if (InvokeRequired) { BeginInvoke(() => Post(json)); return; }
        _web.CoreWebView2?.PostWebMessageAsString(json);
    }

    private T OnUi<T>(Func<T> f) => InvokeRequired ? (T)Invoke(f) : f();
}
