using System.Collections.Concurrent;

using SwiftlyS2.Shared.Events;
using SwiftlyS2.Shared.GameEventDefinitions;
using SwiftlyS2.Shared.Misc;
using SwiftlyS2.Shared.Players;

using CSRoll.Core;

namespace CSRoll.Modifiers;

/// <summary>Sets every player's max health to a fixed or per-spawn-random value.</summary>
public abstract class GameModifierHealth : GameModifierBase
{
    private Guid _spawnHookId;

    /// <summary>The health each player was last given, for descriptions that show it.</summary>
    protected readonly ConcurrentDictionary<int, int> AppliedHealth = new();

    protected abstract int GetHealthValue();

    protected override void OnRegistered()
    {
        Core.Event.OnClientDisconnected += OnClientDisconnected;
    }

    protected override void OnUnregistered()
    {
        Core.Event.OnClientDisconnected -= OnClientDisconnected;
    }

    protected override void OnEnabled()
    {
        _spawnHookId = Core.GameEvent.HookPost<EventPlayerSpawn>(OnPlayerSpawn);

        foreach (var player in GetAssignedPlayers())
        {
            ApplyHealth(player);
        }
    }

    protected override void OnDisabled()
    {
        Core.GameEvent.Unhook(_spawnHookId);

        Runtime.MaxHealth.RemoveAll(this);
        AppliedHealth.Clear();
    }

    protected override void OnSlotsAdded(IReadOnlyCollection<int> slots)
    {
        foreach (var player in PlayersIn(slots).Where(p => p.IsAlive))
        {
            ApplyHealth(player);
        }
    }

    protected override void OnSlotsRemoved(IReadOnlyCollection<int> slots)
    {
        foreach (var slot in slots)
        {
            Runtime.MaxHealth.Remove(this, slot);
            AppliedHealth.TryRemove(slot, out _);
        }
    }

    private HookResult OnPlayerSpawn(EventPlayerSpawn @event)
    {
        if (@event.UserIdPlayer is { IsValid: true } player && IsAssignedTo(player.Slot))
        {
            ApplyHealth(player);
        }

        return HookResult.Continue;
    }

    private void ApplyHealth(IPlayer player)
    {
        var health = GetHealthValue();
        AppliedHealth[player.Slot] = health;
        Runtime.MaxHealth.Apply(this, player, health);
    }

    private void OnClientDisconnected(IOnClientDisconnectedEvent @event)
    {
        AppliedHealth.TryRemove(@event.PlayerId, out _);
    }
}

public sealed class GameModifierJuggernaut : GameModifierHealth
{
    public GameModifierJuggernaut()
    {
        Name = "Juggernaut";
        Description = "Max health is set to 300";
        SupportsRandomRounds = true;
        SupportsPerPlayerRandomization = true;
        IncompatibleModifiers = ["RandomHealth"];
    }

    protected override int GetHealthValue() => 300;
}

public sealed class GameModifierRandomHealth : GameModifierHealth
{
    public GameModifierRandomHealth()
    {
        Name = "RandomHealth";
        Description = "Health is set to a random number";
        SupportsRandomRounds = true;
        SupportsPerPlayerRandomization = true;
        IncompatibleModifiers = ["Juggernaut"];
    }

    private string RangeText => $"{Runtime.Config.RandomHealth.MinHealth}-{Runtime.Config.RandomHealth.MaxHealth}";

    public override IReadOnlyDictionary<string, string>? DynamicTextTokens => new Dictionary<string, string> { ["hp"] = RangeText };

    /// <summary>The health this player actually rolled, once they have one.</summary>
    public override IReadOnlyDictionary<string, string>? DynamicTextTokensFor(int slot) =>
        new Dictionary<string, string> { ["hp"] = AppliedHealth.TryGetValue(slot, out var health) ? $"{health}" : RangeText };

    // Random.Next(min, max) is exclusive of max - +1 so the configured MaxHealth is actually reachable.
    protected override int GetHealthValue() => Random.Shared.Next(Runtime.Config.RandomHealth.MinHealth, Runtime.Config.RandomHealth.MaxHealth + 1);
}
