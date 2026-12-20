using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using GameServer.Core;
using GameServer.Core.Protocol.Instance;
using GameServer.Modding;

/// <summary>
/// QOL Filter: a score for every magic or rare item that drops.
///
/// The affixes of an item type (class: One Hand Sword, Boots, Jewel...) are grouped by ModType and prefix or suffix: one
/// group is every tier of one affix. A group is worth a number of points (0 to 100+) at the best roll of its best tier, and
/// less for a weaker roll. Combos (two or three groups together on an item) add points.
///
/// The default points come from defaults.json; what the player changes on the page is saved in data/mods/(id)/ and wins.
///
/// A loot filter cannot read a score, so an item above the threshold drops identified and another one unidentified, and a few
/// rules at the top of the player's loot filter highlight the first and dim or hide the second.
/// </summary>
public sealed class QolFilter(string dataFolder, string filterFolder, Action<string> log, Func<bool> showHudButton) : IQolFeature
{
    public string Id => "filter";
    public string Name => "QOL Filter";
    public string Description => "Pick the stats you want. If an item beats the one you're wearing, it drops identified.";
    public bool Enabled => _choices.Enabled;

    /// <summary>What the player chooses on the page. CompareWith: "" the gear of the character who plays, "fixed" the score
    /// of each item type, or a character's name. LootFilter: the loot filter that gets the rules (empty: the one in use in game).</summary>
    public sealed record Choices(bool Enabled = false, string Low = "dim", bool UniquesIdentified = true, int Margin = 3,
        string CompareWith = "", string LootFilter = "", bool ChatScore = true, bool ClickScore = true, ScoreKey? ScoreKey = null);

    const int RareThreshold = 150, MagicThreshold = 100;
    const string Fixed = "fixed";

    readonly Action<string> _log = log;
    Choices _choices = new();
    ScoreKeyLink? _link;

    ScoreKey Shortcut => _choices.ScoreKey is { } key && key.Error() is null ? key : ScoreKey.Default;
    public string Hint => _choices.ClickScore ? Shortcut.Help() : "";

    public void Load(IModContext mod)
    {
        LoadDefaults(mod.Folder);
        _choices = Read<Choices>("options.json") ?? new();
        LoadPresets();
        _profiles = new(Read<Dictionary<string, Profile>>("characters.json") ?? [], StringComparer.OrdinalIgnoreCase);
        GameEvents.GroundItemPreparing.Add(mod.Manifest.Id, Prepared);
        GameEvents.PlayerEntered.Add(mod.Manifest.Id, player => { Entered(player); return Task.CompletedTask; });
        GameEvents.Command(mod.Manifest.Id, "score", "/score (the score of the item you hold; or /score <inventory id> <item id>)", TellScore);
        _link = new(() => { var k = Shortcut; return new(_choices.ClickScore, k.Ctrl, k.Shift, k.Alt, k.Key, k.Mouse, showHudButton()); }, _log);
        _link.Load(mod.Manifest.Id);
        // QOL Item improves an item after it dropped, then asks here again with the result.
        AppDomain.CurrentDomain.SetData("qolfilter.judge", (Func<Player, Item, Item>)Judge);
        _ = Task.Run(() =>
        {
            try { Classes(); WriteFilter(); } catch (Exception e) { _log($"item types not read: {e}"); }
        });
    }

    public void Dispose()
    {
        _link?.Dispose();
        if (AppDomain.CurrentDomain.GetData("qolfilter.judge") is Delegate d && d.Target == this) AppDomain.CurrentDomain.SetData("qolfilter.judge", null);
    }

    T? Read<T>(string file) where T : class
    {
        string path = Path.Combine(dataFolder, file);
        try { return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path)) : null; }
        catch (Exception e) { _log($"{file} not read ({e.Message}): the defaults are used"); return null; }
    }

    void Save<T>(string file, T value)
    {
        Directory.CreateDirectory(dataFolder);
        string path = Path.Combine(dataFolder, file);
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(path + ".tmp", path, overwrite: true);
    }

    // ------------------------------------------------------------------ item types and their affixes

    /// <summary>An affix of an item type: its tiers, best first.</summary>
    sealed class Group
    {
        public string Key = "";            // "P:ModType" or "S:ModType"
        public string ModType = "";
        public bool Prefix;
        public string Influence = "";      // "" or shaper, elder, crusader, redeemer, hunter, warlord
        public List<ModCatalog.Mod> Tiers = [];
        public int Weight;                 // sum of its tiers' spawn weights (the highest among the type's bases)
        public double[] BestMax = [];      // highest value of each stat at the best tier
        public string Text = "";
    }

    sealed class ClassInfo
    {
        public string Id = "";             // ItemClasses.Id (One Hand Sword)
        public string Name = "";           // ItemClasses.Name, the loot filter's (One Hand Swords)
        public int Bases;
        public Dictionary<string, Group> Groups = new(StringComparer.Ordinal);
        public Dictionary<int, Group> ByModRow = [];
        public int PrefixWeight, SuffixWeight;
    }

    static readonly ItemInfluence[] Influences =
        [ItemInfluence.Shaper, ItemInfluence.Elder, ItemInfluence.Crusader, ItemInfluence.Redeemer, ItemInfluence.Hunter, ItemInfluence.Warlord];

    /// <summary>The scored types: weapons, armour, jewellery, quivers, jewels and flasks.</summary>
    static readonly HashSet<string> Equipment = new(StringComparer.Ordinal)
    {
        "Claw", "Dagger", "Rune Dagger", "Wand", "One Hand Sword", "Thrusting One Hand Sword", "One Hand Axe", "One Hand Mace", "Sceptre",
        "Bow", "Staff", "Warstaff", "Two Hand Sword", "Two Hand Axe", "Two Hand Mace", "Quiver", "Shield",
        "Body Armour", "Helmet", "Gloves", "Boots", "Belt", "Ring", "Amulet", "Jewel", "AbyssJewel",
        "LifeFlask", "ManaFlask", "HybridFlask", "UtilityFlask", "UtilityFlaskCritical",
    };

    Dictionary<string, ClassInfo>? _classes;
    readonly object _gate = new();

    Dictionary<string, ClassInfo> Classes()
    {
        lock (_gate) return _classes ??= BuildCatalog();
    }

    Dictionary<string, ClassInfo> BuildCatalog()
    {
        var items = Program.Items;
        var rolls = Program.Rolls;
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        if (ClientTables.Has("ItemClasses"))
            foreach (var row in ClientTables.Table("ItemClasses"))
                if (row.Text("Id") is { Length: > 0 } cid) names[cid] = row.Text("Name") is { Length: > 0 } n ? n : cid;
        StatDescriptions? descriptions = null;
        try { descriptions = StatDescriptions.Load(); } catch (Exception e) { _log($"stat descriptions not read: {e.Message}"); }

        var result = new Dictionary<string, ClassInfo>(StringComparer.Ordinal);
        var seenShapes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var t in items.All)
        {
            if (!t.Components.Contains("Mods") || t.Cluster is not null || string.IsNullOrEmpty(t.Class)) continue;
            if (!Equipment.Contains(t.Class)) continue;
            var basePool = rolls.Pool(t, 100);
            if (basePool.Count == 0) continue;
            if (!result.TryGetValue(t.Class, out var info))
                result[t.Class] = info = new ClassInfo { Id = t.Class, Name = names.GetValueOrDefault(t.Class, t.Class) };
            info.Bases++;
            string shape = $"{t.Class}/{t.ModDomain}/{string.Join(',', t.Tags.Order(StringComparer.Ordinal))}";
            if (!seenShapes.Add(shape)) continue;
            void Take(IEnumerable<(ModCatalog.Mod Mod, int Weight)> pool, string influence)
            {
                var weights = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (var (m, w) in pool)
                {
                    if (m.GenerationType is not (1 or 2)) continue;
                    bool prefix = m.GenerationType == 1;
                    string type = m.ModType.Length > 0 ? m.ModType : Regex.Replace(m.Id, @"\d+$", "");
                    string key = (prefix ? "P:" : "S:") + type + (influence.Length > 0 ? "@" + influence : "");
                    if (!info.Groups.TryGetValue(key, out var g))
                        info.Groups[key] = g = new Group { Key = key, ModType = type, Prefix = prefix, Influence = influence };
                    if (!g.Tiers.Any(x => x.Row == m.Row)) g.Tiers.Add(m);
                    info.ByModRow.TryAdd(m.Row, g);
                    weights[key] = weights.GetValueOrDefault(key) + w;
                }
                foreach (var (key, w) in weights)
                    if (info.Groups[key].Weight < w) info.Groups[key].Weight = w;
            }
            Take(basePool, "");
            foreach (var influence in Influences)
            {
                var plain = new HashSet<int>(basePool.Select(p => p.Mod.Row));
                Take(rolls.Pool(t, 100, influence).Where(p => !plain.Contains(p.Mod.Row)), influence.ToString().ToLowerInvariant());
            }
        }
        foreach (var info in result.Values)
        {
            info.PrefixWeight = info.Groups.Values.Where(g => g.Prefix && g.Influence.Length == 0).Sum(g => g.Weight);
            info.SuffixWeight = info.Groups.Values.Where(g => !g.Prefix && g.Influence.Length == 0).Sum(g => g.Weight);
            foreach (var g in info.Groups.Values)
            {
                g.Tiers.Sort((a, b) => b.Level.CompareTo(a.Level));
                var best = g.Tiers[0];
                g.BestMax = [.. best.Stats.Select((_, i) => (double)Math.Max(Math.Abs(best.RangeAt(i).Min), Math.Abs(best.RangeAt(i).Max)))];
                g.Text = descriptions is null ? string.Join(", ", best.Stats.Select(s => s.Name)) : Describe(descriptions, best, g.Tiers[^1]);
            }
        }
        _log($"{result.Count} item types, {result.Values.Sum(c => c.Groups.Count)} affixes");
        return result;
    }

    /// <summary>An affix's text with its range, from the weakest to the best tier: "+(3-89) to maximum Life".</summary>
    static string Describe(StatDescriptions descriptions, ModCatalog.Mod best, ModCatalog.Mod worst)
    {
        var parts = new List<string>();
        var done = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < best.Stats.Count; i++)
        {
            string stat = best.Stats[i].Name;
            if (done.Contains(stat)) continue;
            var d = descriptions.For(stat);
            if (d is null) { parts.Add(stat); done.Add(stat); continue; }
            foreach (var s in d.Stats) done.Add(s);
            var sample = d.Stats.Select(st => IndexOf(best, st) is int bi && bi >= 0 ? best.RangeAt(bi).Max : 0).ToArray();
            var variant = d.Variants.FirstOrDefault(v => v.Conditions.Select((c, k) => Fits(c, k < sample.Length ? sample[k] : 0)).All(x => x))
                ?? d.Variants.FirstOrDefault();
            if (variant is null) continue;
            string text = variant.Text;
            for (int k = 0; k < d.Stats.Count; k++)
            {
                int bi = IndexOf(best, d.Stats[k]), wi = IndexOf(worst, d.Stats[k]);
                double lo = wi >= 0 ? worst.RangeAt(wi).Min : bi >= 0 ? best.RangeAt(bi).Min : 0;
                double hi = bi >= 0 ? best.RangeAt(bi).Max : lo;
                foreach (var (name, stat2) in variant.Handlers)
                    if (stat2 == k + 1)
                    {
                        double f = name switch
                        {
                            "per_minute_to_per_second" or "per_minute_to_per_second_0dp" or "per_minute_to_per_second_1dp" or "per_minute_to_per_second_2dp" => 1 / 60.0,
                            "divide_by_one_hundred" or "divide_by_one_hundred_2dp" or "divide_by_one_hundred_and_negate" => 0.01,
                            "milliseconds_to_seconds" or "milliseconds_to_seconds_2dp" or "milliseconds_to_seconds_0dp" => 0.001,
                            "deciseconds_to_seconds" or "divide_by_ten_0dp" or "divide_by_ten_1dp" => 0.1,
                            "negate" or "negate_and_double" => -1,
                            "double" => 2,
                            _ => 1,
                        };
                        lo *= f; hi *= f;
                    }
                string Num(double v) => v.ToString(Math.Abs(v - Math.Round(v)) < 0.001 ? "0" : "0.##", CultureInfo.InvariantCulture);
                (lo, hi) = (Math.Min(lo, hi), Math.Max(lo, hi));
                string range = lo == hi ? Num(hi) : $"({Num(lo)}-{Num(hi)})";
                text = Regex.Replace(text, @"\{" + k + @"(:\+?d)?\}", m => (m.Groups[1].Value.Contains('+') && lo >= 0 ? "+" : "") + range);
            }
            text = Regex.Replace(text, @"\[(?:[^\]|]*\|)?([^\]]*)\]", "$1");
            parts.Add(text.Replace("\\n", " / ").Replace("\n", " / "));
        }
        return string.Join(" / ", parts);
    }

    /// <summary>A condition of a stat description: "#" (any), "1|#", "#|-1", "100", "!0".</summary>
    static bool Fits(string condition, int value)
    {
        condition = condition.Trim();
        if (condition is "" or "#") return true;
        if (condition.StartsWith('!')) return !int.TryParse(condition[1..], out int not) || value != not;
        var parts = condition.Split('|');
        if (parts.Length == 2)
        {
            bool lo = parts[0] == "#" || int.TryParse(parts[0], out int a) && value >= a;
            bool hi = parts[1] == "#" || int.TryParse(parts[1], out int b) && value <= b;
            return lo && hi;
        }
        return int.TryParse(condition, out int exact) ? value == exact : true;
    }

    static int IndexOf(ModCatalog.Mod m, string stat)
    {
        for (int i = 0; i < m.Stats.Count; i++) if (m.Stats[i].Name == stat) return i;
        return -1;
    }

    // ------------------------------------------------------------------ stat weights

    /// <summary>A default rule: the affixes whose ModType matches Match, on the item types that match Classes (empty: all), are
    /// worth Points. The last rule that matches wins.</summary>
    public sealed record Rule(string Match, string? Classes, int Points);
    public sealed record Combo(string Name, string? Classes, string[] Groups, int Points);
    /// <summary>A group of similar stats (attributes, resistances, defences...) with one slider on the page. The first group
    /// whose Match fits the ModType wins. Points: the whole group's importance (ByClass: per item type, the first that
    /// matches); without Points each affix keeps its rule.</summary>
    public sealed record Family(string Id, string Label, string Match, int? Points = null, Dictionary<string, int>? ByClass = null, string? Help = null);
    public sealed record Defaults(int Unknown, List<Rule> Rules, List<Combo> Combos, Dictionary<string, int>? Thresholds = null, double Curve = 2,
        Dictionary<string, int>? MagicThresholds = null, List<Family>? Families = null,
        Dictionary<string, int>? NeutralThresholds = null, Dictionary<string, int>? NeutralMagicThresholds = null);
    public sealed class ClassWeights
    {
        public int? Threshold { get; set; }
        public Dictionary<string, int> Points { get; set; } = new(StringComparer.Ordinal);
        public Dictionary<string, int> Families { get; set; } = new(StringComparer.Ordinal);
        public bool Off { get; set; }
        [System.Text.Json.Serialization.JsonIgnore] public bool Empty => Points.Count == 0 && Families.Count == 0 && Threshold is null && !Off;
    }

    Defaults _defaults = new(10, [], []);
    List<(Regex Match, Regex? Classes, int Points)> _rules = [];
    List<(Family Family, Regex Match, List<(Regex Classes, int Points)> ByClass)> _families = [];
    /// <summary>A stat profile: how much each stat matters to a build. Neutral: every stat is worth the same at its best roll
    /// (NeutralPoints), without combos, until the player changes it.</summary>
    public sealed class Preset
    {
        public bool Neutral { get; set; }
        public Dictionary<string, ClassWeights> Classes { get; set; } = new(StringComparer.Ordinal);
    }
    public sealed class PresetFile
    {
        public string Active { get; set; } = "General";
        public Dictionary<string, Preset> Presets { get; set; } = new(StringComparer.Ordinal);
    }
    const int NeutralPoints = 50;
    PresetFile _presets = new();
    Preset ActivePreset => _presets.Presets.TryGetValue(_presets.Active, out var p) ? p : _presets.Presets.Values.First();
    Dictionary<string, ClassWeights> _weights => ActivePreset.Classes;
    bool Neutral => ActivePreset.Neutral;

    void LoadDefaults(string folder)
    {
        string file = Path.Combine(folder, "defaults.json");
        try
        {
            if (File.Exists(file))
                _defaults = JsonSerializer.Deserialize<Defaults>(File.ReadAllText(file), new JsonSerializerOptions { PropertyNameCaseInsensitive = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true })
                    ?? _defaults;
        }
        catch (Exception e) { _log($"defaults.json not read ({e.Message}): every affix is worth {_defaults.Unknown}"); }
        _rules = [.. _defaults.Rules.Select(r => (new Regex(r.Match, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
            string.IsNullOrEmpty(r.Classes) ? null : new Regex(r.Classes, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant), r.Points))];
        _families = [.. (_defaults.Families ?? []).Select(f => (f, new Regex(f.Match, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
            (f.ByClass ?? []).Select(b => (new Regex(b.Key, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant), b.Value)).ToList()))];
    }

    static readonly Dictionary<string, string> InfluenceNames = new(StringComparer.Ordinal)
    {
        ["shaper"] = "Shaper", ["elder"] = "Elder", ["crusader"] = "Crusader", ["redeemer"] = "Redeemer", ["hunter"] = "Hunter", ["warlord"] = "Warlord",
    };

    /// <summary>An affix's group: one per influence, else the first group of defaults.json that matches, else "other".</summary>
    readonly System.Collections.Concurrent.ConcurrentDictionary<Group, (string Id, string Label, Family? Family)> _familyOf = new();

    (string Id, string Label, Family? Family) FamilyOf(Group g) => _familyOf.GetOrAdd(g, FindFamily);

    (string Id, string Label, Family? Family) FindFamily(Group g)
    {
        if (g.Influence.Length > 0) return ("inf:" + g.Influence, "Influence: " + InfluenceNames.GetValueOrDefault(g.Influence, g.Influence), null);
        foreach (var (f, match, _) in _families) if (match.IsMatch(g.ModType)) return (f.Id, f.Label, f);
        return ("other", "Other", null);
    }

    int? FamilyDefault(string classId, Family? f)
    {
        if (f is null) return null;
        if (Neutral) return NeutralPoints;
        foreach (var (f2, _, byClass) in _families)
            if (ReferenceEquals(f2, f))
                foreach (var (classes, p) in byClass) if (classes.IsMatch(classId)) return p;
        return f.Points;
    }

    void LoadPresets()
    {
        _presets = Read<PresetFile>("presets.json") ?? new();
        _presets.Presets = new(_presets.Presets, StringComparer.Ordinal);
        foreach (var p in _presets.Presets.Values) p.Classes = new(p.Classes, StringComparer.Ordinal);
        if (_presets.Presets.Count == 0) _presets.Presets["General"] = new Preset { Neutral = true };
        if (!_presets.Presets.ContainsKey(_presets.Active)) _presets.Active = _presets.Presets.Keys.First();
    }

    void SavePresets() => Save("presets.json", _presets);

    int DefaultPoints(string classId, Group g)
    {
        if (Neutral) return NeutralPoints;
        if (FamilyDefault(classId, FamilyOf(g).Family) is int fp) return fp;
        return RulePoints(classId, g);
    }

    int RulePoints(string classId, Group g)
    {
        int points = _defaults.Unknown;
        foreach (var (match, classes, p) in _rules)
            if (match.IsMatch(g.ModType) && (classes is null || classes.IsMatch(classId))) points = p;
        return points;
    }

    /// <summary>An item type unticked on the page: not scored, dropped as usual, left out of the loot filter's rules.</summary>
    bool IsOff(string classId) => _weights.TryGetValue(classId, out var w) && w.Off;

    int Points(string classId, Group g)
    {
        if (!_weights.TryGetValue(classId, out var w)) return DefaultPoints(classId, g);
        if (w.Points.TryGetValue(g.Key, out int p)) return p;
        return w.Families.TryGetValue(FamilyOf(g).Id, out int fp) ? fp : DefaultPoints(classId, g);
    }

    // ------------------------------------------------------------------ worn gear

    /// <summary>The score of what a character wears, per item type (the lowest when it wears several: two rings, jewels,
    /// flasks). An item of that type has to beat it by the margin.</summary>
    public sealed class Profile
    {
        public DateTime Read { get; set; }
        public Dictionary<string, int> Scores { get; set; } = new(StringComparer.Ordinal);
        public List<string> Items { get; set; } = [];
    }

    Dictionary<string, Profile> _profiles = new(StringComparer.OrdinalIgnoreCase);

    static readonly (byte Inventory, string Slot)[] GearSlots =
    [
        (PlayerInventories.Weapon1, "Main hand"), (PlayerInventories.Offhand1, "Off hand"), (PlayerInventories.Helmet, "Helmet"),
        (PlayerInventories.BodyArmour, "Body"), (PlayerInventories.Gloves, "Gloves"), (PlayerInventories.Boots, "Boots"),
        (PlayerInventories.Amulet, "Amulet"), (PlayerInventories.Ring1, "Ring 1"), (PlayerInventories.Ring2, "Ring 2"),
        (PlayerInventories.Ring3, "Ring 3"), (PlayerInventories.Belt, "Belt"), (PlayerInventories.Flask, "Flask"),
        (PlayerInventories.PassiveJewels, "Jewel"),
    ];

    /// <summary>The types every character can wear: with the slot empty, any item is better than nothing.</summary>
    static readonly (string Class, int Slots)[] AlwaysWorn =
        [("Helmet", 1), ("Body Armour", 1), ("Gloves", 1), ("Boots", 1), ("Amulet", 1), ("Belt", 1), ("Ring", 2)];

    // The gear is read at most once a second, even when ten items drop at once.
    readonly Dictionary<string, long> _lastRead = new(StringComparer.OrdinalIgnoreCase);

    void Entered(Player player)
    {
        if (_choices.Enabled) ReadGear(player, Program.PlayerOf(player).Character);
    }

    /// <summary>Scores what the character wears now, so changed gear counts from the next drop on.</summary>
    void ReadGear(Player player, string character)
    {
        lock (_lastRead)
        {
            long now = Environment.TickCount64;
            if (_lastRead.TryGetValue(character, out long last) && now - last < 1000) return;
            _lastRead[character] = now;
        }
        try
        {
            var types = Game.ItemsFor(player);
            var inventories = Game.ItemsOf(player);
            var profile = new Profile { Read = DateTime.Now };
            var worn = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var (inventory, slot) in GearSlots)
                foreach (var placed in inventories.Items(inventory))
                {
                    var item = placed.Item;
                    if (types.ByHash(item.TypeHash) is not { } type || !Classes().ContainsKey(type.Class)) continue;
                    worn[type.Class] = worn.GetValueOrDefault(type.Class) + 1;
                    // A unique's worth is not in its affixes: its type keeps the fixed score.
                    if (item.Rarity == ItemRarity.Unique) { profile.Items.Add($"{slot}: {type.Name} (unique)"); continue; }
                    int score = (int)Math.Round(Score(item, type)?.Score ?? 0);
                    profile.Scores[type.Class] = profile.Scores.TryGetValue(type.Class, out int had) ? Math.Min(had, score) : score;
                    profile.Items.Add($"{slot}: {type.Name}, {score}");
                }
            foreach (var (cls, slots) in AlwaysWorn)
                if (worn.GetValueOrDefault(cls) < slots) profile.Scores[cls] = 0;
            lock (_gate)
            {
                // Same gear as before: nothing to write.
                if (_profiles.TryGetValue(character, out var old) && old.Items.SequenceEqual(profile.Items) && old.Scores.Count == profile.Scores.Count
                    && old.Scores.All(k => profile.Scores.TryGetValue(k.Key, out int v) && v == k.Value)) return;
                _profiles[character] = profile;
                Save("characters.json", _profiles);
            }
        }
        catch (Exception e) { _log($"worn gear not read: {e.Message}"); }
    }

    int Threshold(string classId, bool magic, string character)
    {
        string who = _choices.CompareWith.Length > 0 ? _choices.CompareWith : character;
        if (who != Fixed)
            lock (_gate)
                if (_profiles.TryGetValue(who, out var p) && p.Scores.TryGetValue(classId, out int worn)) return worn + _choices.Margin;
        return Threshold(classId, magic);
    }

    int Threshold(string classId, bool magic) =>
        !magic && _weights.TryGetValue(classId, out var w) && w.Threshold is { } t ? t : DefaultThreshold(classId, magic);

    /// <summary>The default score of an item type, from defaults.json (its own table for a neutral stat profile).</summary>
    int DefaultThreshold(string classId, bool magic)
    {
        var table = magic ? (Neutral ? _defaults.NeutralMagicThresholds : _defaults.MagicThresholds) : Neutral ? _defaults.NeutralThresholds : _defaults.Thresholds;
        if (table?.GetValueOrDefault(classId) is int d and > 0) return d;
        return magic ? MagicThreshold : RareThreshold;
    }

    // ------------------------------------------------------------------ score

    public sealed record Line(string Group, string Text, double Quality, double Points);

    /// <summary>An item's score: each explicit affix is worth its points times how good its roll is against the best tier, plus
    /// the combos whose groups are all on the item.</summary>
    (double Score, List<Line> Lines)? Score(Item item, ItemCatalog.BaseType type)
    {
        if (!Classes().TryGetValue(type.Class, out var info)) return null;
        var mods = Program.Items.Mods;
        var lines = new List<Line>();
        // How good each affix is (the best roll when it is there twice), for the combos.
        var present = new Dictionary<string, double>(StringComparer.Ordinal);
        double score = 0;
        foreach (var m in item.Mods)
        {
            if (m.Section != ModSection.Explicit || mods.ByHash(m.Hash) is not { } mod || !info.ByModRow.TryGetValue(mod.Row, out var g)) continue;
            double q = 0; int n = 0;
            for (int i = 0; i < m.Values.Count && i < g.BestMax.Length; i++)
                if (g.BestMax[i] > 0) { q += Math.Min(1.2, Math.Abs(m.Values[i]) / g.BestMax[i]); n++; }
            q = n > 0 ? q / n : 1;
            // A roll at 50% of the best is only worth a quarter of the points (Curve = 2): high tiers matter.
            double p = Points(info.Id, g) * Math.Pow(q, _defaults.Curve);
            score += p;
            foreach (string k in new[] { g.Key, g.ModType })
                present[k] = Math.Max(present.GetValueOrDefault(k), q);
            lines.Add(new Line(g.Key, g.Text, q, p));
        }
        foreach (var combo in Neutral ? [] : _defaults.Combos)
        {
            if (!string.IsNullOrEmpty(combo.Classes) && !Regex.IsMatch(info.Id, combo.Classes, RegexOptions.IgnoreCase)) continue;
            double weakest = 1;
            bool all = true;
            foreach (string pattern in combo.Groups)
            {
                var hits = present.Where(k => Regex.IsMatch(k.Key, pattern, RegexOptions.IgnoreCase)).Select(k => k.Value).ToList();
                if (hits.Count == 0) { all = false; break; }
                weakest = Math.Min(weakest, hits.Max());
            }
            if (!all) continue;
            // A combo is worth as much as its weakest affix allows.
            double bonus = combo.Points * Math.Pow(Math.Min(1, weakest), _defaults.Curve);
            score += bonus;
            lines.Add(new Line("combo", combo.Name, weakest, bonus));
        }
        return (score, lines);
    }

    // ------------------------------------------------------------------ drops

    /// <summary>The item QOL Item asks about: good enough, it is identified; otherwise unidentified and without its mark.</summary>
    Item Judge(Player player, Item item)
    {
        if (!_choices.Enabled || Rate(player, item) is not { } rated) return item;
        // The same drop, improved: only its final score is written.
        lock (_announcing)
            if (_announcing.FindIndex(a => a.Player == player && a.Item.TypeHash == item.TypeHash && a.Item.ItemLevel == item.ItemLevel) is >= 0 and var i)
                _announcing.RemoveAt(i);
        if (!rated.Good) return item with { Identified = false, Synthesised = false };
        Announce(player, item, rated);
        return Identify(player, item);
    }

    /// <summary>A newly rolled ground item, before the client sees it.</summary>
    Item Prepared(Player player, Item item)
    {
        if (!_choices.Enabled) return item;
        if (item.Rarity == ItemRarity.Unique) return _choices.UniquesIdentified && !item.Identified ? item with { Identified = true } : item;
        try
        {
            if (Rate(player, item) is not { } rated) return item;
            if (!rated.Good) return item.Identified ? item with { Identified = false } : item;
            Announce(player, item, rated);
            return Identify(player, item);
        }
        catch (Exception e) { _log($"item not scored: {e.Message}"); return item; }
    }

    readonly record struct Rating(double Score, int Threshold)
    {
        // An item with none of the wanted stats is never good, even against a score of 0.
        public bool Good => Score > 0 && Score >= Threshold;
        public override string ToString() => $"{Math.Floor(Score)}";
    }

    /// <summary>A magic or rare item's score and the one it needs; null for an item the filter does not score.</summary>
    Rating? Rate(Player player, Item item)
    {
        if (item.Rarity is not (ItemRarity.Magic or ItemRarity.Rare) || item.Mirrored) return null;
        if (Game.ItemsFor(player).ByHash(item.TypeHash) is not { } type || !type.Components.Contains("Mods") || IsOff(type.Class)) return null;
        if (Score(item, type) is not { } scored) return null;
        string character = Program.PlayerOf(player).Character;
        ReadGear(player, character);
        return new(scored.Score, Threshold(type.Class, item.Rarity == ItemRarity.Magic, character));
    }

    // ------------------------------------------------------------------ scores in the chat

    sealed record Announcement(Player Player, Item Item);
    readonly List<Announcement> _announcing = [];

    /// <summary>Writes a good drop's score in the chat, a moment later: QOL Item may still improve the item (see Judge).</summary>
    void Announce(Player player, Item item, Rating rated)
    {
        if (!_choices.ChatScore) return;
        var mine = new Announcement(player, item);
        lock (_announcing) _announcing.Add(mine);
        _ = Task.Run(async () =>
        {
            await Task.Delay(500);
            lock (_announcing)
                if (_announcing.FindIndex(a => ReferenceEquals(a, mine)) is >= 0 and var i) _announcing.RemoveAt(i);
                else return;
            try { await Program.PlayerOf(player).Tell($"{NameOf(player, item)}: {rated}"); }
            catch (Exception e) { _log($"score not written: {e.Message}"); }
        });
    }

    static string NameOf(Player player, Item item) => Game.ItemsFor(player).ByHash(item.TypeHash)?.Name ?? "Item";

    /// <summary>/score: the score of the item on the cursor, or of the item with these ids (what the shortcut sends, see ScoreKey).</summary>
    Task TellScore(Player player, string[] args)
    {
        var p = Program.PlayerOf(player);
        if (args.Length == 2 && !_choices.ClickScore) return Task.CompletedTask;
        Item? item;
        if (args.Length == 0) item = Game.ItemsOf(player).Items(PlayerInventories.Cursor).FirstOrDefault()?.Item;
        else if (args.Length == 2 && uint.TryParse(args[0], out uint inventory) && uint.TryParse(args[1], out uint id))
            item = (PlayerInventories.Row(inventory) is { } row ? Game.ItemsOf(player).Items(row)
                : Game.StashOf(player) is var stash && stash.TabOf(inventory) is { } tab ? stash.Inventory(tab).Items : [])
                .FirstOrDefault(i => i.Id == id)?.Item;
        else return p.Tell("QOL: /score gives the score of the item you hold.");
        if (item is null) return p.Tell(args.Length == 0 ? "QOL: pick up an item first, then type /score." : "QOL: item not found, try again.");
        string name = NameOf(player, item);
        if (Rate(player, item) is not { } rated) return p.Tell($"{name}: no score");
        return p.Tell($"{name}: {rated}");
    }

    static Item Identify(Player player, Item item)
    {
        var now = item.Identified ? item : item with { Identified = true };
        return now.Rarity == ItemRarity.Rare && now.NameWords.Count == 0 && Game.ItemsFor(player).ByHash(item.TypeHash) is { } type
            ? now with { NameWords = Game.RollsFor(player).RareName(type, Random.Shared) } : now;
    }

    // ------------------------------------------------------------------ loot filter

    const string BlockStart = "# >>> QOL Filter (LocalExile mod) >>>", BlockEnd = "# <<< QOL Filter <<<";

    /// <summary>The folders the game reads loot filters from.</summary>
    string[] FilterFolders()
    {
        if (filterFolder.Trim().Length > 0) return [filterFolder.Trim()];
        string documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (documents.Length == 0) return [];
        string poe = Path.Combine(documents, "My Games", "Path of Exile");
        return [poe, Path.Combine(poe, "LocalExile")];
    }

    /// <summary>The player's loot filters, by name.</summary>
    List<string> LootFilters() => [.. FilterFolders().Where(Directory.Exists).SelectMany(f => Directory.GetFiles(f, "*.filter"))
        .Select(f => Path.GetFileNameWithoutExtension(f)).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)];

    /// <summary>The loot filter that gets the rules: the one chosen on the page, else the one in use in game.</summary>
    string ChosenFilter()
    {
        if (_choices.LootFilter.Length > 0) return _choices.LootFilter;
        foreach (string folder in FilterFolders().Reverse())
            try
            {
                string config = Path.Combine(folder, "production_Config.ini");
                if (!File.Exists(config)) continue;
                string used = File.ReadLines(config).FirstOrDefault(l => l.StartsWith("item_filter=", StringComparison.Ordinal))?[12..].Trim() ?? "";
                // A filter followed on the website has an id here instead of a file name.
                if (used.EndsWith(".filter", StringComparison.OrdinalIgnoreCase) && LootFilters().Contains(Path.GetFileNameWithoutExtension(used), StringComparer.OrdinalIgnoreCase))
                    return Path.GetFileNameWithoutExtension(used);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return "";
    }

    List<string> FilterBlock()
    {
        string classes = string.Join(" ", Classes().Values.Where(c => !IsOff(c.Id)).Select(c => $"\"{c.Name}\"").Order(StringComparer.Ordinal));
        if (!_choices.Enabled || classes.Length == 0) return [];
        List<string> lines =
        [
            "# Good score: the item drops identified.",
            "Show",
            "    Rarity Magic Rare",
            "    Identified True",
            $"    Class == {classes}",
            "    SetBorderColor 0 190 255 255",
            "    SetFontSize 40",
            "    PlayEffect Blue Temp",
            "    MinimapIcon 1 Blue Circle",
            "",
        ];
        if (_choices.Low is "dim" or "hide")
            lines.AddRange(
            [
                "# Score too low: the item drops unidentified.",
                _choices.Low == "hide" ? "Hide" : "Show",
                "    Rarity Magic Rare",
                "    Identified False",
                "    SynthesisedItem False",
                $"    Class == {classes}",
                "    SetFontSize 18",
                "    SetTextColor 160 160 160 180",
                "    SetBackgroundColor 0 0 0 120",
                "",
            ]);
        return lines;
    }

    /// <summary>Puts the rules at the top of the chosen loot filter and takes them out of every other one. Turned off, they
    /// leave the chosen one too, so each file is as it was. Only the lines between the two marks are ever touched.</summary>
    void WriteFilter()
    {
        lock (_gate)
        {
            string chosen = ChosenFilter();
            var block = FilterBlock();
            foreach (string file in FilterFolders().Where(Directory.Exists).SelectMany(f => Directory.GetFiles(f, "*.filter")))
                try
                {
                    // Latin-1 keeps every byte of the player's file, whatever its encoding.
                    string before = File.ReadAllText(file, Encoding.Latin1), text = before;
                    string line = before.Contains("\r\n") ? "\r\n" : "\n";
                    int from = text.IndexOf(BlockStart, StringComparison.Ordinal), to = text.IndexOf(BlockEnd, StringComparison.Ordinal);
                    if (from >= 0 && to > from)
                    {
                        int end = text.IndexOf('\n', to);
                        text = text.Remove(from, (end < 0 ? text.Length : end + 1) - from);
                    }
                    if (block.Count > 0 && Path.GetFileNameWithoutExtension(file).Equals(chosen, StringComparison.OrdinalIgnoreCase))
                    {
                        // At the top, but after a byte order mark and after QOL Item's rules.
                        int at = text.StartsWith("\u00ef\u00bb\u00bf", StringComparison.Ordinal) ? 3 : 0;
                        int other = text.IndexOf("# <<< qolitem <<<", StringComparison.Ordinal);
                        if (other >= 0 && text.IndexOf('\n', other) is var next and >= 0) at = next + 1;
                        text = text.Insert(at, string.Join(line, [BlockStart, .. block, BlockEnd]) + line);
                    }
                    if (text == before) continue;
                    File.WriteAllText(file + ".tmp", text, Encoding.Latin1);
                    File.Move(file + ".tmp", file, overwrite: true);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _log($"loot filter not changed: {Path.GetFileName(file)}: {e.Message}"); }
        }
    }

    JsonObject OptionsJson()
    {
        lock (_gate)
            return new JsonObject
            {
                ["low"] = _choices.Low, ["uniquesIdentified"] = _choices.UniquesIdentified, ["margin"] = _choices.Margin,
                ["chatScore"] = _choices.ChatScore, ["clickScore"] = _choices.ClickScore, ["scoreKey"] = Shortcut.Label(), ["hint"] = Hint,
                ["compareWith"] = _choices.CompareWith, ["lootFilter"] = ChosenFilter(),
                ["filters"] = new JsonArray([.. LootFilters().Select(f => (JsonNode)f)]),
                ["characters"] = new JsonArray([.. _profiles.Keys.Order(StringComparer.OrdinalIgnoreCase).Select(c => (JsonNode)c)]),
            };
    }

    public void Enable(bool on)
    {
        lock (_gate)
        {
            _choices = _choices with { Enabled = on };
            Save("options.json", _choices);
        }
        WriteFilter();
    }

    (int, JsonNode) SetOptions(JsonObject o)
    {
        string Text(string name, string now) => o[name] is JsonValue v && v.TryGetValue(out string? s) ? s : now;
        bool Flag(string name, bool now) => o[name] is JsonValue v && v.TryGetValue(out bool b) ? b : now;
        lock (_gate)
        {
            string low = Text("low", _choices.Low);
            var key = o["scoreKey"] is { } chosen ? ScoreKey.Parse(chosen) ?? ScoreKey.Default : _choices.ScoreKey;
            if (o["scoreKey"] is not null && key!.Error() is { } wrong) return (400, new JsonObject { ["error"] = wrong });
            if (low is not ("dim" or "hide" or "keep")) return (400, new JsonObject { ["error"] = "unknown choice" });
            _choices = new(_choices.Enabled, low, Flag("uniquesIdentified", _choices.UniquesIdentified),
                o["margin"] is JsonValue m && m.TryGetValue(out int margin) ? Math.Clamp(margin, 0, 200) : _choices.Margin,
                Text("compareWith", _choices.CompareWith), Text("lootFilter", _choices.LootFilter), Flag("chatScore", _choices.ChatScore), Flag("clickScore", _choices.ClickScore), key);
            Save("options.json", _choices);
        }
        WriteFilter();
        _link?.SendAll();
        return (200, OptionsJson());
    }

    JsonObject PresetsJson()
    {
        lock (_gate)
            return new JsonObject
            {
                ["active"] = _presets.Active,
                ["presets"] = new JsonArray([.. _presets.Presets.OrderBy(p => p.Key, StringComparer.Ordinal)
                    .Select(p => (JsonNode)new JsonObject { ["name"] = p.Key, ["neutral"] = p.Value.Neutral })]),
            };
    }

    public (int, JsonNode) Route(string method, string target, string body)
    {
        string route = target.Split('?')[0];
        string query = target.Contains('?') ? target[(target.IndexOf('?') + 1)..] : "";
        string Arg(string name) => WebUtility.UrlDecode(query.Split('&').Select(p => p.Split('=', 2))
            .FirstOrDefault(p => p[0] == name)?.ElementAtOrDefault(1) ?? "");
        var classes = Classes();
        if (method == "GET" && route == "/classes")
            return (200, new JsonArray([.. classes.Values.OrderBy(c => c.Name, StringComparer.Ordinal).Select(c => (JsonNode)new JsonObject
            {
                ["id"] = c.Id, ["name"] = c.Name, ["bases"] = c.Bases, ["groups"] = c.Groups.Count,
                ["threshold"] = Threshold(c.Id, false), ["custom"] = _weights.TryGetValue(c.Id, out var cw) && (cw.Points.Count > 0 || cw.Families.Count > 0 || cw.Threshold is not null),
                ["off"] = IsOff(c.Id),
            })]));
        if (method == "GET" && route == "/class" && classes.TryGetValue(Arg("id"), out var info))
        {
            var groups = new JsonArray();
            foreach (var g in info.Groups.Values.OrderBy(g => g.Prefix ? 0 : 1).ThenBy(g => g.Influence).ThenByDescending(g => g.Weight))
            {
                int total = g.Prefix ? info.PrefixWeight : info.SuffixWeight;
                groups.Add(new JsonObject
                {
                    ["key"] = g.Key, ["type"] = g.ModType, ["prefix"] = g.Prefix, ["influence"] = g.Influence, ["text"] = g.Text,
                    ["weight"] = g.Weight, ["share"] = g.Influence.Length == 0 && total > 0 ? Math.Round(100.0 * g.Weight / total, 2) : null,
                    ["tiers"] = g.Tiers.Count, ["level"] = g.Tiers[^1].Level, ["bestLevel"] = g.Tiers[0].Level,
                    ["points"] = Points(info.Id, g), ["default"] = DefaultPoints(info.Id, g),
                    ["custom"] = _weights.TryGetValue(info.Id, out var w) && w.Points.ContainsKey(g.Key),
                    ["family"] = FamilyOf(g).Id, ["max"] = g.BestMax.Length > 0 ? Math.Round(g.BestMax[0], 2) : null,
                });
            }
            var families = new JsonArray();
            var order = _families.Select(f => f.Family.Id).ToList();
            foreach (var fam in info.Groups.Values.Select(FamilyOf).DistinctBy(f => f.Id)
                .OrderBy(f => f.Id.StartsWith("inf:", StringComparison.Ordinal) ? 2 : f.Id == "other" ? 1 : 0)
                .ThenBy(f => order.IndexOf(f.Id)).ThenBy(f => f.Id, StringComparer.Ordinal))
            {
                int? set = _weights.TryGetValue(info.Id, out var fw) && fw.Families.TryGetValue(fam.Id, out int fv) ? fv : null;
                families.Add(new JsonObject
                {
                    ["id"] = fam.Id, ["label"] = fam.Label, ["help"] = fam.Family?.Help,
                    ["default"] = FamilyDefault(info.Id, fam.Family), ["value"] = set,
                });
            }
            return (200, new JsonObject
            {
                ["id"] = info.Id, ["name"] = info.Name, ["threshold"] = Threshold(info.Id, false), ["defaultThreshold"] = DefaultThreshold(info.Id, false),
                ["magicThreshold"] = Threshold(info.Id, true), ["groups"] = groups, ["families"] = families,
                ["combos"] = new JsonArray([.. (Neutral ? [] : _defaults.Combos).Where(c => string.IsNullOrEmpty(c.Classes) || Regex.IsMatch(info.Id, c.Classes, RegexOptions.IgnoreCase))
                    .Select(c => (JsonNode)new JsonObject { ["name"] = c.Name, ["points"] = c.Points })]),
            });
        }
        if (method == "GET" && route == "/all")
        {
            // "All items": every stat group over all the ticked item types.
            var order = _families.Select(f => f.Family.Id).ToList();
            var byFam = new Dictionary<string, (string Label, string? Help, List<(ClassInfo C, Group G)> Members)>(StringComparer.Ordinal);
            lock (_gate)
            {
                foreach (var c in classes.Values.Where(c => !IsOff(c.Id)))
                    foreach (var g in c.Groups.Values)
                    {
                        var f = FamilyOf(g);
                        if (f.Id.StartsWith("inf:", StringComparison.Ordinal)) continue;
                        if (!byFam.TryGetValue(f.Id, out var e)) byFam[f.Id] = e = (f.Label, f.Family?.Help, []);
                        e.Members.Add((c, g));
                    }
                var fams = new JsonArray();
                foreach (var (id, (label, help, members)) in byFam.OrderBy(p => p.Key == "other" ? 1 : 0).ThenBy(p => order.IndexOf(p.Key)))
                {
                    var perClass = members.Select(m => m.C.Id).Distinct().Select(c =>
                        _weights.TryGetValue(c, out var w) && w.Families.TryGetValue(id, out int v) ? v : (int?)null).ToList();
                    int? value = perClass.All(v => v is not null && v == perClass[0]) ? perClass[0] : null;
                    var pts = members.Select(m => Points(m.C.Id, m.G)).ToList();
                    fams.Add(new JsonObject
                    {
                        ["id"] = id, ["label"] = label, ["help"] = help, ["value"] = value,
                        ["average"] = (int)Math.Round(pts.Average()), ["min"] = pts.Min(), ["max"] = pts.Max(),
                        ["classes"] = perClass.Count,
                        ["stats"] = new JsonArray([.. members.GroupBy(m => m.G.Key).OrderBy(k => k.First().G.Prefix ? 0 : 1)
                            .ThenByDescending(k => k.Count()).Select(k =>
                            {
                                var sp = k.Select(m => Points(m.C.Id, m.G)).ToList();
                                return (JsonNode)new JsonObject
                                {
                                    ["key"] = k.Key, ["text"] = k.First().G.Text, ["prefix"] = k.First().G.Prefix,
                                    ["classes"] = k.Count(), ["min"] = sp.Min(), ["max"] = sp.Max(),
                                    ["average"] = (int)Math.Round(sp.Average()),
                                    ["custom"] = k.Count(m => _weights.TryGetValue(m.C.Id, out var w) && w.Points.ContainsKey(k.Key)),
                                };
                            })]),
                    });
                }
                return (200, new JsonObject { ["families"] = fams });
            }
        }
        if (method == "POST" && route is "/familyAll" or "/pointsAll" && JsonNode.Parse(body) is JsonObject aj
            && aj["family"]?.GetValue<string>() is { } allFam)
        {
            int? value = aj["points"] is JsonValue av && av.TryGetValue(out int ap) ? Math.Clamp(ap, 0, 1000) : null;
            string? onlyKey = route == "/pointsAll" ? aj["key"]?.GetValue<string>() : null;
            if (route == "/pointsAll" && onlyKey is null) return (400, new JsonObject { ["error"] = "key is missing" });
            int changed = 0;
            lock (_gate)
            {
                foreach (var c in classes.Values)
                {
                    var members = c.Groups.Values.Where(g => FamilyOf(g).Id == allFam && (onlyKey is null || g.Key == onlyKey)).ToList();
                    if (members.Count == 0) continue;
                    if (!_weights.TryGetValue(c.Id, out var w)) _weights[c.Id] = w = new ClassWeights();
                    if (onlyKey is null)
                    {
                        // The group everywhere: its value on every type, and its affixes follow the group again.
                        if (value is int v) w.Families[allFam] = v; else w.Families.Remove(allFam);
                        foreach (var g in members) w.Points.Remove(g.Key);
                    }
                    else if (value is int v) w.Points[onlyKey] = v;
                    else w.Points.Remove(onlyKey);
                    if (w.Empty) _weights.Remove(c.Id);
                    changed++;
                }
                SavePresets();
            }
            return (200, new JsonObject { ["ok"] = true, ["classes"] = changed });
        }
        if (method == "GET" && route == "/sample" && classes.TryGetValue(Arg("id"), out var sampled))
        {
            // 500 items rolled as ground drops (item level 84) on this type's bases: how many pass.
            var types = Program.Items.All.Where(t => t.Class == sampled.Id && t.Components.Contains("Mods")).ToList();
            var rng = new Random(12345);
            var scores = new List<(double Score, List<Line> Lines)>();
            bool magic = Arg("rarity") == "magic";
            int threshold = Threshold(sampled.Id, magic);
            for (int i = 0; i < 500 && types.Count > 0; i++)
            {
                var t = types[rng.Next(types.Count)];
                var rolled = Program.Rolls.Roll(ItemCatalog.Create(t) with { ItemLevel = 84 }, magic ? ItemRarity.Magic : ItemRarity.Rare, rng);
                if (Score(rolled, t) is { } r) scores.Add(r);
            }
            scores.Sort((a, b) => b.Score.CompareTo(a.Score));
            JsonNode Show((double Score, List<Line> Lines) r) => new JsonObject
            {
                ["score"] = Math.Round(r.Score),
                ["lines"] = new JsonArray([.. r.Lines.Select(l => (JsonNode)$"{Math.Round(l.Points)} - {(l.Group == "combo" ? "combo: " : "")}{l.Text}")]),
            };
            int pass = scores.Count(x => x.Score >= threshold);
            return (200, new JsonObject
            {
                ["count"] = scores.Count, ["pass"] = pass, ["percent"] = scores.Count > 0 ? Math.Round(100.0 * pass / scores.Count, 1) : 0,
                ["median"] = scores.Count > 0 ? Math.Round(scores[scores.Count / 2].Score) : 0,
                ["top10"] = scores.Count > 0 ? Math.Round(scores[scores.Count / 10].Score) : 0,
                ["top5"] = scores.Count > 0 ? Math.Round(scores[scores.Count / 20].Score) : 0,
                ["top2"] = scores.Count > 0 ? Math.Round(scores[scores.Count / 50].Score) : 0,
                ["best"] = new JsonArray([.. scores.Take(3).Select(Show)]),
                ["justAbove"] = scores.Where(x => x.Score >= threshold).TakeLast(1).Select(Show).FirstOrDefault(),
                ["justBelow"] = scores.FirstOrDefault(x => x.Score < threshold) is { Lines: not null } jb ? Show(jb) : null,
            });
        }
        if (method == "GET" && route == "/presets")
            return (200, PresetsJson());
        if (method == "POST" && route == "/preset" && JsonNode.Parse(body) is JsonObject pr)
        {
            string action = pr["action"]?.GetValue<string>() ?? "", name = (pr["name"]?.GetValue<string>() ?? "").Trim(), to = (pr["to"]?.GetValue<string>() ?? "").Trim();
            lock (_gate)
            {
                var all = _presets.Presets;
                if (!all.ContainsKey(name) && action != "create") return (404, new JsonObject { ["error"] = "unknown profile" });
                if (action is "create" or "copy" or "rename" && (to.Length is 0 or > 40 || all.ContainsKey(to)))
                    return (400, new JsonObject { ["error"] = to.Length == 0 ? "give it a name" : "this name already exists" });
                switch (action)
                {
                    case "use": _presets.Active = name; break;
                    case "create":
                        // Neutral: every stat is worth the same; the unticked item types stay unticked.
                        var fresh = new Preset { Neutral = true };
                        foreach (var offClass in _weights.Where(x => x.Value.Off).Select(x => x.Key)) fresh.Classes[offClass] = new ClassWeights { Off = true };
                        all[to] = fresh; _presets.Active = to; break;
                    case "copy":
                        all[to] = JsonSerializer.Deserialize<Preset>(JsonSerializer.Serialize(all[name]))!;
                        all[to].Classes = new(all[to].Classes, StringComparer.Ordinal);
                        _presets.Active = to; break;
                    case "rename":
                        all[to] = all[name]; all.Remove(name);
                        if (_presets.Active == name) _presets.Active = to; break;
                    case "delete":
                        if (all.Count == 1) return (400, new JsonObject { ["error"] = "keep at least one profile" });
                        all.Remove(name);
                        if (_presets.Active == name) _presets.Active = all.Keys.First(); break;
                    default: return (404, new JsonObject { ["error"] = "unknown action" });
                }
                SavePresets();
            }
            WriteFilter();   // the scored item types can differ between profiles
            return (200, PresetsJson());
        }
        if (method == "GET" && route == "/options") return (200, OptionsJson());
        if (method == "POST" && route == "/options" && JsonNode.Parse(body) is JsonObject options) return SetOptions(options);
        if (method == "GET" && route == "/characters")
            lock (_gate)
                return (200, new JsonObject
                {
                    ["characters"] = new JsonArray([.. _profiles.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase).Select(p => (JsonNode)new JsonObject
                    {
                        ["name"] = p.Key, ["read"] = p.Value.Read.ToString("yyyy-MM-dd HH:mm"),
                        ["scores"] = new JsonArray([.. p.Value.Scores.OrderBy(k => k.Key, StringComparer.Ordinal).Select(k => (JsonNode)new JsonObject
                        {
                            ["class"] = classes.TryGetValue(k.Key, out var ci) ? ci.Name : k.Key, ["worn"] = k.Value, ["threshold"] = k.Value + _choices.Margin,
                        })]),
                        ["items"] = new JsonArray([.. p.Value.Items.Select(v => (JsonNode)v)]),
                    })]),
                });
        if (method == "POST" && JsonNode.Parse(body) is JsonObject json && json["class"]?.GetValue<string>() is { } cls && classes.ContainsKey(cls))
        {
            bool rewrite = false;
            lock (_gate)
            {
                if (!_weights.TryGetValue(cls, out var w)) _weights[cls] = w = new ClassWeights();
                if (route == "/points" && json["key"]?.GetValue<string>() is { } key)
                {
                    if (json["points"] is JsonValue v && v.TryGetValue(out int p)) w.Points[key] = Math.Clamp(p, 0, 1000);
                    else w.Points.Remove(key);
                }
                else if (route == "/family" && json["family"]?.GetValue<string>() is { } fam)
                {
                    if (json["points"] is JsonValue v && v.TryGetValue(out int p)) w.Families[fam] = Math.Clamp(p, 0, 1000);
                    else w.Families.Remove(fam);
                    // Resetting a group resets its affixes too.
                    if (json["members"] is JsonValue m && m.TryGetValue(out bool clear) && clear && classes.TryGetValue(cls, out var ci))
                        foreach (var g in ci.Groups.Values.Where(g => FamilyOf(g).Id == fam)) w.Points.Remove(g.Key);
                }
                else if (route == "/enabled" && json["on"] is JsonValue on && on.TryGetValue(out bool isOn))
                {
                    w.Off = !isOn;
                    rewrite = true;
                }
                else if (route == "/threshold")
                    w.Threshold = json["threshold"] is JsonValue v && v.TryGetValue(out int t) ? Math.Clamp(t, 0, 5000) : null;
                else if (route == "/reset") _weights.Remove(cls);
                else return (404, new JsonObject { ["error"] = "not found" });
                if (_weights.TryGetValue(cls, out var left) && left.Empty) _weights.Remove(cls);
                SavePresets();
            }
            if (rewrite) WriteFilter();
            return (200, new JsonObject { ["ok"] = true });
        }
        return (404, new JsonObject { ["error"] = "not found" });
    }
}
