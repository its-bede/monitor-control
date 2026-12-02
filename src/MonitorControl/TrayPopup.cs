namespace MonitorControl;

/// <summary>Small flyout opened by left-clicking the tray icon: one row per monitor.</summary>
internal sealed class TrayPopup : Form
{
    private readonly MonitorManager _manager;
    private readonly OverlayManager _overlays;
    private readonly SettingsStore _store;
    private AppSettings _settings => _store.Current;
    private readonly TableLayoutPanel _layout;
    private readonly Dictionary<string, MonitorRow> _rows = [];
    private string _layoutKey = "";

    public TrayPopup(MonitorManager manager, OverlayManager overlays, SettingsStore store)
    {
        _manager = manager;
        _overlays = overlays;
        _store = store;

        Text = "Monitor Control";
        FormBorderStyle = FormBorderStyle.FixedToolWindow;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(12);
        KeyPreview = true;

        _layout = new TableLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            Dock = DockStyle.Fill,
        };
        Controls.Add(_layout);

        Deactivate += (_, _) => Hide();
        // The close button must only hide the flyout; disposing it breaks the next tray click.
        FormClosing += (_, e) =>
        {
            if (e.CloseReason != CloseReason.UserClosing) return;
            e.Cancel = true;
            Hide();
        };
        KeyDown += (_, e) => { if (e.KeyCode == Keys.Escape) Hide(); };
    }

    public void ShowNearTray()
    {
        Update(_manager.Snapshot);
        var screen = Screen.FromPoint(Cursor.Position).WorkingArea;
        Show();
        PerformLayout();
        Location = new Point(screen.Right - Width - 12, screen.Bottom - Height - 12);
        Activate();
    }

    public void Update(IReadOnlyList<MonitorState> monitors)
    {
        var available = monitors.Where(m => m.Available).ToList();
        var key = string.Join("|", available.Select(m => $"{m.Id}:{m.Name}:{m.Inputs.Count}"));
        if (key != _layoutKey)
        {
            _layoutKey = key;
            Rebuild(available);
        }
        foreach (var monitor in available)
        {
            if (_rows.TryGetValue(monitor.Id, out var row)) row.Update(monitor);
        }
    }

    private void Rebuild(List<MonitorState> monitors)
    {
        _layout.SuspendLayout();
        foreach (Control c in _layout.Controls) c.Dispose();
        _layout.Controls.Clear();
        _layout.RowStyles.Clear();
        _rows.Clear();

        if (monitors.Count == 0)
        {
            _layout.Controls.Add(new Label { Text = "Keine Monitore gefunden.", AutoSize = true });
        }

        foreach (var monitor in monitors)
        {
            var row = new MonitorRow(monitor, _manager, _overlays, _store);
            _rows[monitor.Id] = row;
            _layout.Controls.Add(row);
        }
        _layout.ResumeLayout(true);
    }

    private sealed class MonitorRow : TableLayoutPanel
    {
        private readonly MonitorManager _manager;
        private readonly OverlayManager _overlays;
        private readonly SettingsStore _store;
        private AppSettings _settings => _store.Current;
        private readonly Label _title = new() { AutoSize = true, Font = new Font(SystemFonts.MessageBoxFont!, FontStyle.Bold) };
        private readonly TrackBar _slider = new() { Minimum = 0, Maximum = 100, TickStyle = TickStyle.None, Width = 240, SmallChange = 1 };
        private readonly Label _value = new() { AutoSize = false, Width = 44, TextAlign = ContentAlignment.MiddleRight };
        private readonly ComboBox _input = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 180 };
        private readonly Button _identify = new() { Text = "Anzeigen", AutoSize = true };
        private MonitorState _state;
        private bool _updating;

        public MonitorRow(MonitorState state, MonitorManager manager, OverlayManager overlays, SettingsStore store)
        {
            _state = state;
            _manager = manager;
            _overlays = overlays;
            _store = store;

            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            ColumnCount = 3;
            Margin = new Padding(0, 0, 0, 12);

            Controls.Add(_title, 0, 0);
            SetColumnSpan(_title, 2);
            Controls.Add(_identify, 2, 0);
            Controls.Add(_slider, 0, 1);
            SetColumnSpan(_slider, 2);
            Controls.Add(_value, 2, 1);
            Controls.Add(new Label { Text = "Eingang:", AutoSize = true, Anchor = AnchorStyles.Left }, 0, 2);
            Controls.Add(_input, 1, 2);

            _slider.Scroll += (_, _) =>
            {
                if (_updating) return;
                _value.Text = $"{_slider.Value} %";
                Try(() => _manager.SetBrightness(_state.Id, _slider.Value));
            };
            _slider.MouseWheel += (_, e) =>
            {
                ((HandledMouseEventArgs)e).Handled = true;
                var delta = Math.Sign(e.Delta) * _settings.DefaultStep;
                _slider.Value = Math.Clamp(_slider.Value + delta, _slider.Minimum, _slider.Maximum);
                _value.Text = $"{_slider.Value} %";
                Try(() => _manager.SetBrightness(_state.Id, _slider.Value));
            };

            foreach (var input in state.Inputs) _input.Items.Add(input);
            _input.DisplayMember = nameof(InputSource.Name);
            _input.SelectionChangeCommitted += async (_, _) =>
            {
                if (_input.SelectedItem is not InputSource source) return;
                var answer = MessageBox.Show(
                    $"{_state.Name} auf \"{source.Name}\" umschalten?\n\nOhne Signal an diesem Eingang ist der Monitor danach für diesen PC evtl. nicht mehr erreichbar.",
                    "Eingang wechseln", MessageBoxButtons.OKCancel, MessageBoxIcon.Question);
                if (answer != DialogResult.OK) { Update(_state); return; }
                try { await _manager.SetInputAsync(_state.Id, source.Code); }
                catch (Exception ex) { MessageBox.Show(ex.Message, "Fehler", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
            };

            _identify.Click += (_, _) => _overlays.Show(_state, null, TimeSpan.FromSeconds(2));

            Update(state);
        }

        public void Update(MonitorState state)
        {
            _state = state;
            _updating = true;
            try
            {
                _title.Text = state.Name;
                _slider.Enabled = state.DdcSupported;
                _slider.Maximum = Math.Max(1, state.MaxBrightness);
                if (!_slider.Capture && state.Brightness is int b)
                {
                    _slider.Value = Math.Clamp(b, _slider.Minimum, _slider.Maximum);
                    _value.Text = $"{b} %";
                }
                if (!state.DdcSupported) _value.Text = "n/a";

                _input.Enabled = state.DdcSupported && state.Inputs.Count > 0;
                if (!_input.DroppedDown)
                    _input.SelectedItem = _input.Items.Cast<InputSource>().FirstOrDefault(i => i.Code == state.Input);
            }
            finally
            {
                _updating = false;
            }
        }

        private static void Try(Action action)
        {
            try { action(); }
            catch (Exception ex) { Log.Error("UI action failed", ex); }
        }
    }
}
