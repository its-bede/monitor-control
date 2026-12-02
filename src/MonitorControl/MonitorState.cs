namespace MonitorControl;

/// <summary>One selectable input source of a monitor (VCP 0x60 value).</summary>
public sealed record InputSource(int Code, string Name);

/// <summary>Immutable snapshot of a monitor, shared with the UI and WebSocket clients.</summary>
public sealed record MonitorState(
    string Id,
    string Name,
    string Model,
    int Index,
    Rectangle Bounds,
    bool Available,
    bool DdcSupported,
    int? Brightness,
    int MaxBrightness,
    int? Input,
    IReadOnlyList<InputSource> Inputs);
