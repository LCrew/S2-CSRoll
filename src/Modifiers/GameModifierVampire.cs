using SwiftlyS2.Shared.GameEventDefinitions;
using SwiftlyS2.Shared.Misc;
using SwiftlyS2.Shared.Players;

using CSRoll.Core;

namespace CSRoll.Modifiers;

/// <summary>Attacker heals for the damage they deal.</summary>
public sealed class GameModifierVampire : GameModifierBase
{
    private Guid _hurtHookId;

    public GameModifierVampire()
    {
        Name = "Vampire";
        Description = "You steal the damage you deal";
        SupportsRandomRounds = true;
        SupportsPerPlayerRandomization = true;
    }

    protected override void OnEnabled()
    {
        _hurtHookId = Core.GameEvent.HookPost<EventPlayerHurt>(OnPlayerHurt);
    }

    protected override void OnDisabled()
    {
        Core.GameEvent.Unhook(_hurtHookId);

        TrimStolenHealth(GetAliveAssignedPlayers());
    }

    protected override void OnSlotsRemoved(IReadOnlyCollection<int> slots) => TrimStolenHealth(PlayersIn(slots));

    /// <summary>
    /// Stolen health above the player's CURRENT max (whatever Juggernaut or another modifier set it to)
    /// goes with the modifier. Only trimmed: setting health to the max, as this used to, was a free full
    /// heal every time Mimic or Butterfly Effect took Vampire off someone mid-round.
    /// </summary>
    private static void TrimStolenHealth(IEnumerable<IPlayer> players)
    {
        foreach (var player in players)
        {
            if (player.PlayerPawn is { IsValid: true } pawn && pawn.Health > pawn.MaxHealth)
            {
                pawn.Health = pawn.MaxHealth;
                pawn.HealthUpdated();
            }
        }
    }

    private HookResult OnPlayerHurt(EventPlayerHurt @event)
    {
        var attacker = @event.AttackerPlayer;
        var damaged = @event.UserIdPlayer;

        if (attacker is not { IsValid: true } || damaged is not { IsValid: true, IsAlive: true } || !IsAssignedTo(attacker.Slot))
        {
            return HookResult.Continue;
        }

        // Bug fix: self-hit check used to compare SteamID (bot SteamID is fixed at 0, misreading
        // bot-vs-different-bot hits as self-hits), and Controller used to be dereferenced (.Team)
        // with no null-check.
        if (CSRollUtils.IsSamePlayer(attacker, damaged) ||
            attacker.Controller is not { IsValid: true } attackerController ||
            damaged.Controller is not { IsValid: true } damagedController ||
            attackerController.Team == damagedController.Team)
        {
            return HookResult.Continue;
        }

        if (attacker.PlayerPawn is not { IsValid: true } attackerPawn)
        {
            return HookResult.Continue;
        }

        // If the target was over-killed (health went negative), don't heal the excess overkill damage.
        var damagedHealth = damaged.PlayerPawn?.Health ?? 0;
        var increaseHealth = damagedHealth < 0 ? @event.ActualDmgHealth + damagedHealth : @event.ActualDmgHealth;

        attackerPawn.Health += increaseHealth;
        attackerPawn.HealthUpdated();

        return HookResult.Continue;
    }
}
