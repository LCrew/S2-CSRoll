using SwiftlyS2.Shared.Events;
using SwiftlyS2.Shared.GameEventDefinitions;
using SwiftlyS2.Shared.GameHooks;
using SwiftlyS2.Shared.Misc;
using SwiftlyS2.Shared.SchemaDefinitions;

using CSRoll.Core;

namespace CSRoll.Modifiers;

/// <summary>
/// Bug fix: this used to teleport to a random NavMesh position (or, failing that, a random T
/// OR CT spawn, whichever team) - reported live as breaking Wingman maps, where a teleport into the
/// wrong team's small spawn room is a serious, round-ending problem, not just a curiosity. Always
/// teleporting to a random spawn point belonging to the player's OWN team (CSRollUtils.GetSpawnLocation
/// with their actual Team) removes both the NavMesh dependency and the wrong-team-spawn risk entirely.
///
/// The upside: TeleportOnReload.HealAmount health on arrival.
/// </summary>
public sealed class GameModifierTeleportOnReload : GameModifierBase
{
    private Guid _reloadHookId;

    public GameModifierTeleportOnReload()
    {
        Name = "TeleportOnReload";
        Description = "Players are teleported to their spawn on reload, and healed";
        SupportsRandomRounds = true;
        SupportsPerPlayerRandomization = true;
        IncompatibleModifiers = [
            "TeleportOnHit",
        ];
    }

    public override IReadOnlyDictionary<string, string>? DynamicTextTokens => new Dictionary<string, string> { ["hp"] = $"{Runtime.Config.TeleportOnReload.HealAmount}" };

    protected override void OnEnabled()
    {
        _reloadHookId = Core.GameEvent.HookPost<EventWeaponReload>(OnPlayerReload);
    }

    protected override void OnDisabled()
    {
        Core.GameEvent.Unhook(_reloadHookId);
    }

    private HookResult OnPlayerReload(EventWeaponReload @event)
    {
        if (@event.UserIdPlayer is not { IsValid: true, IsAlive: true } player || !IsAssignedTo(player.Slot) ||
            player.Controller is not { IsValid: true } controller)
        {
            return HookResult.Continue;
        }

        if (CSRollUtils.GetSpawnLocation(Core, controller.Team) is { } position)
        {
            CSRollUtils.TeleportPlayer(Core, player, position);
            CSRollUtils.Heal(player, Runtime.Config.TeleportOnReload.HealAmount);
        }

        return HookResult.Continue;
    }
}

/// <summary>
/// Getting hit throws the player to a random place on the map (see MapSpots for how those are known), with
/// TeleportOnHit.ProtectionSeconds of no damage to get their bearings. Their own spawn is the fallback for
/// the first moments on a map, when no other place is known yet.
/// </summary>
public sealed class GameModifierTeleportOnHit : GameModifierBase
{
    private readonly Dictionary<int, float> _protectedUntil = [];
    private Guid _hurtHookId;

    public GameModifierTeleportOnHit()
    {
        Name = "TeleportOnHit";
        Description = "Getting hit teleports you to a random place on the map, with brief protection";
        SupportsRandomRounds = true;
        SupportsPerPlayerRandomization = true;
        IncompatibleModifiers = [
            "TeleportOnReload",
        ];
    }

    public override IReadOnlyDictionary<string, string>? DynamicTextTokens => new Dictionary<string, string> { ["safe"] = $"{Runtime.Config.TeleportOnHit.ProtectionSeconds:0.#}s" };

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
        _hurtHookId = Core.GameEvent.HookPost<EventPlayerHurt>(OnPlayerHurt);
        Core.GameHooks.Entities.TakeDamage.Pre += OnTakeDamage;
    }

    protected override void OnDisabled()
    {
        Core.GameEvent.Unhook(_hurtHookId);
        Core.GameHooks.Entities.TakeDamage.Pre -= OnTakeDamage;
        _protectedUntil.Clear();
    }

    protected override void OnSlotsRemoved(IReadOnlyCollection<int> slots)
    {
        foreach (var slot in slots)
        {
            _protectedUntil.Remove(slot);
        }
    }

    private bool IsProtected(int slot) =>
        _protectedUntil.TryGetValue(slot, out var until) && Core.Engine.GlobalVars.CurrentTime < until;

    private void OnTakeDamage(ref TakeDamageEntityPreContext ctx)
    {
        if (_protectedUntil.Count > 0 &&
            Core.PlayerManager.GetPlayerFromPawn(ctx.Params.Entity.As<CBasePlayerPawn>()) is { IsValid: true } victim && IsProtected(victim.Slot))
        {
            ctx.Params.Info.Damage = 0f;
        }
    }

    private HookResult OnPlayerHurt(EventPlayerHurt @event)
    {
        // One teleport per hit, not one per shotgun pellet: the rest land inside the protection.
        if (@event.UserIdPlayer is not { IsValid: true, IsAlive: true } player || !IsAssignedTo(player.Slot) || IsProtected(player.Slot) ||
            player.Controller is not { IsValid: true } controller)
        {
            return HookResult.Continue;
        }

        if ((Runtime.MapSpots.PickFor(player) ?? CSRollUtils.GetSpawnLocation(Core, controller.Team)) is { } position)
        {
            CSRollUtils.TeleportPlayer(Core, player, position);
            _protectedUntil[player.Slot] = Core.Engine.GlobalVars.CurrentTime + Runtime.Config.TeleportOnHit.ProtectionSeconds;
        }

        return HookResult.Continue;
    }

    private void OnClientDisconnected(IOnClientDisconnectedEvent @event) => _protectedUntil.Remove(@event.PlayerId);
}
