using SwiftlyS2.Shared.Events;
using SwiftlyS2.Shared.GameEventDefinitions;
using SwiftlyS2.Shared.Misc;
using SwiftlyS2.Shared.Players;
using SwiftlyS2.Shared.SchemaDefinitions;

using CSRoll.Core;

namespace CSRoll.Modifiers;

/// <summary>
/// There's no direct "missed shot" event in CS2, so a shot is inferred to have missed if the
/// attacker's hit counter hasn't grown by the next world update after EventWeaponFire.
/// </summary>
public abstract class GameModifierMissedShot : GameModifierBase
{
    private static readonly HashSet<CSWeaponType> CountableWeaponTypes =
    [
        CSWeaponType.WEAPONTYPE_KNIFE,
        CSWeaponType.WEAPONTYPE_PISTOL,
        CSWeaponType.WEAPONTYPE_SUBMACHINEGUN,
        CSWeaponType.WEAPONTYPE_RIFLE,
        CSWeaponType.WEAPONTYPE_SHOTGUN,
        CSWeaponType.WEAPONTYPE_SNIPER_RIFLE,
        CSWeaponType.WEAPONTYPE_MACHINEGUN,
        CSWeaponType.WEAPONTYPE_TASER,
    ];

    private readonly Dictionary<int, int> _cachedHitBullets = [];
    private Guid _hurtHookId;
    private Guid _fireHookId;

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
        _hurtHookId = Core.GameEvent.HookPre<EventPlayerHurt>(OnPlayerHurt);
        _fireHookId = Core.GameEvent.HookPre<EventWeaponFire>(OnWeaponFire);
    }

    protected override void OnDisabled()
    {
        Core.GameEvent.Unhook(_hurtHookId);
        Core.GameEvent.Unhook(_fireHookId);
        _cachedHitBullets.Clear();
    }

    protected abstract void OnMissedShot(IPlayer player);

    private HookResult OnPlayerHurt(EventPlayerHurt @event)
    {
        if (@event.AttackerPlayer is { IsValid: true } attacker && ShouldCountMissedShots(attacker))
        {
            _cachedHitBullets[attacker.Slot] = _cachedHitBullets.GetValueOrDefault(attacker.Slot) + 1;
        }

        return HookResult.Continue;
    }

    private HookResult OnWeaponFire(EventWeaponFire @event)
    {
        if (@event.UserIdPlayer is not { IsValid: true } player || !IsAssignedTo(player.Slot) || !ShouldCountMissedShots(player))
        {
            return HookResult.Continue;
        }

        var slot = player.Slot;
        var hitBulletsBeforeShot = _cachedHitBullets.GetValueOrDefault(slot);

        Core.Scheduler.NextWorldUpdate(() =>
        {
            var currentPlayer = Core.PlayerManager.GetPlayer(slot);
            if (currentPlayer is not { IsValid: true })
            {
                return;
            }

            if (_cachedHitBullets.GetValueOrDefault(slot) <= hitBulletsBeforeShot)
            {
                OnMissedShot(currentPlayer);
            }
        });

        return HookResult.Continue;
    }

    private static bool ShouldCountMissedShots(IPlayer player)
    {
        var weaponType = player.PlayerPawn?.WeaponServices?.ActiveWeapon.Value?.PlayerWeaponVData?.As<CCSWeaponBaseVData>().WeaponType;
        return weaponType is { } type && CountableWeaponTypes.Contains(type);
    }

    private void OnClientDisconnected(IOnClientDisconnectedEvent @event)
    {
        _cachedHitBullets.Remove(@event.PlayerId);
    }
}

/// <summary>A miss drops the weapon. The upside: a kill refills its magazine and gives some health back.</summary>
public sealed class GameModifierButterfingers : GameModifierMissedShot
{
    private Guid _deathHookId;

    public GameModifierButterfingers()
    {
        Name = "Butterfingers";
        Description = "Weapons are dropped on missed shots, but kills refill your magazine and heal you";
        SupportsRandomRounds = true;
        SupportsPerPlayerRandomization = true;
        IncompatibleModifiers = ["BoomerangBullets"];
    }

    public override IReadOnlyDictionary<string, string>? DynamicTextTokens => new Dictionary<string, string> { ["hp"] = $"{Runtime.Config.Butterfingers.KillHealth}" };

    protected override void OnEnabled()
    {
        base.OnEnabled();
        _deathHookId = Core.GameEvent.HookPost<EventPlayerDeath>(OnPlayerDeath);
    }

    protected override void OnDisabled()
    {
        Core.GameEvent.Unhook(_deathHookId);
        base.OnDisabled();
    }

    private HookResult OnPlayerDeath(EventPlayerDeath @event)
    {
        if (@event.AttackerPlayer is not { IsValid: true, IsAlive: true } killer || !IsAssignedTo(killer.Slot) ||
            @event.UserIdPlayer is not { IsValid: true } victim || !CSRollUtils.AreEnemies(killer, victim))
        {
            return HookResult.Continue;
        }

        CSRollUtils.Heal(killer, Runtime.Config.Butterfingers.KillHealth);

        if (killer.PlayerPawn?.WeaponServices?.ActiveWeapon.Value is { IsValid: true } weapon &&
            weapon.PlayerWeaponVData is { IsValid: true } vData && weapon.Clip1 >= 0 && weapon.Clip1 < vData.MaxClip1)
        {
            weapon.Clip1 = vData.MaxClip1;
            weapon.Clip1Updated();
        }

        return HookResult.Continue;
    }

    protected override void OnMissedShot(IPlayer player)
    {
        if (player.PlayerPawn?.WeaponServices is not { IsValid: true } weaponServices || weaponServices.ActiveWeapon.Value is not { IsValid: true } weapon)
        {
            return;
        }

        weaponServices.DropWeapon(weapon);
    }
}

/// <summary>
/// Bug fix: a missed shot deals the weapon's full listed damage to the shooter themselves - fine for
/// something like a pistol, but a single missed AWP/auto-sniper shot could one-shot the player
/// outright at the base 100 HP, reported as dying far too quickly to meaningfully play the modifier.
/// Config.BoomerangBullets.BonusHealth (default 250) is granted on activation and every spawn, restored to
/// normal on disable, giving enough of a buffer to survive a miss or two with a heavy weapon.
///
/// The upside: hits on enemies give back BoomerangBullets.HitHealShare of their damage as health.
/// </summary>
public sealed class GameModifierBoomerangBullets : GameModifierMissedShot
{
    private Guid _spawnHookId;
    private Guid _healHookId;

    public GameModifierBoomerangBullets()
    {
        Name = "BoomerangBullets";
        Description = "You take the damage from your missed shots, but hits heal you - extra health to compensate";
        SupportsRandomRounds = true;
        SupportsPerPlayerRandomization = true;
        IncompatibleModifiers = ["Butterfingers"];
    }

    public override IReadOnlyDictionary<string, string>? DynamicTextTokens => new Dictionary<string, string> { ["heal"] = $"{Runtime.Config.BoomerangBullets.HitHealShare * 100f:0}%" };

    protected override void OnEnabled()
    {
        base.OnEnabled();

        _spawnHookId = Core.GameEvent.HookPost<EventPlayerSpawn>(OnPlayerSpawn);
        _healHookId = Core.GameEvent.HookPost<EventPlayerHurt>(HealFromHit);

        foreach (var player in GetAssignedPlayers())
        {
            ApplyBonusHealth(player);
        }
    }

    protected override void OnDisabled()
    {
        Core.GameEvent.Unhook(_spawnHookId);
        Core.GameEvent.Unhook(_healHookId);

        Runtime.MaxHealth.RemoveAll(this);
        base.OnDisabled();
    }

    protected override void OnSlotsAdded(IReadOnlyCollection<int> slots)
    {
        foreach (var player in PlayersIn(slots).Where(p => p.IsAlive))
        {
            ApplyBonusHealth(player);
        }
    }

    protected override void OnSlotsRemoved(IReadOnlyCollection<int> slots)
    {
        foreach (var slot in slots)
        {
            Runtime.MaxHealth.Remove(this, slot);
        }
    }

    private HookResult OnPlayerSpawn(EventPlayerSpawn @event)
    {
        if (@event.UserIdPlayer is { IsValid: true } player && IsAssignedTo(player.Slot))
        {
            ApplyBonusHealth(player);
        }

        return HookResult.Continue;
    }

    private HookResult HealFromHit(EventPlayerHurt @event)
    {
        if (@event.AttackerPlayer is { IsValid: true } attacker && IsAssignedTo(attacker.Slot) &&
            @event.UserIdPlayer is { IsValid: true } victim && CSRollUtils.AreEnemies(attacker, victim))
        {
            CSRollUtils.Heal(attacker, (int)MathF.Round(@event.ActualDmgHealth * Runtime.Config.BoomerangBullets.HitHealShare));
        }

        return HookResult.Continue;
    }

    private void ApplyBonusHealth(IPlayer player) =>
        Runtime.MaxHealth.Apply(this, player, Runtime.Config.BoomerangBullets.BonusHealth);

    protected override void OnMissedShot(IPlayer player)
    {
        var weapon = player.PlayerPawn?.WeaponServices?.ActiveWeapon.Value;
        var vData = weapon?.PlayerWeaponVData?.As<CCSWeaponBaseVData>();
        if (vData is null || player.PlayerPawn is not { IsValid: true } pawn)
        {
            return;
        }

        // Bug fix: passing no inflictor/attacker meant this self-damage never actually applied
        // in testing - self-inflicted damage needs a valid attacker/inflictor entity reference.
        player.TakeDamage(vData.Damage, DamageTypes_t.DMG_GENERIC, pawn, pawn);
    }
}
