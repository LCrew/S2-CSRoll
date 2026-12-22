using SwiftlyS2.Shared;
using SwiftlyS2.Shared.Players;

using CSRoll.Modifiers;

namespace CSRoll.Core;

/// <summary>
/// Max health set by modifiers, tracked per player so it can be put back in any order.
///
/// Each health modifier used to remember "the max health before me" on its own. That breaks as soon as
/// two of them overlap on one player, which Mimic and Butterfly Effect make routine: Juggernaut (300)
/// then Boomerang Bullets on top remembers 300 as the original, so when both are gone the player keeps
/// 300. Here the newest modifier's value applies, and the player's real max comes back with the last one.
/// </summary>
public sealed class MaxHealthOverrides(ISwiftlyCore core)
{
    private sealed class Entry
    {
        public required int Original { get; init; }
        public List<(GameModifierBase Owner, int Value)> Values { get; } = [];
    }

    private readonly Dictionary<int, Entry> _bySlot = [];

    /// <summary>Sets the player's max health to value and heals them to it.</summary>
    public void Apply(GameModifierBase owner, IPlayer player, int value)
    {
        if (player.PlayerPawn is not { IsValid: true } pawn)
        {
            return;
        }

        if (!_bySlot.TryGetValue(player.Slot, out var entry))
        {
            entry = new Entry { Original = pawn.MaxHealth };
            _bySlot[player.Slot] = entry;
        }

        entry.Values.RemoveAll(v => v.Owner == owner);
        entry.Values.Add((owner, value));

        pawn.MaxHealth = value;
        pawn.MaxHealthUpdated();
        pawn.Health = value;
        pawn.HealthUpdated();
    }

    /// <summary>
    /// Takes one modifier's value off a player. Someone who hadn't been hurt stays at full health - so
    /// swapping Small Players for something else doesn't leave them on 50 of 100. Otherwise health above
    /// the new max is trimmed, and never added.
    /// </summary>
    public void Remove(GameModifierBase owner, int slot)
    {
        if (!_bySlot.TryGetValue(slot, out var entry) || entry.Values.RemoveAll(v => v.Owner == owner) == 0)
        {
            return;
        }

        var max = entry.Values.Count > 0 ? entry.Values[^1].Value : entry.Original;
        if (entry.Values.Count == 0)
        {
            _bySlot.Remove(slot);
        }

        if (core.PlayerManager.GetPlayer(slot) is not { IsValid: true, PlayerPawn: { IsValid: true } pawn })
        {
            return;
        }

        var unhurt = pawn.Health >= pawn.MaxHealth;
        pawn.MaxHealth = max;
        pawn.MaxHealthUpdated();
        if (unhurt || pawn.Health > max)
        {
            pawn.Health = max;
            pawn.HealthUpdated();
        }
    }

    public void RemoveAll(GameModifierBase owner)
    {
        foreach (var slot in _bySlot.Keys.ToList())
        {
            Remove(owner, slot);
        }
    }

    /// <summary>The player left - drop their record without touching the pawn.</summary>
    public void Forget(int slot) => _bySlot.Remove(slot);
}
