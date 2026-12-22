using Microsoft.Extensions.Logging;

using CSRoll.Config;
using CSRoll.Modifiers;

namespace CSRoll.Core;

/// <summary>CS case rarity tiers, lowest to highest.</summary>
public enum ModifierTier
{
    MilSpec,
    Restricted,
    Classified,
    Covert,
    Gold,
}

/// <summary>Whether rolling a modifier helps the player, hurts them, or could go either way.</summary>
public enum ModifierKind
{
    Good,
    Mixed,
    Bad,
}

/// <summary>
/// Rarity tiers, CS case style. Every modifier has a built-in tier, which Rarity.Overrides in config
/// can move, and a kind - good, mixed or bad. A pick first chooses the kind by its weight, then a tier
/// by its weight among that kind's tiers, then a modifier inside it uniformly. The kind comes first
/// because most bad modifiers are Mil-Spec, the heaviest tier: on tier weights alone they were the
/// most common rolls of all.
/// </summary>
public static class ModifierRarity
{
    public static readonly ModifierTier[] Tiers = Enum.GetValues<ModifierTier>();

    private static readonly Dictionary<string, ModifierTier> DefaultTiers = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Wallhack"] = ModifierTier.Gold, ["ButterflyEffect"] = ModifierTier.Gold, ["Mimic"] = ModifierTier.Gold,
        ["ConditionalInvisibility"] = ModifierTier.Gold,

        ["Juggernaut"] = ModifierTier.Covert, ["Revive"] = ModifierTier.Covert, ["AtomicExplosions"] = ModifierTier.Covert,
        ["Jetpack"] = ModifierTier.Covert, ["KamikazeChickens"] = ModifierTier.Covert, ["SmokeImmunity"] = ModifierTier.Covert,
        ["Vanish"] = ModifierTier.Covert,

        ["Speedhack"] = ModifierTier.Classified, ["Flanker"] = ModifierTier.Classified, ["Recall"] = ModifierTier.Classified,
        ["NoRecoil"] = ModifierTier.Classified, ["InfiniteAmmo"] = ModifierTier.Classified, ["Vampire"] = ModifierTier.Classified,
        ["Saint"] = ModifierTier.Classified, ["MasterZeus"] = ModifierTier.Classified, ["ClusterGrenades"] = ModifierTier.Classified,
        ["SuicideBomber"] = ModifierTier.Classified, ["BunnyHop"] = ModifierTier.Classified, ["SmallPlayers"] = ModifierTier.Classified,

        ["MoreDamage"] = ModifierTier.Restricted, ["Regeneration"] = ModifierTier.Restricted, ["HardHead"] = ModifierTier.Restricted,
        ["SteelBody"] = ModifierTier.Restricted, ["PoisonousSmoke"] = ModifierTier.Restricted, ["WalkingGrenadier"] = ModifierTier.Restricted,
        ["DisarmingBullets"] = ModifierTier.Restricted, ["FlashingBullets"] = ModifierTier.Restricted, ["Bounty"] = ModifierTier.Restricted,
        ["HeavyBoots"] = ModifierTier.Restricted, ["SwapOnDeath"] = ModifierTier.Restricted, ["LongerFlashes"] = ModifierTier.Restricted,

        // Everything else - Drunk, SwapOnHit, TeleportOnReload, TeleportOnHit, OnePerReload, Butterfingers,
        // BoomerangBullets, IncreasedSpread, ChineseGrenades, PlantAnywhere, RandomHealth, RandomLoadout,
        // WeaponRoulette, HumanShield, and any ConVar .cfg modifier - is Mil-Spec.
    };

    public static readonly ModifierKind[] AllKinds = Enum.GetValues<ModifierKind>();

    /// <summary>Everything that isn't Mixed. Judged on what the roller gets out of it at the default config values.</summary>
    private static readonly Dictionary<string, ModifierKind> Kinds = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Wallhack"] = ModifierKind.Good, ["ButterflyEffect"] = ModifierKind.Good, ["Mimic"] = ModifierKind.Good,
        ["ConditionalInvisibility"] = ModifierKind.Good, ["Juggernaut"] = ModifierKind.Good, ["Revive"] = ModifierKind.Good,
        ["AtomicExplosions"] = ModifierKind.Good, ["Jetpack"] = ModifierKind.Good, ["KamikazeChickens"] = ModifierKind.Good,
        ["SmokeImmunity"] = ModifierKind.Good, ["Vanish"] = ModifierKind.Good, ["Speedhack"] = ModifierKind.Good,
        ["Flanker"] = ModifierKind.Good, ["Recall"] = ModifierKind.Good, ["NoRecoil"] = ModifierKind.Good,
        ["InfiniteAmmo"] = ModifierKind.Good, ["Vampire"] = ModifierKind.Good, ["Saint"] = ModifierKind.Good,
        ["MasterZeus"] = ModifierKind.Good, ["ClusterGrenades"] = ModifierKind.Good, ["SuicideBomber"] = ModifierKind.Good,
        ["BunnyHop"] = ModifierKind.Good, ["SmallPlayers"] = ModifierKind.Good, ["MoreDamage"] = ModifierKind.Good,
        ["Regeneration"] = ModifierKind.Good, ["HardHead"] = ModifierKind.Good, ["SteelBody"] = ModifierKind.Good,
        ["PoisonousSmoke"] = ModifierKind.Good, ["DisarmingBullets"] = ModifierKind.Good, ["FlashingBullets"] = ModifierKind.Good,
        ["Bounty"] = ModifierKind.Good, ["LongerFlashes"] = ModifierKind.Good,

        ["Drunk"] = ModifierKind.Bad, ["OnePerReload"] = ModifierKind.Bad, ["Butterfingers"] = ModifierKind.Bad,
        ["BoomerangBullets"] = ModifierKind.Bad, ["IncreasedSpread"] = ModifierKind.Bad, ["TeleportOnReload"] = ModifierKind.Bad,
        ["TeleportOnHit"] = ModifierKind.Bad, ["SwapOnHit"] = ModifierKind.Bad, ["HumanShield"] = ModifierKind.Bad,

        // Mixed: RandomHealth, RandomLoadout, WeaponRoulette, WalkingGrenadier, ChineseGrenades,
        // HeavyBoots, SwapOnDeath, PlantAnywhere, and any ConVar .cfg modifier.
    };

    /// <summary>The tier map and the config it was built from, swapped as one reference so a reader never pairs one config with another's map.</summary>
    private sealed record TierCache(RarityConfig Config, Dictionary<string, ModifierTier> Tiers);

    // Rebuilt whenever a config reload hands over a new RarityConfig object.
    private static TierCache? _cache;

    /// <summary>Set by the runtime, so a bad Overrides entry is reported rather than silently ignored.</summary>
    public static ILogger? Logger { get; set; }

    /// <summary>A modifier's tier before any override - what the admin panel's tier cycling returns to.</summary>
    public static ModifierTier BuiltInTier(string modifierName) =>
        DefaultTiers.TryGetValue(modifierName, out var tier) ? tier : ModifierTier.MilSpec;

    /// <summary>
    /// Drops the cached tier map. It's keyed on the RarityConfig object, which a config reload replaces -
    /// but the admin panel edits Overrides in place, which the cache can't see on its own.
    /// </summary>
    public static void Invalidate() => _cache = null;

    public static ModifierTier Resolve(GameModifierBase modifier, RarityConfig config) => Resolve(modifier.Name, config);

    public static ModifierTier Resolve(string modifierName, RarityConfig config) =>
        TiersFor(config).TryGetValue(modifierName, out var tier) ? tier : ModifierTier.MilSpec;

    /// <summary>A tier's configured weight - anything that isn't a usable positive number counts as 0, so it never rolls.</summary>
    public static float Weight(ModifierTier tier, RarityConfig config)
    {
        var weight = tier switch
        {
            ModifierTier.Restricted => config.Restricted,
            ModifierTier.Classified => config.Classified,
            ModifierTier.Covert => config.Covert,
            ModifierTier.Gold => config.Gold,
            _ => config.MilSpec,
        };

        return float.IsFinite(weight) && weight > 0f ? weight : 0f;
    }

    /// <summary>What rolling this modifier means for the player. A ConVar .cfg modifier, or anything else not listed, is Mixed.</summary>
    public static ModifierKind KindOf(string modifierName) =>
        Kinds.TryGetValue(modifierName, out var kind) ? kind : ModifierKind.Mixed;

    /// <summary>A kind's configured weight - anything that isn't a usable positive number counts as 0, so it never rolls.</summary>
    public static float Weight(ModifierKind kind, RarityConfig config)
    {
        var weight = kind switch
        {
            ModifierKind.Good => config.Good,
            ModifierKind.Bad => config.Bad,
            _ => config.Mixed,
        };

        return float.IsFinite(weight) && weight > 0f ? weight : 0f;
    }

    /// <summary>
    /// Each modifier's chance (0-1, same order as names) of being the next pick from this pool: a kind
    /// by weight, then a tier by weight, then uniformly - each step only among those with something to
    /// offer. With every kind at 0 only the tiers count; uniform when rarity is off or nothing that is
    /// present has any weight. PickWeighted and the admin panel both use this, so they can't disagree.
    /// </summary>
    public static double[] Chances(IReadOnlyList<string> names, RarityConfig config)
    {
        var chances = new double[names.Count];
        if (names.Count == 0)
        {
            return chances;
        }

        if (config.Enabled)
        {
            // A modifier in a tier weighing 0 can't roll, so it must not keep its kind in the draw either.
            var rollable = Enumerable.Range(0, names.Count)
                .Select(i => (Index: i, Kind: KindOf(names[i]), Tier: Resolve(names[i], config)))
                .Where(m => Weight(m.Tier, config) > 0f)
                .ToList();

            var useKinds = AllKinds.Any(kind => Weight(kind, config) > 0f);
            var kinds = rollable
                .GroupBy(m => useKinds ? m.Kind : ModifierKind.Mixed)
                .Select(g => (Weight: useKinds ? (double)Weight(g.Key, config) : 1.0, Tiers: g.GroupBy(m => m.Tier).ToList()))
                .Where(k => k.Weight > 0.0)
                .ToList();

            var kindTotal = kinds.Sum(k => k.Weight);
            foreach (var (kindWeight, tiers) in kinds)
            {
                var tierTotal = tiers.Sum(t => (double)Weight(t.Key, config));
                foreach (var tier in tiers)
                {
                    var each = kindWeight / kindTotal * Weight(tier.Key, config) / tierTotal / tier.Count();
                    foreach (var member in tier)
                    {
                        chances[member.Index] = each;
                    }
                }
            }

            if (kinds.Count > 0)
            {
                return chances;
            }
        }

        Array.Fill(chances, 1.0 / names.Count);
        return chances;
    }

    /// <summary>One pick from pool, weighted by Chances.</summary>
    public static GameModifierBase? PickWeighted(IReadOnlyList<GameModifierBase> pool, RarityConfig config, Random random)
    {
        if (pool.Count == 0)
        {
            return null;
        }

        var chances = Chances([.. pool.Select(m => m.Name)], config);
        var roll = random.NextDouble();
        GameModifierBase? chosen = null;
        for (var i = 0; i < pool.Count; i++)
        {
            if (chances[i] <= 0.0)
            {
                continue;
            }

            // Assigned before the check, so float rounding at the very top of the range still lands on
            // the last modifier that can roll instead of nothing.
            chosen = pool[i];
            if (roll < chances[i])
            {
                break;
            }

            roll -= chances[i];
        }

        return chosen;
    }

    public static string Label(ModifierTier tier) => tier switch
    {
        ModifierTier.MilSpec => "Mil-Spec",
        ModifierTier.Gold => "★ Gold",
        _ => tier.ToString(),
    };

    /// <summary>The tier's colour, as CS shows it on case items.</summary>
    public static string Hex(ModifierTier tier) => tier switch
    {
        ModifierTier.Restricted => "#8847ff",
        ModifierTier.Classified => "#d32ce6",
        ModifierTier.Covert => "#eb4b4b",
        ModifierTier.Gold => "#e4ae39",
        _ => "#4b69ff",
    };

    /// <summary>The closest of SwiftlyS2's fixed chat colours.</summary>
    public static string ChatToken(ModifierTier tier) => tier switch
    {
        ModifierTier.Restricted => "[purple]",
        ModifierTier.Classified => "[magenta]",
        ModifierTier.Covert => "[red]",
        ModifierTier.Gold => "[gold]",
        _ => "[blue]",
    };

    /// <summary>The tier's key in the HUD stylesheet's rar-* classes.</summary>
    public static string CssKey(ModifierTier tier) => tier.ToString().ToLowerInvariant();

    public static bool TryParse(string? text, out ModifierTier tier)
    {
        var key = text?.Replace("-", "").Replace(" ", "").Trim();
        return Enum.TryParse(key, ignoreCase: true, out tier) && Enum.IsDefined(tier);
    }

    private static Dictionary<string, ModifierTier> TiersFor(RarityConfig config)
    {
        if (_cache is { } cache && ReferenceEquals(config, cache.Config))
        {
            return cache.Tiers;
        }

        var tiers = new Dictionary<string, ModifierTier>(DefaultTiers, StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in config.Overrides ?? [])
        {
            if (TryParse(value, out var tier))
            {
                tiers[name] = tier;
            }
            else
            {
                Logger?.LogWarning("[CSRoll] Rarity.Overrides: \"{Tier}\" for {Modifier} isn't a tier - use MilSpec, Restricted, Classified, Covert or Gold.", value, name);
            }
        }

        _cache = new TierCache(config, tiers);
        return tiers;
    }
}
