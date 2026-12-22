using Microsoft.Extensions.Logging;

using SwiftlyS2.Shared.Players;

using CSRoll.Config;
using CSRoll.Modifiers;

namespace CSRoll.Core;

/// <summary>
/// What happens around a roll landing: bad-luck protection, the Gold announcement, the per-match reroll,
/// and telling a victim what their killer was running.
/// </summary>
public sealed partial class ModifierRuntime
{
    /// <summary>How many rolls in a row landed without a good modifier, and without a Gold one.</summary>
    private sealed class Luck
    {
        public int WithoutGood { get; set; }
        public int WithoutGold { get; set; }
    }

    /// <summary>What a player's roll gave them this round, and when it landed - what !reroll swaps out.</summary>
    private sealed record LandedRoll(List<GameModifierBase> Modifiers, float LandedAt);

    // Both keyed by SessionId, like the repeat cooldown: slots get reused, and bots share SteamID 0.
    private readonly Dictionary<ulong, Luck> _luck = [];
    private readonly Dictionary<ulong, int> _rerollsUsed = [];

    /// <summary>The shared roll's own streak, for RollMode "Game".</summary>
    private readonly Luck _gameLuck = new();

    private readonly Dictionary<int, LandedRoll> _landedRolls = [];

    /// <summary>Slots whose reel is still turning.</summary>
    private readonly HashSet<int> _spinningSlots = [];

    /// <summary>Teams whose Gold was already announced this round - in RollMode "Team" every member lands the same one.</summary>
    private readonly HashSet<Team> _goldAnnouncedForTeam = [];

    private Luck LuckOf(IPlayer player)
    {
        if (!_luck.TryGetValue(player.SessionId, out var luck))
        {
            luck = new Luck();
            _luck[player.SessionId] = luck;
        }

        return luck;
    }

    /// <summary>A new match: everyone gets their rerolls back. Luck streaks carry on.</summary>
    public void ResetMatchState() => _rerollsUsed.Clear();

    private void ForgetSession(ulong sessionId)
    {
        _luck.Remove(sessionId);
        _rerollsUsed.Remove(sessionId);
    }

    /// <summary>
    /// The pool a roll's first pick comes from: only Gold when a Gold is due, only good modifiers when a
    /// good one is due, otherwise all of it. Something that can't roll under the current weights isn't
    /// forced in here either, and when nothing suitable is left (all on cooldown) the pick is a normal one.
    /// </summary>
    private List<GameModifierBase> GuaranteedPool(List<GameModifierBase> pool, IReadOnlyCollection<Luck> luck)
    {
        if (!Config.Rarity.Enabled || luck.Count == 0)
        {
            return pool;
        }

        var goldDue = Config.LuckProtection.GoldAfterRolls > 0 && luck.Any(l => l.WithoutGold >= Config.LuckProtection.GoldAfterRolls);
        var goodDue = Config.LuckProtection.GoodAfterRolls > 0 && luck.Any(l => l.WithoutGood >= Config.LuckProtection.GoodAfterRolls);
        if (!goldDue && !goodDue)
        {
            return pool;
        }

        var chances = ModifierRarity.Chances([.. pool.Select(m => m.Name)], Config.Rarity);
        var rollable = pool.Where((_, i) => chances[i] > 0.0).ToList();

        if (goldDue && rollable.Where(IsGold).ToList() is { Count: > 0 } gold)
        {
            return gold;
        }

        return goodDue && rollable.Where(IsGood).ToList() is { Count: > 0 } good ? good : pool;
    }

    private bool IsGold(GameModifierBase modifier) => ModifierRarity.Resolve(modifier, Config.Rarity) == ModifierTier.Gold;

    private static bool IsGood(GameModifierBase modifier) => ModifierRarity.KindOf(modifier.Name) == ModifierKind.Good;

    /// <summary>Counts a landed roll towards the streaks. A reroll can end one, but never adds to it.</summary>
    private void RecordLuck(Luck luck, IReadOnlyCollection<GameModifierBase> landed, bool isReroll)
    {
        luck.WithoutGood = landed.Any(IsGood) ? 0 : luck.WithoutGood + (isReroll ? 0 : 1);
        luck.WithoutGold = landed.Any(IsGold) ? 0 : luck.WithoutGold + (isReroll ? 0 : 1);
    }

    /// <summary>One player's roll landed and is in effect.</summary>
    private void OnRollLanded(IPlayer player, List<GameModifierBase> landed, bool isReroll)
    {
        _landedRolls[player.Slot] = new LandedRoll(landed, _core.Engine.GlobalVars.CurrentTime);
        RecordLuck(LuckOf(player), landed, isReroll);

        // Bots roll too, but nobody needs to hear about it.
        if (player.IsFakeClient || player.Controller is not { IsValid: true } controller)
        {
            return;
        }

        if (RollMode != ModifierRollMode.Team)
        {
            AnnounceGold(controller.PlayerName, landed);
        }
        else if (landed.Any(IsGold) && _goldAnnouncedForTeam.Add(controller.Team))
        {
            AnnounceGold(controller.Team == Team.T ? "The Terrorists" : "The Counter-Terrorists", landed);
        }

        if (!landed.Any(IsGood) && RerollsLeft(player) is var left and > 0)
        {
            var window = Config.Reroll.WindowSeconds > 0f ? $" in the next {Config.Reroll.WindowSeconds:0}s" : "";
            CSRollUtils.PrintTitleToChatColored(_core, player, $"Don't like it? Type [gold]!reroll[default]{window} ({left} left this match).");
        }
    }

    /// <summary>The server-wide "someone landed a Gold" moment.</summary>
    private void AnnounceGold(string who, IReadOnlyCollection<GameModifierBase> landed)
    {
        if (!Config.Rarity.Enabled || !Config.GoldEvent.Enabled)
        {
            return;
        }

        var gold = landed.Where(IsGold).Select(m => CSRollUtils.GetModifierDisplayName(_core, m)).ToList();
        if (gold.Count == 0)
        {
            return;
        }

        CSRollUtils.PrintTitleToChatAllColored(_core, $"[gold]★ GOLD![default] {who} landed [gold]{string.Join(", ", gold)}[default]!");
        CSRollUtils.PlaySoundToAll(Config.GoldEvent.SoundEventName, Config.GoldEvent.SoundVolume);
    }

    /// <summary>How many rerolls this player still has this match - 0 whenever rerolling isn't on offer at all.</summary>
    private int RerollsLeft(IPlayer player) =>
        RandomRoundsEnabled && RollMode == ModifierRollMode.Player
            ? Math.Max(0, Config.Reroll.PerMatch - _rerollsUsed.GetValueOrDefault(player.SessionId))
            : 0;

    /// <summary>
    /// !reroll - swaps what the player rolled this round for a fresh roll with the normal odds, so it can
    /// also land on something worse. The old modifiers go when the reel starts and the new ones arrive when
    /// it lands. Returns the chat reply, or null when the reel starting is reply enough.
    /// </summary>
    public string? Reroll(IPlayer player)
    {
        if (!RandomRoundsEnabled || Config.Reroll.PerMatch <= 0)
        {
            return "Rerolls are off.";
        }

        if (RollMode != ModifierRollMode.Player)
        {
            return "Rerolls only work when every player has their own roll.";
        }

        if (RerollsLeft(player) == 0)
        {
            return "You have no rerolls left this match.";
        }

        var slot = player.Slot;
        if (_spinningSlots.Contains(slot) || _pendingModifiersByPlayerSlot?.ContainsKey(slot) == true)
        {
            return "Wait for your roll to land first.";
        }

        if (!player.IsAlive)
        {
            return "You can only reroll while you're alive.";
        }

        var current = _landedRolls.TryGetValue(slot, out var roll) ? roll.Modifiers.Where(m => m.AssignedSlots.Contains(slot)).ToList() : [];
        if (roll is null || current.Count == 0)
        {
            return "You have nothing to reroll right now.";
        }

        if (Config.Reroll.WindowSeconds > 0f && _core.Engine.GlobalVars.CurrentTime - roll.LandedAt > Config.Reroll.WindowSeconds)
        {
            return $"Too late - you can only reroll in the first {Config.Reroll.WindowSeconds:0}s after your roll lands.";
        }

        // Compatible with what stays on them (an admin's !memodifier); their own roll is on its way out.
        var staying = GetModifiersForSlot(slot).Except(current).ToList();
        var pool = EligibleForPlayer(_registeredModifiers.Where(m => m.SupportsPerPlayerRandomization), player)
            .Where(m => !current.Contains(m) && !staying.Contains(m) && !staying.Any(s => s.CheckIfIncompatible(m) || m.CheckIfIncompatible(s)))
            .ToList();

        var picked = PickCompatibleRandomModifiers(pool, current.Count, Random.Shared);
        if (picked.Count == 0)
        {
            return "There's nothing else to roll right now - your reroll is still yours.";
        }

        _rerollsUsed[player.SessionId] = _rerollsUsed.GetValueOrDefault(player.SessionId) + 1;
        _landedRolls.Remove(slot);

        foreach (var modifier in current)
        {
            RevokeModifierFromSlot(modifier, slot);
        }

        foreach (var modifier in picked)
        {
            _lastRoundAssignedPerPlayer[(player.SessionId, modifier.Name)] = _roundNumber;
        }

        _core.Logger.LogInformation("[CSRoll] REROLLED slot {Slot}: {Old} -> {New}", slot, string.Join(", ", current.Select(LogName)), string.Join(", ", picked.Select(LogName)));

        RevealForPlayer(slot, picked, commitOnReveal: true, isReroll: true);
        return null;
    }

    /// <summary>
    /// "Killed by X (Juggernaut)" - tells a victim what they were up against. Only modifiers that belong to
    /// the killer: in RollMode "Game" everyone has the same ones, so there's nothing to tell.
    /// </summary>
    public void TellVictimAboutKiller(IPlayer victim, IPlayer killer)
    {
        if (!Config.ShowKillerModifiers || victim.IsFakeClient || victim.Slot == killer.Slot || killer.Controller is not { IsValid: true } controller)
        {
            return;
        }

        var modifiers = _activeModifiers.Where(m => m.AssignedSlots.Contains(killer.Slot)).ToList();
        if (modifiers.Count > 0)
        {
            CSRollUtils.PrintTitleToChatColored(_core, victim, $"Killed by [gold]{controller.PlayerName}[default] ({string.Join(", ", modifiers.Select(ColouredName))})");
        }
    }

    /// <summary>A modifier's name in its tier's chat colour, or plain when rarity is off.</summary>
    private string ColouredName(GameModifierBase modifier)
    {
        var name = CSRollUtils.GetModifierDisplayName(_core, modifier);
        return Config.Rarity.Enabled ? $"{ModifierRarity.ChatToken(ModifierRarity.Resolve(modifier, Config.Rarity))}{name}[default]" : name;
    }
}
