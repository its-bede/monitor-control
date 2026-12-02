using System.Text.Json;
using System.Text.Json.Serialization;

namespace MonitorControl;

/// <summary>
/// User settings, stored as JSON in %APPDATA%\MonitorControl\settings.json.
/// The file is created with defaults on first start and can be edited by hand.
/// </summary>
public sealed class AppSettings
{
    /// <summary>TCP port of the WebSocket server (bound to 127.0.0.1 only).</summary>
    public int Port { get; set; } = 48620;

    /// <summary>Optional shared secret. If set, clients must connect with ?token=...</summary>
    public string? Token { get; set; }

    /// <summary>
    /// Browser origins allowed to connect. Clients without an Origin header
    /// (e.g. the Stream Deck plugin's Node.js backend) are always allowed.
    /// </summary>
    public List<string> AllowedOrigins { get; set; } = [];

    /// <summary>Display names per monitor id, e.g. { "GBT2751-UID184581": "Links" }.</summary>
    public Dictionary<string, string> MonitorNames { get; set; } = [];

    /// <summary>Labels for VCP 0x60 input codes (hex string key, e.g. "0x11").</summary>
    public Dictionary<string, string> InputNames { get; set; } = new()
    {
        ["0x0F"] = "DisplayPort",
        ["0x10"] = "DisplayPort 2 / USB-C",
        ["0x11"] = "HDMI 1",
        ["0x12"] = "HDMI 2",
    };

    /// <summary>Default color of the identify frame.</summary>
    public string FrameColor { get; set; } = "#00A0FF";

    /// <summary>Thickness of the identify frame in pixels.</summary>
    public int FrameThickness { get; set; } = 10;

    /// <summary>How often brightness/input are re-read from the monitors (seconds, 0 = never).</summary>
    public int PollIntervalSeconds { get; set; } = 30;

    /// <summary>Step used by the tray popup's mouse wheel and by "adjust" without a delta.</summary>
    public int DefaultStep { get; set; } = 5;

    [JsonIgnore]
    public static string Directory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MonitorControl");

    [JsonIgnore]
    public static string FilePath => Path.Combine(Directory, "settings.json");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), JsonOptions);
                if (settings != null) return settings;
            }
        }
        catch (Exception ex)
        {
            Log.Error("Could not read settings, using defaults", ex);
        }

        var defaults = new AppSettings();
        defaults.Save();
        return defaults;
    }

    public void Save()
    {
        try
        {
            System.IO.Directory.CreateDirectory(Directory);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, JsonOptions));
        }
        catch (Exception ex)
        {
            Log.Error("Could not save settings", ex);
        }
    }

    /// <summary>Deep copy (used by the settings window to edit without touching the live object).</summary>
    public AppSettings Clone() =>
        JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(this, JsonOptions), JsonOptions)!;

    public string InputLabel(int code)
    {
        foreach (var (key, label) in InputNames)
        {
            if (TryParseCode(key, out var parsed) && parsed == code) return label;
        }
        return $"Input 0x{code:X2}";
    }

    public static bool TryParseCode(string text, out int code)
    {
        text = text.Trim();
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return int.TryParse(text[2..], System.Globalization.NumberStyles.HexNumber, null, out code);
        return int.TryParse(text, out code);
    }
}
