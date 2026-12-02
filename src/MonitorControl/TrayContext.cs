using System.Drawing.Drawing2D;

namespace MonitorControl;

/// <summary>Application root: tray icon, popup, overlays, settings window and the WebSocket server.</summary>
internal sealed class TrayContext : ApplicationContext
{
    private readonly SettingsStore _store;
    private readonly MonitorManager _manager;
    private readonly OverlayManager _overlays;
    private readonly ControlServer _server;
    private readonly NotifyIcon _tray;
    private readonly Icon _icon;
    private readonly TrayPopup _popup;
    private readonly Control _ui;
    private readonly ToolStripMenuItem _autostartItem;
    private readonly ToolStripMenuItem _serverItem;
    private SettingsForm? _settingsForm;

    public TrayContext(bool showSettings = false)
    {
        _store = new SettingsStore(AppSettings.Load());

        // Hidden control used to marshal calls onto the UI thread.
        _ui = new Control();
        _ui.CreateControl();

        _manager = new MonitorManager(_store);
        _overlays = new OverlayManager(_store);
        _popup = new TrayPopup(_manager, _overlays, _store);
        _server = new ControlServer(_store, _manager, new UiOverlayBridge(this));

        _autostartItem = new ToolStripMenuItem("Mit Windows starten", null, (_, _) => ToggleAutostart()) { Checked = Autostart.IsEnabled };
        _serverItem = new ToolStripMenuItem { Enabled = false };

        var menu = new ContextMenuStrip();
        menu.Items.Add("Helligkeit…", null, (_, _) => _popup.ShowNearTray());
        menu.Items.Add("Monitore anzeigen", null, (_, _) => IdentifyAll());
        menu.Items.Add("Monitore neu suchen", null, async (_, _) => await _manager.RefreshAsync());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_serverItem);
        menu.Items.Add("Einstellungen…", null, (_, _) => ShowSettings());
        menu.Items.Add(_autostartItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Beenden", null, (_, _) => ExitThread());
        menu.Opening += (_, _) =>
        {
            _autostartItem.Checked = Autostart.IsEnabled;
            UpdateServerItem();
        };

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
        _tray.DoubleClick += (_, _) => ShowSettings();

        _manager.Changed += snapshot => OnUi(() =>
        {
            if (_popup.Visible) _popup.Update(snapshot);
            UpdateTooltip(snapshot);
        });

        UpdateServerItem();
        _ = StartServerAsync();
        if (showSettings) _ui.BeginInvoke(ShowSettings);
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
            var port = _store.Current.Port;
            OnUi(() => _tray.ShowBalloonTip(5000, "Monitor Control",
                $"WebSocket-Server konnte nicht auf Port {port} starten. Port unter Einstellungen → Verbindung ändern.",
                ToolTipIcon.Warning));
        }
        OnUi(UpdateServerItem);
    }

    // ------------------------------------------------------------------ settings

    private void ShowSettings()
    {
        if (_settingsForm is { IsDisposed: false })
        {
            if (_settingsForm.WindowState == FormWindowState.Minimized) _settingsForm.WindowState = FormWindowState.Normal;
            _settingsForm.Activate();
            return;
        }
        _popup.Hide();
        _settingsForm = new SettingsForm(_store, _manager, _overlays, _server, ApplySettingsAsync);
        _settingsForm.FormClosed += (_, _) => _settingsForm = null;
        _settingsForm.Show();
        _settingsForm.Activate();
    }

    /// <summary>Validate, store and apply new settings live. Returns an error message or null.</summary>
    private async Task<string?> ApplySettingsAsync(AppSettings next)
    {
        var current = _store.Current;
        var portChanged = next.Port != current.Port || _server.ListeningPort != next.Port;
        if (portChanged && !_server.IsPortAvailable(next.Port))
            return $"Port {next.Port} ist bereits belegt. Bitte einen anderen Port wählen.";

        var tokenChanged = next.Token != current.Token;
        _store.Update(next);

        if (portChanged)
        {
            try
            {
                await _server.RestartAsync();
            }
            catch (Exception ex)
            {
                Log.Error("Restarting WebSocket server failed", ex);
                UpdateServerItem();
                return $"Der Server konnte auf Port {next.Port} nicht gestartet werden: {ex.Message}";
            }
        }
        else if (tokenChanged)
        {
            _server.DisconnectAll();
        }

        UpdateServerItem();
        return null;
    }

    private void UpdateServerItem()
    {
        _serverItem.Text = _server.ListeningPort is int port
            ? $"WebSocket: ws://127.0.0.1:{port}/ ({_server.ClientCount} verbunden)"
            : $"WebSocket: läuft nicht (Port {_store.Current.Port} belegt?)";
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

    private void ToggleAutostart()
    {
        Autostart.Set(!Autostart.IsEnabled);
        _autostartItem.Checked = Autostart.IsEnabled;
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
        _settingsForm?.Close();
        // Run on the thread pool: blocking the UI thread on a task that resumes on it would deadlock.
        try { Task.Run(_server.StopAsync).Wait(TimeSpan.FromSeconds(4)); } catch { /* shutting down */ }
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
