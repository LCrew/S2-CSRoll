using System.Collections.Concurrent;

using SwiftlyS2.Shared.Events;
using SwiftlyS2.Shared.GameEventDefinitions;
using SwiftlyS2.Shared.Misc;
using SwiftlyS2.Shared.Players;

namespace CSRoll.Modifiers;

/// <summary>
/// Scales every player's model. SwiftlyS2's CBaseModelEntity.SetScale(float) handles the
/// entity-input/dirty-flag plumbing internally - no manual AcceptInput+deferred-frame hack needed here.
/// </summary>
public abstract class GameModifierScalePlayer : GameModifierBase
{
    private readonly ConcurrentDictionary<int, float> _cachedOriginalScale = new();
    private Guid _spawnHookId;

    protected abstract float GetScale();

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
            ApplyScale(player);
        }
    }

    protected override void OnDisabled()
    {
        Core.GameEvent.Unhook(_spawnHookId);

        foreach (var player in GetAssignedPlayers())
        {
            ResetScale(player);
        }
    }

    protected override void OnSlotsAdded(IReadOnlyCollection<int> slots)
    {
        foreach (var player in PlayersIn(slots).Where(p => p.IsAlive))
        {
            ApplyScale(player);
        }
    }

    protected override void OnSlotsRemoved(IReadOnlyCollection<int> slots)
    {
        foreach (var player in PlayersIn(slots))
        {
            ResetScale(player);
        }
    }

    private HookResult OnPlayerSpawn(EventPlayerSpawn @event)
    {
        if (@event.UserIdPlayer is { IsValid: true } player && IsAssignedTo(player.Slot))
        {
            ApplyScale(player);
        }

        return HookResult.Continue;
    }

    private void ApplyScale(IPlayer player)
    {
        if (player.PlayerPawn is not { IsValid: true } pawn)
        {
            return;
        }

        // Only the first time: the scale carries over a respawn, and by then it's the one set here.
        _cachedOriginalScale.TryAdd(player.Slot, pawn.CBodyComponent?.SceneNode?.Scale ?? 1.0f);
        pawn.SetScale(GetScale());
    }

    private void ResetScale(IPlayer player)
    {
        if (player.PlayerPawn is not { IsValid: true } pawn)
        {
            return;
        }

        var originalScale = _cachedOriginalScale.TryRemove(player.Slot, out var cached) ? cached : 1.0f;
        pawn.SetScale(originalScale);
    }

    private void OnClientDisconnected(IOnClientDisconnectedEvent @event)
    {
        // Bug fix vs. the CSS original: unconditional TryRemove, no inverted ContainsKey guard.
        _cachedOriginalScale.TryRemove(@event.PlayerId, out _);
    }
}

/// <summary>
/// Also sets max health to Config.SmallPlayers.MaxHealth (default 50, was previously untouched -
/// smaller hitbox with normal 100 HP was pure upside, no trade-off).
/// </summary>
public sealed class GameModifierSmallPlayers : GameModifierScalePlayer
{
    private Guid _healthSpawnHookId;

    public GameModifierSmallPlayers()
    {
        Name = "SmallPlayers";
        Description = "You are 2X smaller, with 50 HP";
        SupportsRandomRounds = true;
        SupportsPerPlayerRandomization = true;
    }

    protected override float GetScale() => 0.5f;

    public override IReadOnlyDictionary<string, string>? DynamicTextTokens => new Dictionary<string, string> { ["hp"] = $"{Runtime.Config.SmallPlayers.MaxHealth}" };

    protected override void OnEnabled()
    {
        base.OnEnabled();

        _healthSpawnHookId = Core.GameEvent.HookPost<EventPlayerSpawn>(OnPlayerSpawn);

        foreach (var player in GetAssignedPlayers())
        {
            ApplyMaxHealth(player);
        }
    }

    protected override void OnDisabled()
    {
        Core.GameEvent.Unhook(_healthSpawnHookId);

        Runtime.MaxHealth.RemoveAll(this);
        base.OnDisabled();
    }

    protected override void OnSlotsAdded(IReadOnlyCollection<int> slots)
    {
        base.OnSlotsAdded(slots);
        foreach (var player in PlayersIn(slots).Where(p => p.IsAlive))
        {
            ApplyMaxHealth(player);
        }
    }

    protected override void OnSlotsRemoved(IReadOnlyCollection<int> slots)
    {
        base.OnSlotsRemoved(slots);
        foreach (var slot in slots)
        {
            Runtime.MaxHealth.Remove(this, slot);
        }
    }

    private HookResult OnPlayerSpawn(EventPlayerSpawn @event)
    {
        if (@event.UserIdPlayer is { IsValid: true } player && IsAssignedTo(player.Slot))
        {
            ApplyMaxHealth(player);
        }

        return HookResult.Continue;
    }

    private void ApplyMaxHealth(IPlayer player) =>
        Runtime.MaxHealth.Apply(this, player, Runtime.Config.SmallPlayers.MaxHealth);
}
