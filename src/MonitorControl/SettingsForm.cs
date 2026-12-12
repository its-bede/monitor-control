using System.Security.Cryptography;

namespace MonitorControl;

/// <summary>
/// Settings window. Edits a clone of the current settings; "Übernehmen"/"OK" hands the clone
/// to <see cref="SettingsApplier"/>, which validates, stores and applies it live.
/// </summary>
internal sealed class SettingsForm : Form
{
    /// <summary>Validates and applies new settings; returns an error message or null on success.</summary>
    public delegate Task<string?> SettingsApplier(AppSettings next);

    private readonly SettingsStore _store;
    private readonly MonitorManager _manager;
    private readonly OverlayManager _overlays;
    private readonly ControlServer _server;
    private readonly SettingsApplier _apply;

    private readonly TabControl _tabs = new() { Dock = DockStyle.Fill };
    private readonly Button _ok = new() { Text = "OK", AutoSize = true, MinimumSize = new Size(90, 0) };
    private readonly Button _cancel = new() { Text = "Abbrechen", AutoSize = true, MinimumSize = new Size(90, 0), DialogResult = DialogResult.Cancel };
    private readonly Button _applyButton = new() { Text = "Übernehmen", AutoSize = true, MinimumSize = new Size(90, 0) };

    // Monitors
    private readonly List<(string Id, MonitorState? State, TextBox Name)> _monitorRows = [];

    // Inputs
    private readonly DataGridView _inputGrid = new()
    {
        Dock = DockStyle.Fill,
        AllowUserToAddRows = true,
        AllowUserToResizeRows = false,
        RowHeadersVisible = false,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
        SelectionMode = DataGridViewSelectionMode.CellSelect,
        BorderStyle = BorderStyle.None,
    };

    // Appearance
    private readonly Button _colorButton = new() { Width = 90, Height = 28, FlatStyle = FlatStyle.Flat };
    private readonly NumericUpDown _thickness = new() { Minimum = 2, Maximum = 60, Width = 90 };
    private readonly NumericUpDown _step = new() { Minimum = 1, Maximum = 25, Width = 90 };
    private Color _frameColor;

    // Connection
    private readonly NumericUpDown _port = new() { Minimum = 1024, Maximum = 65535, Width = 110 };
    private readonly TextBox _token = new() { Width = 260, PlaceholderText = "(kein Token)" };
    private readonly Label _url = new() { AutoSize = true };
    private readonly Label _clients = new() { AutoSize = true };

    // General
    private readonly CheckBox _autostart = new() { Text = "Mit Windows starten", AutoSize = true };
    private readonly NumericUpDown _poll = new() { Minimum = 0, Maximum = 3600, Width = 90 };

    public SettingsForm(SettingsStore store, MonitorManager manager, OverlayManager overlays,
        ControlServer server, SettingsApplier apply)
    {
        _store = store;
        _manager = manager;
        _overlays = overlays;
        _server = server;
        _apply = apply;

        Text = "Monitor Control – Einstellungen";
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.Sizable;
        MinimizeBox = false;
        MaximizeBox = false;
        ShowInTaskbar = true;
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = SystemFonts.MessageBoxFont ?? Font;
        ClientSize = new Size(620, 480);
        MinimumSize = new Size(560, 440);
        CancelButton = _cancel;
        AcceptButton = _ok;

        var settings = store.Current;
        _tabs.TabPages.Add(BuildMonitorsTab(settings));
        _tabs.TabPages.Add(BuildInputsTab(settings));
        _tabs.TabPages.Add(BuildAppearanceTab(settings));
        _tabs.TabPages.Add(BuildConnectionTab(settings));
        _tabs.TabPages.Add(BuildGeneralTab(settings));

        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            FlowDirection = FlowDirection.RightToLeft,
            AutoSize = true,
            Padding = new Padding(8),
        };
        buttons.Controls.AddRange([_applyButton, _cancel, _ok]);

        Controls.Add(_tabs);
        Controls.Add(buttons);

        _ok.Click += async (_, _) => { if (await ApplyAsync()) Close(); };
        _applyButton.Click += async (_, _) => await ApplyAsync();
        // The form is shown modelessly (TrayContext.ShowSettings), so DialogResult alone does not
        // close it. Explicitly close and discard; nothing was stored, so the edits are simply lost.
        _cancel.Click += (_, _) => Close();

        _server.ClientsChanged += OnClientsChanged;
        FormClosed += (_, _) =>
        {
            _server.ClientsChanged -= OnClientsChanged;
            _overlays.Hide(null);
        };
        UpdateConnectionLabels();
    }

    // ------------------------------------------------------------------ tabs

    private readonly TableLayoutPanel _monitorLayout = new() { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2 };
    private string _monitorKey = "";

    private TabPage BuildMonitorsTab(AppSettings settings)
    {
        var page = new TabPage("Monitore") { Padding = new Padding(12), AutoScroll = true };
        _monitorLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        _monitorLayout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        PopulateMonitors(settings.MonitorNames);

        // The window may open before monitors are detected (e.g. right after start): follow changes.
        _manager.Changed += OnMonitorsChanged;
        FormClosed += (_, _) => _manager.Changed -= OnMonitorsChanged;

        page.Controls.Add(_monitorLayout);
        return page;
    }

    private void OnMonitorsChanged(IReadOnlyList<MonitorState> snapshot)
    {
        if (!IsHandleCreated || IsDisposed) return;
        BeginInvoke(() =>
        {
            if (IsDisposed || MonitorKey(snapshot) == _monitorKey) return;
            // Keep what the user typed so far.
            var names = _monitorRows.ToDictionary(r => r.Id, r => r.Name.Text);
            foreach (var (id, name) in _store.Current.MonitorNames) names.TryAdd(id, name);
            PopulateMonitors(names);
        });
    }

    private static string MonitorKey(IReadOnlyList<MonitorState> snapshot) =>
        string.Join("|", snapshot.Select(m => $"{m.Id}:{m.Available}:{m.Index}"));

    private void PopulateMonitors(IReadOnlyDictionary<string, string> names)
    {
        var layout = _monitorLayout;
        layout.SuspendLayout();
        foreach (Control c in layout.Controls.Cast<Control>().ToList()) c.Dispose();
        layout.Controls.Clear();
        layout.RowStyles.Clear();
        _monitorRows.Clear();

        var intro = Hint("Eigene Namen erscheinen im Tray-Menü, im Rahmen und auf dem Stream Deck. " +
                         "Leer lassen für den Modellnamen. Beim Bearbeiten wird der Monitor farbig umrandet.");
        layout.Controls.Add(intro, 0, 0);
        layout.SetColumnSpan(intro, 2);
        layout.RowCount = 1;

        var snapshot = _manager.Snapshot;
        _monitorKey = MonitorKey(snapshot);
        var ids = snapshot.Select(m => m.Id)
            .Concat(names.Keys.Where(k => !string.IsNullOrWhiteSpace(names[k]) && snapshot.All(m => m.Id != k)))
            .ToList();

        if (ids.Count == 0)
        {
            layout.Controls.Add(new Label { Text = "Noch keine Monitore erkannt …", AutoSize = true }, 0, 1);
            layout.RowCount = 2;
        }

        foreach (var id in ids)
        {
            var state = snapshot.FirstOrDefault(m => m.Id == id);
            var defaultName = state != null ? $"{state.Model} ({state.Index + 1})" : id;

            var info = new Label
            {
                AutoSize = true,
                ForeColor = SystemColors.GrayText,
                Margin = new Padding(3, 10, 3, 0),
                Text = state == null
                    ? $"{id} · nicht verbunden"
                    : $"{state.Model} · {id} · {state.Bounds.Width}×{state.Bounds.Height}" + (state.Available ? "" : " · nicht verbunden"),
            };
            var name = new TextBox
            {
                Dock = DockStyle.Fill,
                PlaceholderText = defaultName,
                Text = names.TryGetValue(id, out var custom) ? custom : "",
            };
            var show = new Button { Text = "Anzeigen", AutoSize = true, Enabled = state?.Available == true };

            if (state?.Available == true)
            {
                string Label() => string.IsNullOrWhiteSpace(name.Text) ? defaultName : name.Text.Trim();
                name.Enter += (_, _) => _overlays.Show(state, null, TimeSpan.Zero, Label());
                name.TextChanged += (_, _) => { if (name.Focused) _overlays.Show(state, null, TimeSpan.Zero, Label()); };
                name.Leave += (_, _) => _overlays.Hide(state.Id);
                show.Click += (_, _) => _overlays.Show(state, null, TimeSpan.FromSeconds(2), Label());
            }

            var row = layout.RowCount;
            layout.Controls.Add(info, 0, row);
            layout.SetColumnSpan(info, 2);
            layout.Controls.Add(name, 0, row + 1);
            layout.Controls.Add(show, 1, row + 1);
            layout.RowCount = row + 2;
            _monitorRows.Add((id, state, name));
        }
        layout.ResumeLayout(true);
        UpdateReportedInputs();
    }

    private TabPage BuildInputsTab(AppSettings settings)
    {
        var page = new TabPage("Eingänge") { Padding = new Padding(12) };

        _inputGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Code", HeaderText = "Code (z. B. 0x11)", FillWeight = 35 });
        _inputGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Label", HeaderText = "Anzeigename", FillWeight = 65 });
        foreach (var (code, label) in settings.InputNames.OrderBy(kv => AppSettings.TryParseCode(kv.Key, out var c) ? c : int.MaxValue))
            _inputGrid.Rows.Add(code, label);

        // Dark mode: the default visual-style header ignores the color mode.
        _inputGrid.EnableHeadersVisualStyles = false;
        _inputGrid.BackgroundColor = SystemColors.Window;
        _inputGrid.GridColor = SystemColors.ControlDark;
        _inputGrid.ColumnHeadersDefaultCellStyle.BackColor = SystemColors.Control;
        _inputGrid.ColumnHeadersDefaultCellStyle.ForeColor = SystemColors.ControlText;
        _inputGrid.ColumnHeadersDefaultCellStyle.SelectionBackColor = SystemColors.Control;
        _inputGrid.ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.Single;

        _reportedInputs.Dock = DockStyle.Top;
        UpdateReportedInputs();

        page.Controls.Add(_inputGrid);
        page.Controls.Add(_reportedInputs);
        return page;
    }

    private readonly Label _reportedInputs = Hint("");

    private void UpdateReportedInputs()
    {
        var reported = _manager.Snapshot.SelectMany(m => m.Inputs).Select(i => i.Code).Distinct().Order().ToList();
        _reportedInputs.Text = "Namen der Eingangs-Codes (DDC/CI, VCP 0x60). Unbekannte Codes erscheinen als „Input 0x..“." +
            (reported.Count > 0 ? $"\nVon deinen Monitoren gemeldet: {string.Join(", ", reported.Select(c => $"0x{c:X2}"))}" : "");
    }

    private TabPage BuildAppearanceTab(AppSettings settings)
    {
        var page = new TabPage("Darstellung") { Padding = new Padding(12) };
        var layout = Form2Columns();

        _frameColor = OverlayManager.TryParseColor(settings.FrameColor) ?? Color.DeepSkyBlue;
        UpdateColorButton();
        _colorButton.Click += (_, _) =>
        {
            using var dialog = new ColorDialog { Color = _frameColor, FullOpen = true };
            if (dialog.ShowDialog(this) == DialogResult.OK)
            {
                _frameColor = dialog.Color;
                UpdateColorButton();
            }
        };
        _thickness.Value = Math.Clamp(settings.FrameThickness, (int)_thickness.Minimum, (int)_thickness.Maximum);
        _step.Value = Math.Clamp(settings.DefaultStep, (int)_step.Minimum, (int)_step.Maximum);

        var preview = new Button { Text = "Vorschau", AutoSize = true };
        preview.Click += (_, _) =>
        {
            foreach (var monitor in _manager.Snapshot.Where(m => m.Available))
                _overlays.Show(monitor, _frameColor, TimeSpan.FromSeconds(2), thickness: (int)_thickness.Value);
        };

        AddRow(layout, "Rahmenfarbe", _colorButton);
        AddRow(layout, "Rahmenstärke (px)", _thickness);
        AddRow(layout, "", preview);
        AddRow(layout, "Schrittweite (%)", _step);
        AddHint(layout, "Schrittweite für das Mausrad im Tray-Fenster und für Befehle ohne eigene Schrittweite. " +
                        "Stream-Deck-Aktionen haben eigene Werte. Die Farbe kann pro Stream-Deck-Aktion überschrieben werden.");

        page.Controls.Add(layout);
        return page;
    }

    private TabPage BuildConnectionTab(AppSettings settings)
    {
        var page = new TabPage("Verbindung") { Padding = new Padding(12) };
        var layout = Form2Columns();

        _port.Value = Math.Clamp(settings.Port, (int)_port.Minimum, (int)_port.Maximum);
        _port.ValueChanged += (_, _) => UpdateConnectionLabels();
        _token.Text = settings.Token ?? "";
        _token.TextChanged += (_, _) => UpdateConnectionLabels();

        var generate = new Button { Text = "Erzeugen", AutoSize = true };
        generate.Click += (_, _) => _token.Text = Convert.ToBase64String(RandomNumberGenerator.GetBytes(18))
            .Replace('+', '-').Replace('/', '_');
        var clear = new Button { Text = "Entfernen", AutoSize = true };
        clear.Click += (_, _) => _token.Text = "";
        var tokenRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
        tokenRow.Controls.AddRange([_token, generate, clear]);

        var copy = new Button { Text = "Kopieren", AutoSize = true };
        copy.Click += (_, _) => Clipboard.SetText(_url.Text);
        var urlRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
        _url.Margin = new Padding(3, 8, 3, 0);
        urlRow.Controls.AddRange([_url, copy]);

        AddRow(layout, "Port", _port);
        AddRow(layout, "Token", tokenRow);
        AddRow(layout, "Adresse", urlRow);
        AddRow(layout, "Clients", _clients);
        AddHint(layout, "Der WebSocket-Server ist nur auf diesem PC erreichbar (127.0.0.1). " +
                        "Port und Token müssen im Stream Deck Plugin gleich eingetragen sein: " +
                        "Aktion auswählen → „Verbindung zur App“. Verbundene Clients werden bei einer Änderung getrennt " +
                        "und verbinden sich automatisch neu.");

        page.Controls.Add(layout);
        return page;
    }

    private TabPage BuildGeneralTab(AppSettings settings)
    {
        var page = new TabPage("Allgemein") { Padding = new Padding(12) };
        var layout = Form2Columns();

        _autostart.Checked = Autostart.IsEnabled;
        _poll.Value = Math.Clamp(settings.PollIntervalSeconds, (int)_poll.Minimum, (int)_poll.Maximum);

        var folder = new Button { Text = "Einstellungsordner öffnen", AutoSize = true };
        folder.Click += (_, _) => OpenPath(AppSettings.Directory);
        var log = new Button { Text = "Log öffnen", AutoSize = true };
        log.Click += (_, _) => OpenPath(Path.Combine(AppSettings.Directory, "log.txt"));
        var files = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
        files.Controls.AddRange([folder, log]);

        AddRow(layout, "", _autostart);
        AddRow(layout, "Werte neu lesen (s)", _poll);
        AddHint(layout, "Liest Helligkeit und Eingang regelmäßig von den Monitoren, falls sie am Monitor selbst geändert wurden. 0 = aus.");
        AddRow(layout, "Dateien", files);
        AddHint(layout, $"Version {Application.ProductVersion.Split('+')[0]}");

        page.Controls.Add(layout);
        return page;
    }

    // ------------------------------------------------------------------ apply

    private async Task<bool> ApplyAsync()
    {
        var next = _store.Current.Clone();

        // Monitors
        foreach (var (id, _, name) in _monitorRows)
        {
            if (string.IsNullOrWhiteSpace(name.Text)) next.MonitorNames.Remove(id);
            else next.MonitorNames[id] = name.Text.Trim();
        }

        // Inputs
        var inputs = new Dictionary<string, string>();
        var seen = new HashSet<int>();
        foreach (DataGridViewRow row in _inputGrid.Rows)
        {
            if (row.IsNewRow) continue;
            var codeText = row.Cells[0].Value?.ToString()?.Trim() ?? "";
            var label = row.Cells[1].Value?.ToString()?.Trim() ?? "";
            if (codeText == "" && label == "") continue;
            if (!AppSettings.TryParseCode(codeText, out var code) || code is < 0 or > 255)
                return Fail(1, $"Ungültiger Eingangs-Code „{codeText}“. Erlaubt: 0x00–0xFF oder 0–255.");
            if (label == "")
                return Fail(1, $"Für Code 0x{code:X2} fehlt ein Name.");
            if (!seen.Add(code))
                return Fail(1, $"Code 0x{code:X2} ist doppelt eingetragen.");
            inputs[$"0x{code:X2}"] = label;
        }
        next.InputNames = inputs;

        // Appearance
        next.FrameColor = ColorTranslator.ToHtml(Color.FromArgb(_frameColor.R, _frameColor.G, _frameColor.B));
        next.FrameThickness = (int)_thickness.Value;
        next.DefaultStep = (int)_step.Value;

        // Connection
        next.Port = (int)_port.Value;
        next.Token = string.IsNullOrWhiteSpace(_token.Text) ? null : _token.Text.Trim();

        // General
        next.PollIntervalSeconds = (int)_poll.Value;

        UseWaitCursor = true;
        _ok.Enabled = _applyButton.Enabled = false;
        try
        {
            var error = await _apply(next);
            if (error != null) return Fail(3, error);

            if (_autostart.Checked != Autostart.IsEnabled) Autostart.Set(_autostart.Checked);
            UpdateConnectionLabels();
            return true;
        }
        finally
        {
            UseWaitCursor = false;
            _ok.Enabled = _applyButton.Enabled = true;
        }
    }

    private bool Fail(int tab, string message)
    {
        _tabs.SelectedIndex = tab;
        MessageBox.Show(this, message, "Einstellungen", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        return false;
    }

    // ------------------------------------------------------------------ helpers

    private void OnClientsChanged()
    {
        if (IsHandleCreated && !IsDisposed) BeginInvoke(UpdateConnectionLabels);
    }

    private void UpdateConnectionLabels()
    {
        var token = string.IsNullOrWhiteSpace(_token.Text) ? "" : $"?token={Uri.EscapeDataString(_token.Text.Trim())}";
        _url.Text = $"ws://127.0.0.1:{_port.Value}/{token}";
        var running = _server.ListeningPort is int p ? $"Server läuft auf Port {p}" : "Server läuft nicht";
        _clients.Text = $"{_server.ClientCount} verbunden · {running}";
    }

    private void UpdateColorButton()
    {
        _colorButton.BackColor = _frameColor;
        _colorButton.FlatAppearance.BorderColor = SystemColors.ControlDark;
        _colorButton.Text = ColorTranslator.ToHtml(Color.FromArgb(_frameColor.R, _frameColor.G, _frameColor.B));
        _colorButton.ForeColor = _frameColor.GetBrightness() > 0.6f ? Color.Black : Color.White;
    }

    private static TableLayoutPanel Form2Columns()
    {
        var layout = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2 };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        return layout;
    }

    private static void AddRow(TableLayoutPanel layout, string label, Control control)
    {
        var row = layout.RowCount++;
        layout.Controls.Add(new Label
        {
            Text = label,
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(3, 6, 12, 6),
        }, 0, row);
        control.Anchor = AnchorStyles.Left;
        layout.Controls.Add(control, 1, row);
    }

    private static void AddHint(TableLayoutPanel layout, string text)
    {
        var row = layout.RowCount++;
        var hint = Hint(text);
        layout.Controls.Add(hint, 1, row);
    }

    private static Label Hint(string text) => new()
    {
        Text = text,
        AutoSize = true,
        MaximumSize = new Size(520, 0),
        ForeColor = SystemColors.GrayText,
        Margin = new Padding(3, 2, 3, 10),
    };

    private static void OpenPath(string path)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.Error($"Could not open {path}", ex);
        }
    }
}
