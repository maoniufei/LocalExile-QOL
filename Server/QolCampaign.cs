using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using GameServer.Core.Protocol.Instance;
using GameServer.Core.World;
using GameServer.Modding;

/// <summary>
/// QOL Campaign: a faster, more rewarding campaign.
/// - Always, while it is on: the ways a quest keeps closed are open. The bosses are still there to fight.
/// - Quest points (option): killing an act's last boss gives the passive points of that act's quests the character has not
///   done, through the quests' own reward flags.
/// - Bonus points (option): killing an act's last boss gives extra passive points.
/// - Experience (option): a monster above the character's level gives a bonus instead of the game's penalty.
/// What a character already received is in its own save (ModuleData), so nothing is ever given twice.
/// </summary>
public sealed class QolCampaign(string dataFolder, Action<string> log) : IQolFeature
{
    public sealed record Choices(bool Enabled = false, bool ActPoints = true, bool BonusPoints = false, int BonusPerAct = 1,
        bool XpBonus = true, int XpPerLevel = 5, int XpMax = 100, bool Announce = true);

    const string ActsKey = "qolcampaign.acts", BonusKey = "qolcampaign.bonus";
    const double RecheckSeconds = 5;
    static readonly string[] None = [];

    public string Id => "campaign";
    public string Name => "QOL Campaign";
    public string Description => "A faster, more rewarding campaign: quest paths already open, passive points for killing act bosses, and more experience from stronger monsters.";
    public bool Enabled => settings.Enabled;
    public string Hint => "";

    readonly object _gate = new(), _points = new();
    volatile Choices settings = new();

    string File_ => Path.Combine(dataFolder, "campaign.json");

    public void Load(IModContext mod)
    {
        try { if (File.Exists(File_)) settings = Limited(JsonSerializer.Deserialize<Choices>(File.ReadAllText(File_)) ?? new()); }
        catch (Exception e) { log($"campaign.json not read ({e.Message}): the defaults are used"); }
        string id = mod.Manifest.Id;
        GameEvents.AreaTick.Add(id, GameEvents.Always(Tick));
        GameEvents.AreaQuestFlags.Add(id, SkipFlags);
        GameEvents.Experience.Add(id, HigherMonsterExperience);
    }

    public void Dispose() { foreach (var (player, _) in lentTrials.ToArray()) ReturnTrials(player); }

    // ------------------------------------------------------------------ options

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
        BonusPerAct = Math.Clamp(c.BonusPerAct, 0, 5),
        XpPerLevel = Math.Clamp(c.XpPerLevel, 0, 50), XpMax = Math.Clamp(c.XpMax, 0, 500),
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
                Save(Limited(c with
                {
                    ActPoints = Flag("actPoints", c.ActPoints),
                    BonusPoints = Flag("bonusPoints", c.BonusPoints), BonusPerAct = Number("bonusPerAct", c.BonusPerAct),
                    XpBonus = Flag("xpBonus", c.XpBonus), XpPerLevel = Number("xpPerLevel", c.XpPerLevel), XpMax = Number("xpMax", c.XpMax),
                    Announce = Flag("announce", c.Announce),
                }));
            }
        }
        var s = settings;
        return (200, new JsonObject
        {
            ["actPoints"] = s.ActPoints, ["bonusPoints"] = s.BonusPoints, ["bonusPerAct"] = s.BonusPerAct,
            ["xpBonus"] = s.XpBonus, ["xpPerLevel"] = s.XpPerLevel, ["xpMax"] = s.XpMax, ["announce"] = s.Announce,
        });
    }

    async Task Tick(Player player, double seconds)
    {
        var s = settings;
        if (!s.Enabled || player.Layout.Id != LabyrinthDay.Plaza) ReturnTrials(player);
        if (!s.Enabled || string.IsNullOrEmpty(player.Character.Name) || player.Closed || player.LeavingArea) return;
        switch (player.Layout.Id)
        {
            case PyramidArea: await Apex(player); break;
            case OriathSquareArea: await RooftopPortal(player); break;
            case RooftopArea: await SignOfPurity(player); break;
            case SarnAct3 or SarnAct8: await LabyrinthWay(player); break;
            case LabyrinthDay.Plaza: LendTrials(player); break;
            case RottingCoreArea: await RottingCore(player); break;
        }
        if (!s.ActPoints && !s.BonusPoints) return;
        var watch = watches.GetOrCreateValue(player);
        int count = player.Character.QuestFlags.Count;
        watch.Since += seconds;
        if (count == watch.FlagCount && watch.Since < RecheckSeconds) return;
        watch.FlagCount = count;
        watch.Since = 0;
        await Credit(player, s);
    }

    // ------------------------------------------------------------------ act points

    /// <summary>Per act: its last boss's flag, and the flags of the quest rewards worth 1 point each. Act 10's two points of
    /// "An End to Hunger" come from Kitava himself, so they are not counted here.</summary>
    static readonly (int Act, string Boss, string BossName, string[] Rewards)[] Acts =
    [
        (1, "a1q3-KilledSeaWitch", "Merveil", ["a1q6-UsedRewardBook", "a1q7-UsedRewardBook", "a1q9-UsedRewardBook"]),
        (2, "a2q8-KilledShadowMonster", "the Vaal Oversoul", ["a2q5-UsedRewardBook", "a2q7-QuestRewardTaken"]),
        (3, "a3q10-KilledDominus", "Dominus", ["a3q11-UsedRewardBook", "a3q9-UsedRewardBook"]),
        (4, "a4q1-QuestComplete", "Malachai", ["a4q6-UsedRewardBook"]),
        (5, "a5q6-CompletedBoss", "Kitava", ["a5q3-UsedRewardBook", "a5q7-UsedRewardBook"]),
        (6, "a6q1-KilledBoss", "the Brine King", ["a6q3-UsedRewardBook", "a6q6-UsedRewardBook", "a6q7-UsedRewardBook"]),
        (7, "a7q4-KilledBoss", "Arakaali", ["a7q1-UsedRewardBook", "a7q6-UsedRewardBook", "a7q9-UsedRewardBook"]),
        (8, "a8q23-KilledBosses", "Solaris and Lunaris", ["a8q4-UsedRewardBook", "a8q6-UsedRewardBook", "a8q7-UsedRewardBook"]),
        (9, "a9q1-KilledBoss", "the Depraved Trinity", ["a9q2-UsedRewardBook", "a9q5-UsedRewardBook"]),
        (10, "EndGameAvailable", "Kitava", ["a10q6-UsedRewardBook"]),
    ];

    sealed class Watch { public int FlagCount = -1; public double Since; }
    readonly ConditionalWeakTable<Player, Watch> watches = new();

    /// <summary>The acts already paid to the character, or null when nothing was ever written.</summary>
    static List<int>? Paid(string character, string key)
    {
        string? json = CharacterSaves.ModuleData(character, key);
        if (string.IsNullOrEmpty(json)) return null;
        try { return JsonSerializer.Deserialize<List<int>>(json); }
        catch (JsonException) { return null; }
    }

    async Task Credit(Player player, Choices s)
    {
        var character = player.Character;
        string name = Program.CharacterName(player);
        var gains = new List<(int Act, string Boss, int Points)>();
        var books = new List<string>();
        lock (_points)
        {
            // A character with points from the older questpoints mod is left alone: no points twice.
            if (!string.IsNullOrEmpty(CharacterSaves.ModuleData(name, "questpoints.credited"))) return;
            var quests = Paid(name, ActsKey) ?? [];
            // The quest points and the bonus are paid apart: either option can be turned on later. Before they were split, an act
            // was paid with its bonus, so without a list of its own the bonus counts as paid for the same acts.
            var bonuses = Paid(name, BonusKey) ?? [.. quests];
            int bonus = s.BonusPoints ? s.BonusPerAct : 0, extra = 0;
            foreach (var (act, boss, bossName, rewards) in Acts)
            {
                if (!character.EarnedQuestFlag(boss)) continue;
                int points = 0;
                if (s.ActPoints && !quests.Contains(act))
                {
                    // As if the quests' books had been used: the game counts their points itself, and a book handed in later
                    // gives nothing more.
                    var missing = rewards.Where(f => !character.EarnedQuestFlag(f)).ToList();
                    books.AddRange(missing);
                    points += missing.Count;
                    quests.Add(act);
                }
                else if (bonus == 0 || bonuses.Contains(act)) continue;
                if (bonus > 0 && !bonuses.Contains(act)) { points += bonus; extra += bonus; bonuses.Add(act); }
                gains.Add((act, bossName, points));
            }
            if (gains.Count == 0) return;
            // The acts first: if writing the points failed, they would be lost rather than given twice. Both lists, always.
            CharacterSaves.ChangeModuleData(name, BonusKey, _ => JsonSerializer.Serialize(bonuses.Order()));
            CharacterSaves.ChangeModuleData(name, ActsKey, _ => JsonSerializer.Serialize(quests.Order()));
            if (extra > 0)
            {
                character.ExtraPassivePoints = (ushort)Math.Min(ushort.MaxValue, character.ExtraPassivePoints + extra);
                CharacterSaves.SetExtraPassivePoints(name, character.ExtraPassivePoints);
            }
        }
        if (books.Count > 0) await Game.SetQuestFlags(player, books);
        await Game.SendPassives(player);
        foreach (var (act, boss, points) in gains)
            if (s.Announce && points > 0)
                await Program.PlayerOf(player).Tell($"Act {act} done ({boss}): +{points} passive point{(points == 1 ? "" : "s")}.");
    }

    // ------------------------------------------------------------------ experience

    // The game asks twice per kill: the character's experience (after its level penalty), then the gems' (before it). Only the
    // first one changes.
    [ThreadStatic] static (Player Player, MonsterInfo Monster)? characterDone;

    void HigherMonsterExperience(ExperienceGain gain)
    {
        var s = settings;
        if (!s.Enabled || !s.XpBonus) return;
        if (characterDone is { } done && ReferenceEquals(done.Player, gain.Player) && ReferenceEquals(done.Monster, gain.Monster))
        {
            characterDone = null;
            return;
        }
        characterDone = (gain.Player, gain.Monster);
        int level = gain.ModPlayer.Level, above = gain.Monster.Level - level;
        if (above <= 0 || gain.Experience == 0) return;
        // From level 95 the penalty also holds the high levels' own one, which stays.
        double penalty = level < 95 ? Progression.LevelPenalty(level, gain.Monster.Level) : 1;
        double bonus = 1 + Math.Min(above * s.XpPerLevel, s.XpMax) / 100.0;
        gain.Experience = (uint)Math.Clamp(Math.Round(gain.Experience / penalty * bonus), 0, uint.MaxValue);
    }

    // ------------------------------------------------------------------ open paths

    const string PyramidArea = "1_2_14_3", OriathSquareArea = "1_5_3", RooftopArea = "1_5_8", HighgateArea = "1_4_town",
        SarnAct3 = "1_3_town", SarnAct8 = "2_8_town", RottingCoreArea = "2_9_10_2";

    // Not ways: the end of the campaign (Kitava, the resistance penalty) and what follows Malachai's death.
    static readonly HashSet<string> NeverSkipped = new(StringComparer.Ordinal) { "EndGameAvailable", "DiallaOnMalachaiDead" };
    sealed record SkipTable(IReadOnlyList<Quests.Quest> Source, Dictionary<string, string[]> ByArea, string[] HighgateAfterMalachai);
    volatile SkipTable? skipTable;

    /// <summary>The flags that open the quest ways of the player's area (exits, gates, walls, blockers), granted for the area
    /// only: neither saved nor counted as a quest done. What a boss guards stays closed until it dies. It is asked very
    /// often, so every answer is an array that is kept.</summary>
    IReadOnlyList<string> SkipFlags(Player player)
    {
        var s = settings;
        if (!s.Enabled) return None;
        var all = Quests.All;
        if (skipTable is not { } table || !ReferenceEquals(table.Source, all))
        {
            var byArea = BuildSkipTable(all);
            void Also(string area, IEnumerable<string> flags) => byArea[area] = [.. byArea.GetValueOrDefault(area, None).Union(flags)];
            // The way to the Labyrinth can only be clicked with this flag, normally given by the plaza's waypoint.
            Also(SarnAct3, [LabyrinthTrials.LabyrinthAccess]);
            Also(SarnAct8, [LabyrinthTrials.LabyrinthAccess]);
            Also(LabyrinthDay.Plaza, SkippedTrials.Select(t => t.Flag));
            // Highgate's way to The Ascent needs a talk with Dialla that an open path can make impossible: open once Malachai is dead.
            skipTable = table = new(all, byArea, [.. byArea.GetValueOrDefault(HighgateArea, None), "DiallaOnMalachaiDead"]);
        }
        return player.Layout.Id == HighgateArea && player.Character.EarnedQuestFlag("a4q1-QuestComplete")
            ? table.HighgateAfterMalachai : table.ByArea.GetValueOrDefault(player.Layout.Id, None);
    }

    static Dictionary<string, string[]> BuildSkipTable(IReadOnlyList<Quests.Quest> quests)
    {
        var rules = quests.SelectMany(q => q).ToList();
        // What a monster's death or sight gives is never granted: the boss must still be fought.
        var killFlags = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rule in rules)
            foreach (string flag in rule switch
            {
                Quests.KillRule k => k.Flags,
                Quests.KilledAllRule k => k.Flags,
                Quests.ThresholdRule t => t.Flags,
                Quests.SeenRule s => s.Flags,
                _ => None,
            })
                killFlags.Add(flag);
        var byArea = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        void Add(string area, string? flag)
        {
            if (string.IsNullOrEmpty(flag) || Quests.IsInstanceFlag(flag) || killFlags.Contains(flag)
                || NeverSkipped.Contains(flag) || flag.StartsWith("AudioEvent", StringComparison.Ordinal)) return;
            if (!byArea.TryGetValue(area, out var set)) byArea[area] = set = new(StringComparer.Ordinal);
            set.Add(flag);
        }
        foreach (var rule in rules)
            switch (rule)
            {
                case Quests.ExitRule e: Add(e.From, e.Flag); break;
                case Quests.DisabledTeleportRule d: Add(d.Area, d.Flag); break;
                case Quests.WallRule w: Add(w.Area, w.RemovedBy); break;
                case Quests.BlockerRule b: Add(b.Area, b.UnblockedBy); break;
                case Quests.ObjectRule o: Add(o.Area, o.TransitionedBy); break;
            }
        return byArea.ToDictionary(p => p.Key, p => p.Value.Order().ToArray(), StringComparer.Ordinal);
    }

    readonly ConditionalWeakTable<Player, StrongBox<double>> dropTried = new();
    readonly ConcurrentDictionary<string, string> questItems = new(StringComparer.Ordinal);

    /// <summary>Drops a quest item at the player's feet, at most every 5 seconds; the game refuses a second one by itself.</summary>
    async Task DropQuestItem(Player player, string itemName)
    {
        var last = dropTried.GetOrCreateValue(player);
        double now = Game.AreaTime(player);
        if (last.Value > 0 && now >= last.Value && now - last.Value < 5) return;
        last.Value = now;
        string item = questItems.GetOrAdd(itemName, name =>
            Program.Items.All.FirstOrDefault(t => t.Name == name && t.Id.Contains("QuestItems", StringComparison.Ordinal))?.Id ?? "");
        if (item.Length > 0) await Game.DropQuestItem(player, item, player.Walk.Position(now), "QOL Campaign");
    }

    // Act 2, The Ancient Pyramid: the altar that calls the Vaal Oversoul needs The Apex, given after the bandits.
    Task Apex(Player player)
    {
        var c = player.Character;
        return c.EarnedQuestFlag("a2q8-PlacedApex") || c.EarnedQuestFlag("a2q8-KilledShadowMonster") || c.EarnedQuestFlag("a2q8-HaveApex")
            ? Task.CompletedTask : DropQuestItem(player, "The Apex");
    }

    // Act 5: a portal in Oriath Square leads to the Cathedral Rooftop, where the Sign of Purity that starts Kitava drops.
    static readonly (int X, int Y) RooftopPortalAt = (1202, 1458);
    readonly ConditionalWeakTable<Player, object> rooftopPortalIn = new();

    async Task RooftopPortal(Player player)
    {
        if (player.Character.EarnedQuestFlag("a5q6-CompletedBoss") || player.Instance is not { } instance) return;
        if (rooftopPortalIn.TryGetValue(player, out var shownIn) && ReferenceEquals(shownIn, instance)) return;
        rooftopPortalIn.AddOrUpdate(player, instance);
        if (AreaTransitionCatalog.HashOf(RooftopArea) is { } rooftop)
            await Game.SpawnCustomPortal(player, RooftopPortalAt.X, RooftopPortalAt.Y, rooftop);
    }

    Task SignOfPurity(Player player)
    {
        var c = player.Character;
        return c.EarnedQuestFlag("a5q6-CompletedBoss") || c.EarnedQuestFlag("a5q6-HaveItem") || c.EarnedQuestFlag("a5q6-DeliveredItem")
            ? Task.CompletedTask : DropQuestItem(player, "Sign of Purity");
    }

    // Acts 3 and 8: the way to the Labyrinth needs the plaza's waypoint, which the first visit gives.
    static async Task LabyrinthWay(Player player)
    {
        if (Game.HardcoreProgressBlocked(player)) return;
        bool added;
        lock (player.Character.Waypoints) added = player.Character.Waypoints.Add(LabyrinthDay.Plaza);
        if (!added) return;
        CharacterSaves.AddWaypoints(Program.CharacterName(player), [LabyrinthDay.Plaza]);
        await Game.SendWaypointList(player, "QOL Campaign");
    }

    // The plaza: the Normal, Cruel and Merciless trials count as done while the character is there, and are never saved. The
    // level, the Labyrinth before and the Eternal's offering are still asked for.
    readonly ConditionalWeakTable<Player, int[]> lentTrials = new();

    static IEnumerable<LabyrinthTrials.Trial> SkippedTrials => LabyrinthTrials.Trials.Where(t => LabyrinthTrials.Tier(t) is >= 1 and <= 3);

    void LendTrials(Player player)
    {
        if (lentTrials.TryGetValue(player, out _)) return;
        var league = player.Character.LeagueQuestFlags;
        int[] missing = [.. SkippedTrials.Select(t => t.LeagueFlag).Where(f => f > 0 && !league.Contains(f)).Distinct()];
        lentTrials.Add(player, missing);
        league.UnionWith(missing);
    }

    void ReturnTrials(Player player)
    {
        if (!lentTrials.TryGetValue(player, out var lent)) return;
        player.Character.LeagueQuestFlags.ExceptWith(lent);
        lentTrials.Remove(player);
    }

    // Act 9, The Rotting Core: the final boss's portal needs the three spirits dead and a talk with Sin. The spirits die on
    // arrival by the game's own death, without experience or loot: that death is what makes the boss appear.
    const string BlackHeart = "a9q1-BlackHeartOpen";
    static readonly string[] CoreSouls =
        ["Metadata/Monsters/Doedre/DoedreSoul", "Metadata/Monsters/Maligaro/MaligaroSoul", "Metadata/Monsters/Shavronne/ShavronneSoul"];

    static async Task RottingCore(Player player)
    {
        if (Game.HardcoreProgressBlocked(player)) return;
        var souls = player.Area.Monsters.Where(m => m.Value.Variety is { } v && CoreSouls.Contains(v.Id)).ToArray();
        if (souls.Length < CoreSouls.Length) return; // not all there yet
        if (!player.Character.HasQuestFlag(BlackHeart)) await Game.SetQuestFlags(player, ["a9q1-PortalsOpen", BlackHeart]);
        if (!Game.IsMonsterRunner(player)) return;
        foreach (var (id, soul) in souls)
        {
            using (Game.ProjectileMutation(player))
            {
                if (soul.Dead || player.Area.Monsters.GetValueOrDefault(id) != soul) continue;
                soul.NoRewards = true;
                soul.Life = 0;
                soul.Aggro = false;
                soul.Dead = true;
                soul.ActionGeneration++;
                Game.CleanupDeadMonsterLocked(player.Area, id, soul);
            }
            await Game.SendWorldRecord(player, id, InstanceProtocol.LifeUpdate(id, 0), "QOL Campaign: a spirit of The Rotting Core");
            await Game.MonsterKilled(player, id, soul, byMinion: true, byHit: false);
        }
    }
}
