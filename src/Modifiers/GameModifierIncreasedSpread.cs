using SwiftlyS2.Shared.Players;
using SwiftlyS2.Shared.SchemaDefinitions;

using CSRoll.Core;

namespace CSRoll.Modifiers;

/// <summary>
/// Bug fix: this used to be resources/ConVarModifiers/IncreasedSpread.cfg, driving
/// weapon_accuracy_forcespread - a server-wide cvar, so it made everyone's bullets go wide instead
/// of just whoever rolled it. Rewritten per-player: CCSWeaponBase.AccuracyPenalty (a per-weapon-
/// instance schema field, not a cvar) is forced up every tick for the assigned player's currently
/// held weapon, then reset back to 0 on disable so it doesn't linger.
///
/// The upside: every bullet that does hit deals IncreasedSpread.DamageMultiplier more, so it's strong up close.
/// </summary>
public sealed class GameModifierIncreasedSpread : GameModifierDamageMultiplier
{
    public GameModifierIncreasedSpread()
    {
        Name = "IncreasedSpread";
        Description = "Your bullets go where they want now, but hit harder";
        SupportsRandomRounds = true;
        SupportsPerPlayerRandomization = true;
        IncompatibleModifiers = ["NoRecoil"];
    }

    public override IReadOnlyDictionary<string, string>? DynamicTextTokens => new Dictionary<string, string> { ["dmg"] = $"{(Runtime.Config.IncreasedSpread.DamageMultiplier - 1f) * 100f:0}%" };

    protected override float GetDamageMultiplier() => Runtime.Config.IncreasedSpread.DamageMultiplier;

    protected override bool BulletsOnly => true;

    protected override void OnEnabled()
    {
        base.OnEnabled();
        Core.Event.OnTick += ApplyToAllPlayers;
    }

    protected override void OnDisabled()
    {
        Core.Event.OnTick -= ApplyToAllPlayers;
        base.OnDisabled();

        ResetPenalty(GetAssignedPlayers());
    }

    protected override void OnSlotsRemoved(IReadOnlyCollection<int> slots) => ResetPenalty(PlayersIn(slots));

    private static void ResetPenalty(IEnumerable<IPlayer> players)
    {
        foreach (var player in players)
        {
            if (player.PlayerPawn?.WeaponServices?.ActiveWeapon.Value is { IsValid: true } weapon)
            {
                var csWeapon = weapon.As<CCSWeaponBase>();
                csWeapon.AccuracyPenalty = 0f;
                csWeapon.AccuracyPenaltyUpdated();
            }
        }
    }

    private void ApplyToAllPlayers()
    {
        var penalty = Runtime.Config.IncreasedSpread.Inaccuracy;
        foreach (var player in GetAliveAssignedPlayers())
        {
            if (player.PlayerPawn?.WeaponServices?.ActiveWeapon.Value is { IsValid: true } weapon)
            {
                var csWeapon = weapon.As<CCSWeaponBase>();
                csWeapon.AccuracyPenalty = penalty;
                csWeapon.AccuracyPenaltyUpdated();
            }
        }
    }
}
