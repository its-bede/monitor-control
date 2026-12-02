namespace MonitorControl;

/// <summary>
/// Holds the current settings. Settings objects are treated as immutable once published:
/// the settings window edits a clone and swaps it in via <see cref="Update"/>, so readers on
/// other threads never see a half-modified object.
/// </summary>
public sealed class SettingsStore(AppSettings initial)
{
    private AppSettings _current = initial;

    public AppSettings Current => Volatile.Read(ref _current);

    /// <summary>Raised after a new settings object was stored (old, new).</summary>
    public event Action<AppSettings, AppSettings>? Changed;

    public void Update(AppSettings next)
    {
        var old = Interlocked.Exchange(ref _current, next);
        next.Save();
        Log.Info("Settings updated");
        Changed?.Invoke(old, next);
    }
}
