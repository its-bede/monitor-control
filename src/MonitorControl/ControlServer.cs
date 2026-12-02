using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace MonitorControl;

/// <summary>
/// WebSocket server on 127.0.0.1 (see README.md for the protocol).
/// Every client gets the full monitor list on connect and whenever anything changes.
/// </summary>
public sealed class ControlServer
{
    private readonly SettingsStore _store;
    private AppSettings _settings => _store.Current;
    private readonly MonitorManager _manager;
    private readonly IOverlayController _overlays;
    private readonly ConcurrentDictionary<Guid, Client> _clients = new();
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private WebApplication? _app;

    /// <summary>Port the server is currently listening on (null = not running).</summary>
    public int? ListeningPort { get; private set; }

    public int ClientCount => _clients.Count;

    /// <summary>Raised when a client connects or disconnects.</summary>
    public event Action? ClientsChanged;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        // Keep umlauts/apostrophes readable; the payload is never embedded in HTML.
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public ControlServer(SettingsStore store, MonitorManager manager, IOverlayController overlays)
    {
        _store = store;
        _manager = manager;
        _overlays = overlays;
        _manager.Changed += snapshot => Broadcast(MonitorsMessage(snapshot));
    }

    public async Task StartAsync()
    {
        await _lifecycle.WaitAsync();
        try { await StartCoreAsync(_settings.Port); }
        finally { _lifecycle.Release(); }
    }

    public async Task StopAsync()
    {
        await _lifecycle.WaitAsync();
        try { await StopCoreAsync(); }
        finally { _lifecycle.Release(); }
    }

    /// <summary>Stop and start again on the currently configured port.</summary>
    public async Task RestartAsync()
    {
        await _lifecycle.WaitAsync();
        try
        {
            await StopCoreAsync();
            await StartCoreAsync(_settings.Port);
        }
        finally { _lifecycle.Release(); }
    }

    /// <summary>Drop all connected clients, e.g. after the token changed. They reconnect on their own.</summary>
    public void DisconnectAll()
    {
        foreach (var client in _clients.Values) client.Socket.Abort();
    }

    /// <summary>True if <paramref name="port"/> can be bound on 127.0.0.1 (or is already ours).</summary>
    public bool IsPortAvailable(int port)
    {
        if (port == ListeningPort) return true;
        try
        {
            var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, port);
            listener.Start();
            listener.Stop();
            return true;
        }
        catch (System.Net.Sockets.SocketException)
        {
            return false;
        }
    }

    private async Task StartCoreAsync(int port)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            ContentRootPath = AppContext.BaseDirectory,
        });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, port));

        var app = builder.Build();
        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(20) });
        app.Run(HandleRequestAsync);

        try
        {
            await app.StartAsync();
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }
        _app = app;
        ListeningPort = port;
        Log.Info($"WebSocket server listening on ws://127.0.0.1:{port}/");
    }

    private async Task StopCoreAsync()
    {
        var app = _app;
        if (app == null) return;
        _app = null;
        ListeningPort = null;

        // Open WebSockets would otherwise keep Kestrel's graceful shutdown waiting.
        DisconnectAll();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try { await app.StopAsync(timeout.Token); }
        catch (OperationCanceledException) { /* forced */ }
        await app.DisposeAsync();
        Log.Info("WebSocket server stopped");
    }

    // ------------------------------------------------------------------ connection handling

    private async Task HandleRequestAsync(HttpContext context)
    {
        if (!IsAuthorized(context, out var reason))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsync(reason);
            return;
        }

        if (!context.WebSockets.IsWebSocketRequest)
        {
            // Plain GET: handy for a quick check in the browser or with curl.
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(MonitorsMessage(_manager.Snapshot));
            return;
        }

        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        var client = new Client(socket);
        _clients[client.Id] = client;
        Log.Info($"Client {client.Id} connected ({context.Connection.RemoteIpAddress})");
        ClientsChanged?.Invoke();

        var sender = SendLoopAsync(client, context.RequestAborted);
        client.Send(MonitorsMessage(_manager.Snapshot));
        try
        {
            await ReceiveLoopAsync(client, context.RequestAborted);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException)
        {
            // client went away
        }
        finally
        {
            _clients.TryRemove(client.Id, out _);
            client.Outbox.Writer.TryComplete();
            await sender;
            Log.Info($"Client {client.Id} disconnected");
            ClientsChanged?.Invoke();
        }
    }

    private bool IsAuthorized(HttpContext context, out string reason)
    {
        reason = "";
        // Browsers always send an Origin header, so any website could otherwise talk to us.
        // Native clients (e.g. the Stream Deck plugin's Node.js process) don't send one.
        var origin = context.Request.Headers.Origin.ToString();
        if (!string.IsNullOrEmpty(origin) &&
            !_settings.AllowedOrigins.Any(o => o.Equals(origin, StringComparison.OrdinalIgnoreCase)))
        {
            reason = $"Origin '{origin}' is not allowed (add it to allowedOrigins in settings.json)";
            Log.Info($"Rejected connection: {reason}");
            return false;
        }

        if (!string.IsNullOrEmpty(_settings.Token) && context.Request.Query["token"] != _settings.Token)
        {
            reason = "Invalid or missing token";
            Log.Info("Rejected connection: invalid token");
            return false;
        }
        return true;
    }

    private static async Task SendLoopAsync(Client client, CancellationToken cancel)
    {
        try
        {
            await foreach (var message in client.Outbox.Reader.ReadAllAsync(cancel))
            {
                if (client.Socket.State != WebSocketState.Open) break;
                await client.Socket.SendAsync(Encoding.UTF8.GetBytes(message), WebSocketMessageType.Text, true, cancel);
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException)
        {
            // connection closed
        }
    }

    private async Task ReceiveLoopAsync(Client client, CancellationToken cancel)
    {
        var buffer = new byte[16 * 1024];
        using var message = new MemoryStream();
        while (client.Socket.State == WebSocketState.Open)
        {
            var result = await client.Socket.ReceiveAsync(buffer, cancel);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                await client.Socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
                return;
            }
            message.Write(buffer, 0, result.Count);
            if (message.Length > 64 * 1024)
            {
                await client.Socket.CloseOutputAsync(WebSocketCloseStatus.MessageTooBig, null, CancellationToken.None);
                return;
            }
            if (!result.EndOfMessage) continue;

            var text = Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
            message.SetLength(0);
            await HandleMessageAsync(client, text);
        }
    }

    // ------------------------------------------------------------------ commands

    private async Task HandleMessageAsync(Client client, string text)
    {
        JsonNode? requestId = null;
        try
        {
            var msg = JsonNode.Parse(text) as JsonObject ?? throw new ArgumentException("Message must be a JSON object");
            requestId = msg["requestId"]?.DeepClone();
            var type = msg["type"]?.GetValue<string>() ?? throw new ArgumentException("Missing 'type'");
            var target = msg["monitor"]?.ToString() ?? "all";

            switch (type)
            {
                case "getMonitors":
                    client.Send(MonitorsMessage(_manager.Snapshot, requestId));
                    return;

                case "refresh":
                    await _manager.RefreshAsync();
                    break;

                case "setBrightness":
                    _manager.SetBrightness(target, RequireInt(msg, "value"));
                    break;

                case "adjustBrightness":
                    _manager.AdjustBrightness(target, msg["delta"] is null ? _settings.DefaultStep : RequireInt(msg, "delta"));
                    break;

                case "setInput":
                    await _manager.SetInputAsync(target, ResolveInput(target, msg["input"]));
                    break;

                case "identify":
                {
                    var monitors = _manager.ResolveState(target);
                    var color = OverlayManager.TryParseColor(msg["color"]?.ToString());
                    var durationMs = msg["durationMs"] is null ? 1500 : RequireInt(msg, "durationMs");
                    _overlays.Show(monitors, color, TimeSpan.FromMilliseconds(Math.Max(0, durationMs)));
                    break;
                }

                case "hideIdentify":
                    _overlays.Hide(msg["monitor"]?.ToString() is { } id && !id.Equals("all", StringComparison.OrdinalIgnoreCase) ? id : null);
                    break;

                default:
                    throw new ArgumentException($"Unknown type '{type}'");
            }

            client.Send(Serialize(new JsonObject { ["type"] = "result", ["requestId"] = requestId, ["ok"] = true }));
        }
        catch (Exception ex) when (ex is ArgumentException or KeyNotFoundException or InvalidOperationException
                                       or JsonException or FormatException)
        {
            client.Send(Serialize(new JsonObject
            {
                ["type"] = "error",
                ["requestId"] = requestId?.DeepClone(),
                ["message"] = ex.Message,
            }));
        }
    }

    private static int RequireInt(JsonObject msg, string name)
    {
        var node = msg[name] ?? throw new ArgumentException($"Missing '{name}'");
        return node.GetValueKind() switch
        {
            JsonValueKind.Number => (int)Math.Round(node.GetValue<double>()),
            JsonValueKind.String when int.TryParse(node.GetValue<string>(), out var v) => v,
            _ => throw new ArgumentException($"'{name}' must be a number"),
        };
    }

    /// <summary>Accepts 17, "17", "0x11" or an input name like "HDMI 1".</summary>
    private int ResolveInput(string target, JsonNode? node)
    {
        if (node is null) throw new ArgumentException("Missing 'input'");
        if (node.GetValueKind() == JsonValueKind.Number) return node.GetValue<int>();

        var text = node.ToString().Trim();
        if (AppSettings.TryParseCode(text, out var code)) return code;

        static string Normalize(string s) => new(s.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
        var wanted = Normalize(text);
        foreach (var monitor in _manager.ResolveState(target))
        {
            var match = monitor.Inputs.FirstOrDefault(i => Normalize(i.Name) == wanted);
            if (match != null) return match.Code;
        }
        throw new ArgumentException($"Unknown input '{text}'");
    }

    // ------------------------------------------------------------------ serialization

    private static string MonitorsMessage(IReadOnlyList<MonitorState> snapshot, JsonNode? requestId = null)
    {
        var list = new JsonArray();
        foreach (var m in snapshot)
        {
            var current = m.Input is int code ? m.Inputs.FirstOrDefault(i => i.Code == code) : null;
            list.Add(new JsonObject
            {
                ["id"] = m.Id,
                ["name"] = m.Name,
                ["model"] = m.Model,
                ["index"] = m.Index,
                ["available"] = m.Available,
                ["ddcSupported"] = m.DdcSupported,
                ["brightness"] = m.Brightness,
                ["maxBrightness"] = m.MaxBrightness,
                ["input"] = m.Input is int c
                    ? new JsonObject { ["code"] = c, ["name"] = current?.Name ?? $"Input 0x{c:X2}" }
                    : null,
                ["inputs"] = new JsonArray(m.Inputs.Select(i => (JsonNode)new JsonObject { ["code"] = i.Code, ["name"] = i.Name }).ToArray()),
                ["bounds"] = new JsonObject
                {
                    ["x"] = m.Bounds.X, ["y"] = m.Bounds.Y, ["width"] = m.Bounds.Width, ["height"] = m.Bounds.Height,
                },
            });
        }
        var obj = new JsonObject { ["type"] = "monitors", ["monitors"] = list };
        if (requestId != null) obj["requestId"] = requestId.DeepClone();
        return Serialize(obj);
    }

    private static string Serialize(JsonObject obj) => obj.ToJsonString(JsonOptions);

    private void Broadcast(string message)
    {
        foreach (var client in _clients.Values) client.Send(message);
    }

    private sealed class Client(WebSocket socket)
    {
        public Guid Id { get; } = Guid.NewGuid();
        public WebSocket Socket { get; } = socket;

        // Bounded so a stuck client can't grow memory; old state updates are worthless anyway.
        public Channel<string> Outbox { get; } = Channel.CreateBounded<string>(
            new BoundedChannelOptions(64) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });

        public void Send(string message) => Outbox.Writer.TryWrite(message);
    }
}
