using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace MonitorControl;

/// <summary>
/// Owns all DDC/CI communication. Every DDC call runs on one dedicated worker thread,
/// because DDC is slow (~40-50 ms per command) and concurrent access corrupts transfers.
/// Brightness writes are coalesced: while a write is in flight, newer requests only
/// update the desired value, so fast dial rotation never builds up a backlog.
/// </summary>
public sealed partial class MonitorManager : IDisposable
{
    private const byte VcpBrightness = 0x10;
    private const byte VcpInputSource = 0x60;

    private readonly SettingsStore _store;
    private AppSettings _settings => _store.Current;
    private readonly BlockingCollection<Action> _queue = new();
    private readonly Thread _worker;
    private readonly System.Threading.Timer _pollTimer;
    private readonly System.Threading.Timer _reenumerateTimer;

    // Worker-thread-only state
    private readonly List<PhysicalMonitor> _monitors = [];
    private readonly Dictionary<string, List<int>> _inputCapsCache = [];

    // Shared state (guarded by _gate)
    private readonly object _gate = new();
    private readonly Dictionary<string, int> _desiredBrightness = [];
    private readonly HashSet<string> _flushScheduled = [];
    private readonly Dictionary<string, MonitorState> _known = []; // includes monitors that disappeared
    private IReadOnlyList<MonitorState> _snapshot = [];

    /// <summary>Raised (on the worker thread) whenever the list or a value changed.</summary>
    public event Action<IReadOnlyList<MonitorState>>? Changed;

    public MonitorManager(SettingsStore store)
    {
        _store = store;
        _worker = new Thread(WorkerLoop) { IsBackground = true, Name = "DDC worker" };
        _worker.Start();

        _reenumerateTimer = new System.Threading.Timer(_ => Enqueue(Enumerate));
        _pollTimer = new System.Threading.Timer(_ => { if (_queue.Count == 0) Enqueue(ReadAllValues); });
        ApplyPollInterval();

        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        _store.Changed += OnSettingsChanged;

        Enqueue(Enumerate);
    }

    private void ApplyPollInterval()
    {
        var seconds = _settings.PollIntervalSeconds;
        var poll = seconds > 0 ? TimeSpan.FromSeconds(seconds) : Timeout.InfiniteTimeSpan;
        _pollTimer.Change(poll, poll);
    }

    private void OnSettingsChanged(AppSettings old, AppSettings next)
    {
        if (old.PollIntervalSeconds != next.PollIntervalSeconds) ApplyPollInterval();
        Enqueue(Publish); // names / input labels may have changed
    }

    public IReadOnlyList<MonitorState> Snapshot
    {
        get { lock (_gate) return _snapshot; }
    }

    // ------------------------------------------------------------------ public API

    /// <summary>Re-enumerate monitors (after hot-plug etc.).</summary>
    public Task RefreshAsync() => Run(Enumerate);

    /// <summary>Set brightness (0..100) for a monitor id or "all".</summary>
    public void SetBrightness(string target, int value) =>
        UpdateBrightness(target, _ => value);

    /// <summary>Change brightness relative to the latest requested value.</summary>
    public void AdjustBrightness(string target, int delta) =>
        UpdateBrightness(target, current => current + delta);

    /// <summary>Switch the input source (VCP 0x60 code) of a monitor id or "all".</summary>
    public Task SetInputAsync(string target, int code) => Run(() =>
    {
        foreach (var monitor in Resolve(target))
        {
            if (!SetVcp(monitor, VcpInputSource, (uint)code))
                throw new InvalidOperationException($"Monitor {monitor.Id} rejected input 0x{code:X2}");
            monitor.Input = code;
            Log.Info($"{monitor.Id}: input -> 0x{code:X2}");
        }
        Publish();
    });

    public MonitorState? Find(string id)
    {
        lock (_gate) return _snapshot.FirstOrDefault(m => m.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Resolve "all" or an id against the current snapshot (available monitors only).</summary>
    public IReadOnlyList<MonitorState> ResolveState(string target)
    {
        var snapshot = Snapshot;
        var result = IsAll(target)
            ? snapshot.Where(m => m.Available).ToList()
            : snapshot.Where(m => m.Available && m.Id.Equals(target, StringComparison.OrdinalIgnoreCase)).ToList();
        if (result.Count == 0) throw new KeyNotFoundException($"Unknown or unavailable monitor '{target}'");
        return result;
    }

    // ------------------------------------------------------------------ brightness coalescing

    private void UpdateBrightness(string target, Func<int, int> compute)
    {
        var targets = ResolveState(target);
        foreach (var state in targets)
        {
            if (!state.DdcSupported) continue;
            bool schedule;
            lock (_gate)
            {
                var basis = _desiredBrightness.TryGetValue(state.Id, out var desired) ? desired : state.Brightness ?? 50;
                _desiredBrightness[state.Id] = Math.Clamp(compute(basis), 0, state.MaxBrightness);
                schedule = _flushScheduled.Add(state.Id);
            }
            if (schedule)
            {
                var id = state.Id;
                Enqueue(() => FlushBrightness(id));
            }
        }
    }

    private void FlushBrightness(string id)
    {
        int value;
        lock (_gate)
        {
            _flushScheduled.Remove(id);
            if (!_desiredBrightness.TryGetValue(id, out value)) return;
        }

        var monitor = _monitors.FirstOrDefault(m => m.Id == id);
        if (monitor == null) return;
        if (monitor.Brightness == value) return;

        if (SetVcp(monitor, VcpBrightness, (uint)value))
        {
            monitor.Brightness = value;
        }
        else
        {
            Log.Error($"{id}: setting brightness to {value} failed");
            lock (_gate) _desiredBrightness.Remove(id); // fall back to the real value
        }
        Publish();
    }

    // ------------------------------------------------------------------ worker

    private void Enqueue(Action action)
    {
        if (!_queue.IsAddingCompleted) _queue.Add(action);
    }

    private Task Run(Action action)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Enqueue(() =>
        {
            try { action(); tcs.SetResult(); }
            catch (Exception ex) { tcs.SetException(ex); }
        });
        return tcs.Task;
    }

    private void WorkerLoop()
    {
        foreach (var action in _queue.GetConsumingEnumerable())
        {
            try { action(); }
            catch (Exception ex) { Log.Error("DDC worker action failed", ex); }
        }
    }

    private IEnumerable<PhysicalMonitor> Resolve(string target)
    {
        var result = IsAll(target)
            ? _monitors.Where(m => m.DdcSupported).ToList()
            : _monitors.Where(m => m.Id.Equals(target, StringComparison.OrdinalIgnoreCase)).ToList();
        if (result.Count == 0) throw new KeyNotFoundException($"Unknown or unavailable monitor '{target}'");
        return result;
    }

    private static bool IsAll(string target) =>
        string.IsNullOrEmpty(target) || target.Equals("all", StringComparison.OrdinalIgnoreCase);

    // ------------------------------------------------------------------ enumeration

    private void Enumerate()
    {
        foreach (var m in _monitors) Native.DestroyPhysicalMonitor(m.Handle);
        _monitors.Clear();

        var hMonitors = new List<IntPtr>();
        Native.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr h, IntPtr _, ref Native.RECT _, IntPtr _) =>
        {
            hMonitors.Add(h);
            return true;
        }, IntPtr.Zero);

        foreach (var hMonitor in hMonitors)
        {
            var info = new Native.MONITORINFOEX { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<Native.MONITORINFOEX>() };
            if (!Native.GetMonitorInfo(hMonitor, ref info)) continue;

            var devicePaths = GetActiveDevicePaths(info.szDevice);
            if (!Native.GetNumberOfPhysicalMonitorsFromHMONITOR(hMonitor, out var count) || count == 0) continue;
            var physical = new Native.PHYSICAL_MONITOR[count];
            if (!Native.GetPhysicalMonitorsFromHMONITOR(hMonitor, count, physical)) continue;

            for (var i = 0; i < physical.Length; i++)
            {
                var path = i < devicePaths.Count ? devicePaths[i] : null;
                var (id, hardwareId, instance) = ParseDevicePath(path, info.szDevice, i);
                var monitor = new PhysicalMonitor
                {
                    Handle = physical[i].hPhysicalMonitor,
                    Id = id,
                    Model = (hardwareId != null && instance != null ? ReadEdidModelName(hardwareId, instance) : null)
                            ?? hardwareId ?? physical[i].szPhysicalMonitorDescription,
                    Bounds = info.rcMonitor.ToRectangle(),
                };
                ReadValues(monitor);
                if (monitor.DdcSupported) monitor.Inputs = GetInputCapabilities(monitor);
                _monitors.Add(monitor);
                Log.Info($"Found {monitor.Id} ({monitor.Model}) at {monitor.Bounds}, ddc={monitor.DdcSupported}, " +
                         $"brightness={monitor.Brightness}, input=0x{monitor.Input:X2}, inputs=[{string.Join(",", monitor.Inputs.Select(c => $"0x{c:X2}"))}]");
            }
        }

        // Left-to-right order gives stable, human friendly indices.
        _monitors.Sort((a, b) => a.Bounds.X != b.Bounds.X ? a.Bounds.X.CompareTo(b.Bounds.X) : a.Bounds.Y.CompareTo(b.Bounds.Y));

        lock (_gate)
        {
            foreach (var m in _monitors) _desiredBrightness.Remove(m.Id);
        }
        Publish();
    }

    private static List<string> GetActiveDevicePaths(string adapterDevice)
    {
        var result = new List<string>();
        for (uint i = 0; ; i++)
        {
            var dd = new Native.DISPLAY_DEVICE { cb = System.Runtime.InteropServices.Marshal.SizeOf<Native.DISPLAY_DEVICE>() };
            if (!Native.EnumDisplayDevices(adapterDevice, i, ref dd, Native.EDD_GET_DEVICE_INTERFACE_NAME)) break;
            if ((dd.StateFlags & Native.DISPLAY_DEVICE_ACTIVE) != 0) result.Add(dd.DeviceID);
        }
        return result;
    }

    /// <summary>
    /// "\\?\DISPLAY#GBT2751#5&amp;379068d9&amp;0&amp;UID184581#{guid}" → ("GBT2751-UID184581", "GBT2751", "5&amp;...&amp;UID184581").
    /// The UID is tied to the physical connector, so the id is stable as long as the cable stays put.
    /// </summary>
    private static (string Id, string? HardwareId, string? Instance) ParseDevicePath(string? path, string gdiDevice, int index)
    {
        if (path != null)
        {
            var parts = path.Split('#');
            if (parts.Length >= 3)
            {
                var hardwareId = parts[1];
                var instance = parts[2];
                var uid = instance.Split('&').Last();
                return ($"{hardwareId}-{uid}", hardwareId, instance);
            }
        }
        var fallback = gdiDevice.TrimStart('\\', '.') + (index > 0 ? $"-{index}" : "");
        return (fallback, null, null);
    }

    private static string? ReadEdidModelName(string hardwareId, string instance)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Enum\DISPLAY\{hardwareId}\{instance}\Device Parameters");
            if (key?.GetValue("EDID") is not byte[] edid || edid.Length < 128) return null;
            // Four 18-byte descriptors start at offset 54; tag 0xFC = monitor name.
            for (var offset = 54; offset <= 108; offset += 18)
            {
                if (edid[offset] == 0 && edid[offset + 1] == 0 && edid[offset + 3] == 0xFC)
                {
                    var name = Encoding.ASCII.GetString(edid, offset + 5, 13);
                    var end = name.IndexOf('\n');
                    return (end >= 0 ? name[..end] : name).Trim();
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error($"Reading EDID for {hardwareId} failed", ex);
        }
        return null;
    }

    private List<int> GetInputCapabilities(PhysicalMonitor monitor)
    {
        if (_inputCapsCache.TryGetValue(monitor.Id, out var cached)) return cached;

        var inputs = new List<int>();
        try
        {
            if (Native.GetCapabilitiesStringLength(monitor.Handle, out var length) && length > 0)
            {
                var buffer = new byte[length];
                if (Native.CapabilitiesRequestAndCapabilitiesReply(monitor.Handle, buffer, length))
                {
                    var caps = Encoding.ASCII.GetString(buffer).TrimEnd('\0');
                    var match = InputCapsRegex().Match(caps);
                    if (match.Success)
                    {
                        foreach (var token in match.Groups[1].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                            inputs.Add(Convert.ToInt32(token, 16));
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error($"{monitor.Id}: reading capabilities failed", ex);
        }

        if (inputs.Count == 0 && monitor.Input is int current) inputs.Add(current);
        _inputCapsCache[monitor.Id] = inputs;
        return inputs;
    }

    [GeneratedRegex(@"\b60\(([0-9A-Fa-f ]+)\)")]
    private static partial Regex InputCapsRegex();

    // ------------------------------------------------------------------ DDC values

    private void ReadAllValues()
    {
        foreach (var monitor in _monitors)
        {
            lock (_gate)
            {
                if (_flushScheduled.Contains(monitor.Id)) continue; // a write is pending, don't fight it
            }
            ReadValues(monitor);
            lock (_gate) _desiredBrightness.Remove(monitor.Id);
        }
        Publish();
    }

    private static void ReadValues(PhysicalMonitor monitor)
    {
        if (TryGetVcp(monitor.Handle, VcpBrightness, out var brightness, out var max))
        {
            monitor.DdcSupported = true;
            monitor.Brightness = (int)brightness;
            monitor.MaxBrightness = max > 0 ? (int)max : 100;
        }
        if (TryGetVcp(monitor.Handle, VcpInputSource, out var input, out _))
        {
            monitor.Input = (int)(input & 0xFF);
        }
    }

    private static bool TryGetVcp(IntPtr handle, byte code, out uint value, out uint max)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (Native.GetVCPFeatureAndVCPFeatureReply(handle, code, IntPtr.Zero, out value, out max)) return true;
            Thread.Sleep(50);
        }
        value = max = 0;
        return false;
    }

    private static bool SetVcp(PhysicalMonitor monitor, byte code, uint value)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (Native.SetVCPFeature(monitor.Handle, code, value)) return true;
            Thread.Sleep(50);
        }
        return false;
    }

    // ------------------------------------------------------------------ snapshot

    private void Publish()
    {
        IReadOnlyList<MonitorState> snapshot;
        lock (_gate)
        {
            foreach (var key in _known.Keys.ToList())
                _known[key] = _known[key] with { Available = false };

            for (var i = 0; i < _monitors.Count; i++)
            {
                var m = _monitors[i];
                var name = _settings.MonitorNames.TryGetValue(m.Id, out var custom) && !string.IsNullOrWhiteSpace(custom)
                    ? custom
                    : $"{m.Model} ({i + 1})";
                _known[m.Id] = new MonitorState(
                    m.Id, name, m.Model, i, m.Bounds, true, m.DdcSupported,
                    m.Brightness, m.MaxBrightness, m.Input,
                    m.Inputs.Select(c => new InputSource(c, _settings.InputLabel(c))).ToList());
            }

            snapshot = _known.Values
                .OrderBy(s => s.Available ? 0 : 1)
                .ThenBy(s => s.Index)
                .ToList();
            if (snapshot.SequenceEqual(_snapshot, MonitorStateComparer.Instance)) return;
            _snapshot = snapshot;
        }
        Changed?.Invoke(snapshot);
    }

    // ------------------------------------------------------------------ system events

    private void OnDisplaySettingsChanged(object? sender, EventArgs e) =>
        _reenumerateTimer.Change(TimeSpan.FromSeconds(1.5), Timeout.InfiniteTimeSpan);

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume)
            _reenumerateTimer.Change(TimeSpan.FromSeconds(4), Timeout.InfiniteTimeSpan);
    }

    public void Dispose()
    {
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _store.Changed -= OnSettingsChanged;
        _pollTimer.Dispose();
        _reenumerateTimer.Dispose();
        Enqueue(() =>
        {
            foreach (var m in _monitors) Native.DestroyPhysicalMonitor(m.Handle);
            _monitors.Clear();
        });
        _queue.CompleteAdding();
        _worker.Join(TimeSpan.FromSeconds(2));
    }

    private sealed class PhysicalMonitor
    {
        public required IntPtr Handle { get; init; }
        public required string Id { get; init; }
        public required string Model { get; init; }
        public required Rectangle Bounds { get; init; }
        public bool DdcSupported { get; set; }
        public int? Brightness { get; set; }
        public int MaxBrightness { get; set; } = 100;
        public int? Input { get; set; }
        public List<int> Inputs { get; set; } = [];
    }

    private sealed class MonitorStateComparer : IEqualityComparer<MonitorState>
    {
        public static readonly MonitorStateComparer Instance = new();

        public bool Equals(MonitorState? a, MonitorState? b) =>
            a is not null && b is not null &&
            a with { Inputs = [] } == b with { Inputs = [] } &&
            a.Inputs.SequenceEqual(b.Inputs);

        public int GetHashCode(MonitorState s) => s.Id.GetHashCode();
    }
}
