using System.Drawing.Drawing2D;
using Microsoft.Win32;

namespace MonitorControl;

/// <summary>Application root: tray icon, popup, overlays and the WebSocket server.</summary>
internal sealed class TrayContext : ApplicationContext
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValue = "MonitorControl";

    private readonly AppSettings _settings;
    private readonly MonitorManager _manager;
    private readonly OverlayManager _overlays;
    private readonly ControlServer _server;
    private readonly NotifyIcon _tray;
    private readonly Icon _icon;
    private readonly TrayPopup _popup;
    private readonly Control _ui;
    private readonly ToolStripMenuItem _autostartItem;
    private readonly ToolStripMenuItem _serverItem;

    public TrayContext()
    {
        _settings = AppSettings.Load();

        // Hidden control used to marshal calls onto the UI thread.
        _ui = new Control();
        _ui.CreateControl();

        _manager = new MonitorManager(_settings);
        _overlays = new OverlayManager(_settings);
        _popup = new TrayPopup(_manager, _overlays, _settings);
        _server = new ControlServer(_settings, _manager, new UiOverlayBridge(this));

        _autostartItem = new ToolStripMenuItem("Mit Windows starten", null, (_, _) => ToggleAutostart()) { Checked = IsAutostartEnabled() };
        _serverItem = new ToolStripMenuItem($"WebSocket: ws://127.0.0.1:{_settings.Port}/") { Enabled = false };

        var menu = new ContextMenuStrip();
        menu.Items.Add("Helligkeit…", null, (_, _) => _popup.ShowNearTray());
        menu.Items.Add("Monitore anzeigen", null, (_, _) => IdentifyAll());
        menu.Items.Add("Monitore neu suchen", null, async (_, _) => await _manager.RefreshAsync());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_serverItem);
        menu.Items.Add("Einstellungen öffnen", null, (_, _) => OpenSettings());
        menu.Items.Add(_autostartItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Beenden", null, (_, _) => ExitThread());

        _icon = CreateIcon();
        _tray = new NotifyIcon
        {
            Icon = _icon,
            Text = "Monitor Control",
            ContextMenuStrip = menu,
            Visible = true,
        };
        _tray.MouseClick += (_, e) =>
        {
            if (e.Button != MouseButtons.Left) return;
            if (_popup.Visible) _popup.Hide();
            else _popup.ShowNearTray();
        };

        _manager.Changed += snapshot => OnUi(() =>
        {
            if (_popup.Visible) _popup.Update(snapshot);
            UpdateTooltip(snapshot);
        });

        _ = StartServerAsync();
    }

    private async Task StartServerAsync()
    {
        try
        {
            await _server.StartAsync();
        }
        catch (Exception ex)
        {
            Log.Error("WebSocket server failed to start", ex);
            OnUi(() =>
            {
                _serverItem.Text = $"WebSocket: Port {_settings.Port} belegt";
                _tray.ShowBalloonTip(5000, "Monitor Control",
                    $"WebSocket-Server konnte nicht auf Port {_settings.Port} starten.", ToolTipIcon.Warning);
            });
        }
    }

    // ------------------------------------------------------------------ overlays (UI thread)

    public void OnUi(Action action)
    {
        if (_ui.IsDisposed) return;
        if (_ui.InvokeRequired) _ui.BeginInvoke(action);
        else action();
    }

    private void IdentifyAll()
    {
        foreach (var monitor in _manager.Snapshot.Where(m => m.Available))
            _overlays.Show(monitor, null, TimeSpan.FromSeconds(3));
    }

    /// <summary>Lets the server thread drive overlays safely.</summary>
    internal sealed class UiOverlayBridge(TrayContext owner) : IOverlayController
    {
        public void Show(IReadOnlyList<MonitorState> monitors, Color? color, TimeSpan duration) =>
            owner.OnUi(() =>
            {
                foreach (var m in monitors) owner._overlays.Show(m, color, duration);
            });

        public void Hide(string? monitorId) => owner.OnUi(() => owner._overlays.Hide(monitorId));
    }

    // ------------------------------------------------------------------ misc

    private void UpdateTooltip(IReadOnlyList<MonitorState> snapshot)
    {
        var parts = snapshot.Where(m => m.Available && m.Brightness.HasValue).Select(m => $"{m.Name}: {m.Brightness}%");
        var text = "Monitor Control\n" + string.Join("\n", parts);
        _tray.Text = text.Length > 127 ? text[..127] : text;
    }

    private void OpenSettings()
    {
        _settings.Save(); // make sure the file exists
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(AppSettings.FilePath) { UseShellExecute = true });
        _tray.ShowBalloonTip(4000, "Monitor Control", "Änderungen an settings.json werden nach einem Neustart der App übernommen.", ToolTipIcon.Info);
    }

    private static bool IsAutostartEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(RunValue) is string;
    }

    private void ToggleAutostart()
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (IsAutostartEnabled()) key.DeleteValue(RunValue, false);
        else key.SetValue(RunValue, $"\"{Environment.ProcessPath}\"");
        _autostartItem.Checked = IsAutostartEnabled();
    }

    private static Icon CreateIcon()
    {
        // Simple "sun" glyph so we don't need a binary .ico asset.
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using var pen = new Pen(Color.FromArgb(255, 200, 40), 2.6f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            for (var i = 0; i < 8; i++)
            {
                var angle = i * Math.PI / 4;
                g.DrawLine(pen,
                    16 + (float)(Math.Cos(angle) * 11), 16 + (float)(Math.Sin(angle) * 11),
                    16 + (float)(Math.Cos(angle) * 15), 16 + (float)(Math.Sin(angle) * 15));
            }
            using var brush = new SolidBrush(Color.FromArgb(255, 200, 40));
            g.FillEllipse(brush, 9, 9, 14, 14);
        }
        var handle = bmp.GetHicon();
        var icon = (Icon)Icon.FromHandle(handle).Clone();
        Native.DestroyIcon(handle);
        return icon;
    }

    protected override void ExitThreadCore()
    {
        _tray.Visible = false;
        try { _server.StopAsync().Wait(TimeSpan.FromSeconds(2)); } catch { /* shutting down */ }
        _manager.Dispose();
        _overlays.Dispose();
        _popup.Dispose();
        _tray.Dispose();
        _icon.Dispose();
        _ui.Dispose();
        base.ExitThreadCore();
    }
}

public interface IOverlayController
{
    void Show(IReadOnlyList<MonitorState> monitors, Color? color, TimeSpan duration);
    void Hide(string? monitorId);
}
