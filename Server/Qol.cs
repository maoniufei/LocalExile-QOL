using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using GameServer.Modding;

/// <summary>One of the QOL mods: a card on the menu, a switch and its own page.</summary>
public interface IQolFeature : IDisposable
{
    /// <summary>Its name in the page's address: its requests are /(Id)/...</summary>
    string Id { get; }
    string Name { get; }
    string Description { get; }
    bool Enabled { get; }
    /// <summary>One sentence for the login message and the menu, or "".</summary>
    string Hint { get; }
    void Load(IModContext mod);
    void Enable(bool on);
    (int Status, JsonNode Json) Route(string method, string target, string body);
}

/// <summary>
/// QOL: one mod, one web page for every quality of life feature. This file holds what they share: the page
/// (http://127.0.0.1:6136/), the /qolmod command that opens it and the login message. The page opens on a menu with one card
/// per feature, each with its own switch.
///
/// To add a feature: a class that implements <see cref="IQolFeature"/> in its own file, one line in Load's list, and a
/// section in qol.html. A new feature is off until the player turns it on.
/// </summary>
public sealed class QolMod : IMod, IDisposable
{
    public sealed record Settings(bool Greeting = true, int Port = 6136, string FilterFolder = "", bool ShowHudButton = true);

    readonly CancellationTokenSource _stop = new();
    readonly ConcurrentDictionary<string, bool> _greeted = new(StringComparer.Ordinal);
    Settings _settings = new();
    Action<string> _log = _ => { };
    TcpListener? _listener;
    IQolFeature[] _features = [];
    string _page = "";

    string Url => $"http://127.0.0.1:{_settings.Port}/";

    public void Load(IModContext mod)
    {
        string id = mod.Manifest.Id;
        _log = mod.Log;
        _settings = mod.Settings<Settings>();
        string page = Path.Combine(mod.Folder, "qol.html");
        _page = File.Exists(page) ? File.ReadAllText(page) : "<p>qol.html is missing</p>";

        _features = [new QolFilter(Path.Combine("data", "mods", id), _settings.FilterFolder, mod.Log, () => _settings.ShowHudButton),
            new AutoFlask(Path.Combine("data", "mods", id), mod.Log),
            new QolCampaign(Path.Combine("data", "mods", id), mod.Log)];
        foreach (var feature in _features) feature.Load(mod);

        GameEvents.PlayerEntered.Add(id, async player =>
        {
            var p = Program.PlayerOf(player);
            if (_settings.Greeting && _greeted.TryAdd(p.Character, true))
                await p.Tell(string.Join(" ", _features.Select(f => f.Hint).Where(h => h.Length > 0).Prepend("QOL Mods: type /qolmod to set them up.")));
        });
        // Changing area is "left the area"; anything else ends the session, so the next login greets again.
        GameEvents.PlayerLeaving.Add(id, (player, why) =>
        {
            if (why != "left the area") _greeted.TryRemove(Program.PlayerOf(player).Character, out _);
            return Task.CompletedTask;
        });
        GameEvents.Command(id, "qolmod", "/qolmod (opens the QOL page in your browser)", (player, _) => Open(player));
        // /qol belongs to other mods; one of them may open this page too.
        AppDomain.CurrentDomain.SetData("qol.open", (Func<Player, Task>)Open);

        try
        {
            var listener = new TcpListener(IPAddress.Loopback, _settings.Port);
            listener.Start();
            _listener = listener;
            _ = Task.Run(() => Serve(listener));
            mod.Log($"the page is on {Url}");
        }
        catch (SocketException e) { mod.Log($"port {_settings.Port} is not available: {e.Message}"); }
    }

    Task Open(Player player)
    {
        bool opened = _listener is not null && SameMachine(player.Connection.Remote) && OpenBrowser(Url);
        return Program.PlayerOf(player).Tell(_listener is null ? $"QOL: the page could not start on port {_settings.Port}; change the port in the mod's settings."
            : opened ? $"QOL: the page is open in your browser ({Url})."
            : $"QOL: open {Url} on the computer that runs the server.");
    }

    public void Dispose()
    {
        if (AppDomain.CurrentDomain.GetData("qol.open") is Delegate d && d.Target == this) AppDomain.CurrentDomain.SetData("qol.open", null);
        _stop.Cancel();
        _listener?.Stop();
        foreach (var feature in _features) feature.Dispose();
    }

    /// <summary>The browser opens on the server's computer, so only for a player who plays on it.</summary>
    static bool SameMachine(string remote)
    {
        if (!IPEndPoint.TryParse(remote, out var end)) return false;
        var address = end.Address.IsIPv4MappedToIPv6 ? end.Address.MapToIPv4() : end.Address;
        if (IPAddress.IsLoopback(address)) return true;
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .SelectMany(n => n.GetIPProperties().UnicastAddresses).Any(a => a.Address.Equals(address));
        }
        catch (NetworkInformationException) { return false; }
    }

    bool OpenBrowser(string url)
    {
        try
        {
            using var _ = Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            return true;
        }
        catch (Exception e) { _log($"browser not opened: {e.Message}"); return false; }
    }

    // ------------------------------------------------------------------ page

    async Task Serve(TcpListener listener)
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(_stop.Token); }
            catch (Exception) { return; }
            _ = Task.Run(() => Handle(client));
        }
    }

    async Task Handle(TcpClient client)
    {
        using var _ = client;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            limit.CancelAfter(TimeSpan.FromSeconds(10));
            var stream = client.GetStream();
            var buffer = new MemoryStream();
            var chunk = new byte[8192];
            int headerEnd = -1;
            while (headerEnd < 0 && buffer.Length < 64 * 1024)
            {
                int n = await stream.ReadAsync(chunk, limit.Token);
                if (n <= 0) return;
                buffer.Write(chunk, 0, n);
                headerEnd = Encoding.ASCII.GetString(buffer.GetBuffer(), 0, (int)buffer.Length).IndexOf("\r\n\r\n", StringComparison.Ordinal);
            }
            if (headerEnd < 0) return;
            var lines = Encoding.ASCII.GetString(buffer.GetBuffer(), 0, headerEnd).Split("\r\n");
            var request = lines[0].Split(' ');
            if (request.Length < 2) return;
            string Header(string name) => lines.Skip(1).Select(l => l.Split(':', 2))
                .FirstOrDefault(h => h.Length == 2 && h[0].Trim().Equals(name, StringComparison.OrdinalIgnoreCase))?[1].Trim() ?? "";

            // Only the page itself may talk to the mod: another site open in the same browser is refused.
            string host = Header("Host"), origin = Header("Origin");
            if (host != $"127.0.0.1:{_settings.Port}" && host != $"localhost:{_settings.Port}" || origin.Length > 0 && origin != "http://" + host)
            {
                await Respond(stream, 403, "application/json", "{\"error\":\"forbidden\"}");
                return;
            }

            int length = int.TryParse(Header("Content-Length"), out int v) ? Math.Clamp(v, 0, 1 << 20) : 0;
            int bodyStart = headerEnd + 4;
            while (buffer.Length - bodyStart < length)
            {
                int n = await stream.ReadAsync(chunk, limit.Token);
                if (n <= 0) break;
                buffer.Write(chunk, 0, n);
            }
            string body = Encoding.UTF8.GetString(buffer.GetBuffer(), bodyStart, (int)Math.Max(0, Math.Min(length, buffer.Length - bodyStart)));
            if (request[0] == "GET" && request[1].Split('?')[0] == "/")
            {
                await Respond(stream, 200, "text/html; charset=utf-8", _page);
                return;
            }
            int status;
            JsonNode json;
            try { (status, json) = Route(request[0], request[1], body); }
            catch (Exception e) { _log($"page: {request[0]} {request[1]}: {e.Message}"); (status, json) = (400, new JsonObject { ["error"] = e.Message }); }
            await Respond(stream, status, "application/json; charset=utf-8", json.ToJsonString());
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException) { }
    }

    /// <summary>/mods is the menu (GET: the features, POST: turns one on or off); /(feature)/... goes to that feature.</summary>
    (int, JsonNode) Route(string method, string target, string body)
    {
        if (target == "/mods")
        {
            if (method == "POST")
            {
                var json = JsonNode.Parse(body) as JsonObject;
                if (_features.FirstOrDefault(f => f.Id == json?["id"]?.GetValue<string>()) is not { } changed || json?["on"] is not JsonValue on || !on.TryGetValue(out bool enable))
                    return (400, new JsonObject { ["error"] = "unknown mod" });
                changed.Enable(enable);
            }
            return (200, new JsonArray([.. _features.Select(f => (JsonNode)new JsonObject
            {
                ["id"] = f.Id, ["name"] = f.Name, ["description"] = f.Description, ["enabled"] = f.Enabled, ["hint"] = f.Hint,
            })]));
        }
        var feature = _features.FirstOrDefault(f => target.StartsWith($"/{f.Id}/", StringComparison.Ordinal));
        return feature is null ? (404, new JsonObject { ["error"] = "not found" }) : feature.Route(method, target[(feature.Id.Length + 1)..], body);
    }

    static async Task Respond(NetworkStream stream, int status, string type, string text)
    {
        byte[] payload = Encoding.UTF8.GetBytes(text);
        string head = $"HTTP/1.1 {status} {(status == 200 ? "OK" : "Error")}\r\nContent-Type: {type}\r\nContent-Length: {payload.Length}\r\n" +
            "Cache-Control: no-store\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head));
        await stream.WriteAsync(payload);
    }
}
