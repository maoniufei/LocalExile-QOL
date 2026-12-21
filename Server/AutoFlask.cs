using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using GameServer.Modding;

/// <summary>
/// QOL Flask: drinks the flasks for the player, the same way a flask key does (Game.UseFlask / Game.UseUtilityFlask), so
/// the charges, the effects and the display are the game's.
/// - Life and mana: when they fall under the chosen percentage. One flask at a time for each: never while another one still
///   heals, even one drunk by hand.
/// - Utility flasks: when their effect is over (and the effect of every identical flask), when they have enough charges and an
///   enemy is close enough.
/// - Quicksilver: while the character moves, enemies or not.
/// 0 on a percentage or on the distance means never.
/// </summary>
public sealed class AutoFlask(string dataFolder, Action<string> log) : IQolFeature
{
    public sealed record Choices(bool Enabled = false, int LifePercent = 50, int ManaPercent = 10, int EnemyRadius = 60,
        bool Quicksilver = true, bool Utility = true, bool InTown = false);

    const double CheckSeconds = 0.2;
    static readonly uint[] Slots = [0, 1, 2, 3, 4];

    sealed class Watch { public double Since; public bool Busy; public double LifeUntil, ManaUntil, LifeRecovering; }

    public string Id => "autoflask";
    public string Name => "QOL Flask";
    public string Description => "Drinks your flasks for you: life and mana when they get low, the others in combat or on the move.";
    public bool Enabled => settings.Enabled;
    public string Hint => "";

    readonly ConditionalWeakTable<Player, Watch> watches = new();
    readonly object _gate = new();
    volatile Choices settings = new();

    string File_ => Path.Combine(dataFolder, "autoflask.json");

    public void Load(IModContext mod)
    {
        try { if (File.Exists(File_)) settings = Limited(JsonSerializer.Deserialize<Choices>(File.ReadAllText(File_)) ?? new()); }
        catch (Exception e) { log($"autoflask.json not read ({e.Message}): the defaults are used"); }
        GameEvents.AreaTick.Add(mod.Manifest.Id, GameEvents.Always(Tick));
    }

    public void Dispose() { }

    public void Enable(bool on) { lock (_gate) Save(settings with { Enabled = on }); }

    void Save(Choices next)
    {
        Directory.CreateDirectory(dataFolder);
        File.WriteAllText(File_ + ".tmp", JsonSerializer.Serialize(next, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(File_ + ".tmp", File_, overwrite: true);
        settings = next;
    }

    static Choices Limited(Choices c) => c with
    {
        LifePercent = Math.Clamp(c.LifePercent, 0, 100), ManaPercent = Math.Clamp(c.ManaPercent, 0, 100), EnemyRadius = Math.Clamp(c.EnemyRadius, 0, 200),
    };

    public (int Status, JsonNode Json) Route(string method, string target, string body)
    {
        if (target != "/options") return (404, new JsonObject { ["error"] = "not found" });
        if (method == "POST")
        {
            if (JsonNode.Parse(body) is not JsonObject o) return (400, new JsonObject { ["error"] = "not understood" });
            int Number(string name, int now) => o[name] is JsonValue v && v.TryGetValue(out int i) ? i : now;
            bool Flag(string name, bool now) => o[name] is JsonValue v && v.TryGetValue(out bool b) ? b : now;
            lock (_gate)
            {
                var c = settings;
                Save(Limited(new(c.Enabled, Number("lifePercent", c.LifePercent), Number("manaPercent", c.ManaPercent), Number("enemyRadius", c.EnemyRadius),
                    Flag("quicksilver", c.Quicksilver), Flag("utility", c.Utility), Flag("inTown", c.InTown))));
            }
        }
        var s = settings;
        return (200, new JsonObject
        {
            ["lifePercent"] = s.LifePercent, ["manaPercent"] = s.ManaPercent, ["enemyRadius"] = s.EnemyRadius,
            ["quicksilver"] = s.Quicksilver, ["utility"] = s.Utility, ["inTown"] = s.InTown,
        });
    }

    async Task Tick(Player player, double seconds)
    {
        var settings = this.settings;
        if (!settings.Enabled || string.IsNullOrEmpty(player.Character.Name)) return;
        var watch = watches.GetOrCreateValue(player);
        watch.Since += seconds;
        if (watch.Busy || watch.Since < CheckSeconds) return;
        watch.Since = 0;
        if (player.PlayerLife == 0 || player.Paused || player.LeavingArea || player.Closed) return;
        // Hideouts (and the other league hubs) are not towns in the world-area table, and are safe areas too.
        if (!settings.InTown && Game.IsNonCombatHub(player)) return;
        watch.Busy = true;
        try { await UseFlasks(player, watch, settings); }
        finally { watch.Busy = false; }
    }

    async Task UseFlasks(Player player, Watch watch, Choices settings)
    {
        var items = Game.ItemsFor(player);
        double now = Game.AreaTime(player);
        var at = player.Walk.Position(now);
        bool moving = player.Walk.ArrivesAt > now && player.Walk.Destination != at;
        bool? enemies = null;
        bool EnemiesNear() => enemies ??= player.Area.MonstersNear(at, settings.EnemyRadius).Any(e =>
            e.Value.Hostile && !e.Value.Dead && e.Value.Life > 0 && e.Value.OwnerId is null
            && Dist(e.Value.Walk.Position(now), at) <= settings.EnemyRadius);

        uint maxLife = player.PlayerMaxLife, maxMana = player.Pools.Mana;
        bool lowLife = settings.LifePercent > 0 && maxLife > 0 && player.PlayerLife * 100L < maxLife * (long)settings.LifePercent;
        bool lowMana = settings.ManaPercent > 0 && maxMana > 0 && player.PlayerMana * 100L < maxMana * (long)settings.ManaPercent;
        IReadOnlyDictionary<uint, int>? character = null;
        // A flask that already heals (drunk by the mod or by hand): no second one on top.
        var running = player.FlaskEffects;
        // With a mana flask running, the game does not say whether a life flask runs too: the last one the mod drank tells.
        bool manaRunning = running.AnyMana, lifeRunning = running.Any && (!manaRunning || now < watch.LifeRecovering);
        if (lifeRunning || now < watch.LifeUntil) lowLife = false;
        if (manaRunning || now < watch.ManaUntil) lowMana = false;

        var bar = Game.ItemsOf(player).Items(PlayerInventories.Flask).ToList();
        var usedThisTick = new List<uint>();
        foreach (uint slot in Slots)
        {
            var flask = bar.FirstOrDefault(i => i.X == slot);
            if (flask is null || items.ByHash(flask.Item.TypeHash) is not { } type) continue;
            character ??= Game.CharacterPlayerStats(player);
            var stats = character;
            var local = ItemModStats.Local(flask.Item, items.Mods);

            if (items.FlaskOf(type) is { } recovery)
            {
                bool forLife = lowLife && recovery.LifePerUse > 0;
                bool forMana = lowMana && recovery.ManaPerUse > 0;
                if (!forLife && !forMana) continue;
                var charges = FlaskCharges.Of(recovery, local, key => stats.GetValueOrDefault(key));
                if (Flasks.Spend(flask.Item, charges) is null) continue;
                await Game.UseFlask(player, slot);
                // Until its effect shows: no second flask right behind.
                double until = now + 1;
                if (recovery.LifePerUse > 0) { watch.LifeUntil = until; watch.LifeRecovering = now + charges.Seconds; lowLife = false; }
                if (recovery.ManaPerUse > 0) { watch.ManaUntil = until; lowMana = false; }
                continue;
            }

            if (items.UtilityFlaskOf(type) is not { } utility) continue;
            // Identical flasks: one at a time. While the effect of one runs (or one was just drunk), no other; the first on the
            // bar with enough charges goes first, then the next.
            bool Same(uint other) => bar.FirstOrDefault(i => i.X == other) is { } o && o.Item.TypeHash == flask.Item.TypeHash;
            if (bar.Any(o => o.Item.TypeHash == flask.Item.TypeHash && player.UtilityFlaskEffects.Of(o.Id) is not null)) continue;
            if (usedThisTick.Any(Same)) continue;
            bool quicksilver = type.Name.Contains("Quicksilver", StringComparison.OrdinalIgnoreCase);
            if (quicksilver ? !settings.Quicksilver || !moving : !settings.Utility || settings.EnemyRadius == 0 || !EnemiesNear()) continue;
            var utilityCharges = FlaskCharges.Of(utility.Charges, local, key => stats.GetValueOrDefault(key));
            if (Flasks.Spend(flask.Item, utilityCharges) is null) continue;
            await Game.UseUtilityFlask(player, slot, flask, type, utility);
            usedThisTick.Add(slot);
        }
    }

    static double Dist((int X, int Y) a, (int X, int Y) b) => Math.Sqrt(Math.Pow(a.X - b.X, 2) + Math.Pow(a.Y - b.Y, 2));
}
