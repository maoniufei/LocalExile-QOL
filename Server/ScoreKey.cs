using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using GameServer.Modding;
using LocalExile.Client.ServerBridge.Lite;

/// <summary>The shortcut that shows an item's score: one key or mouse button, alone or with Ctrl, Shift or Alt.
/// Key is a Windows virtual-key code (0 for a mouse button), Mouse is 1 left, 2 right, 3 middle, 4 and 5 the side buttons
/// (0 for a key), Name is how the key is written on the player's keyboard.</summary>
public sealed record ScoreKey(bool Ctrl = false, bool Shift = false, bool Alt = false, int Key = 0, int Mouse = 0, string Name = "")
{
    public static readonly ScoreKey Default = new(Ctrl: true, Mouse: 1);
    static readonly string[] Buttons = ["", "left click", "right click", "middle click", "mouse button 4", "mouse button 5"];

    /// <summary>For example "Ctrl + left click" or "Alt + G".</summary>
    public string Label() => (Ctrl ? "Ctrl + " : "") + (Shift ? "Shift + " : "") + (Alt ? "Alt + " : "") + (Mouse > 0 ? Buttons[Mouse] : Name);

    /// <summary>The shortcut in a sentence, for the chat and the page.</summary>
    public string Help() => Mouse > 0 ? $"{Label()} an item to see its score." : $"Point at an item and press {Label()} to see its score.";

    /// <summary>What is wrong with it, or null. A bare left or right click is how the game is played, and Ctrl, Shift and Alt
    /// only count together with another key.</summary>
    public string? Error() =>
        Mouse is < 0 or > 5 || Key is < 0 or > 254 || (Mouse > 0) == (Key > 0) || Key is 16 or 17 or 18 or (>= 160 and <= 165) ? "Add a key or a mouse button."
        : Mouse is 1 or 2 && !(Ctrl || Shift || Alt) ? "A left or right click needs Ctrl, Shift or Alt with it."
        : Key is 13 or 27 or 91 or 92 ? "This key is already taken by the game or Windows."
        : Key > 0 && (Name.Length is 0 or > 20 || Name.Any(char.IsControl)) ? "Unknown key." : null;

    public static ScoreKey? Parse(JsonNode? node)
    {
        if (node is not JsonObject o) return null;
        bool Flag(string n) => o[n] is JsonValue v && v.TryGetValue(out bool b) && b;
        int Number(string n) => o[n] is JsonValue v && v.TryGetValue(out int i) ? i : 0;
        return new(Flag("ctrl"), Flag("shift"), Flag("alt"), Number("key"), Number("mouse"),
            o["name"] is JsonValue t && t.TryGetValue(out string? name) ? name.Trim() : "");
    }
}

/// <summary>What the client half receives (same record in Client/QolClientMod.cs).</summary>
public sealed record QolScoreKey(bool On, bool Ctrl, bool Shift, bool Alt, int Key, int Mouse, bool ShowHudButton = true);

/// <summary>Sends the shortcut to the client half of every player who has it: when they connect, at each area and after a
/// change on the page.</summary>
public sealed class ScoreKeyLink(Func<QolScoreKey> current, Action<string> log) : IDisposable
{
    readonly ConcurrentDictionary<string, Player> _players = new(StringComparer.Ordinal);
    ServerBridgeLite<Player>? _bridge;
    IDisposable? _ruleset;

    public void Load(string id)
    {
        var bridge = _bridge = ServerBridgeLite.CreateForRulesetBody<Player>(
            new LiteBridgeOptions { Channel = id, ClientModId = id },
            (p, opcode, body) => global::Client.For(p).SendPacket(opcode, body, null),
            isClientClosed: p => p.Closed,
            getConnectionKey: p => global::Client.For(p).ConnectionId,
            onError: (what, e) => log($"client link: {what}: {e.Message}"));
        bridge.OnPluginReady((p, handshake) => { _ = Send(p); });
        _ruleset = global::Client.OnRuleset(id, global::Client.DefaultRulesetId, (channel, payload) =>
            bridge.TryHandleRulesetActionAsync(channel.Player, LiteWireCodec.EncodeRulesetBody(global::Client.DefaultRulesetId, payload.Span)));
        GameEvents.PlayerEntered.Add(id, player => Send(player));
        GameEvents.PlayerLeaving.Add(id, (player, why) =>
        {
            if (why != "left the area") _players.TryRemove(Program.PlayerOf(player).Character, out _);
            return Task.CompletedTask;
        });
        // A settings-file change reloads qolhub while the player is already in game: push the new choice now.
        foreach (var player in Program.InGame.Keys) _ = Send(player);
    }

    public void SendAll() { foreach (var player in _players.Values) _ = Send(player); }

    async Task Send(Player player)
    {
        try
        {
            _players[Program.PlayerOf(player).Character] = player;
            if (_bridge is { } bridge && bridge.IsPluginReady(player)) await bridge.TrySendAsync(player, current());
        }
        catch (Exception e) { log($"shortcut not sent: {e.Message}"); }
    }

    public void Dispose()
    {
        _ruleset?.Dispose();
        _bridge?.Dispose();
    }
}
