using SwiftlyS2.Shared;
using SwiftlyS2.Shared.Natives;
using SwiftlyS2.Shared.Players;
using SwiftlyS2.Shared.SchemaDefinitions;

namespace CSRoll.Core;

/// <summary>
/// Places on the current map that are safe to teleport a player to, for "random spot on the map".
///
/// SwiftlyS2 has no nav mesh API, and a random coordinate can be inside a wall, under the map or in an
/// area a Wingman map has closed off. So this remembers where players have actually stood on this map -
/// one spot per grid cell, noted twice a second. Until that covers enough of the map, the map's own
/// deathmatch spawns, which are spread all over it, fill in.
/// </summary>
public sealed class MapSpots(ISwiftlyCore core, Func<int, bool> canLeaveTheGround)
{
    private const float SampleIntervalSeconds = 0.5f;
    private const float CellSize = 128f;

    /// <summary>Below this many known spots, deathmatch spawns are added to the draw.</summary>
    private const int EnoughSpots = 60;

    /// <summary>A teleport should take the player somewhere else, not around the corner.</summary>
    private const float MinDistance = 700f;

    /// <summary>Two standing players' hulls don't touch at this distance.</summary>
    private const float ClearRadius = 64f;

    private readonly Dictionary<(int X, int Y, int Z), Vector> _spots = [];
    private float _lastSampleTime;

    public void Clear()
    {
        _spots.Clear();
        _lastSampleTime = 0f;
    }

    public void OnTick()
    {
        var now = core.Engine.GlobalVars.CurrentTime;
        if (now >= _lastSampleTime && now - _lastSampleTime < SampleIntervalSeconds)
        {
            return;
        }

        _lastSampleTime = now;

        foreach (var player in core.PlayerManager.GetAlive())
        {
            // Jetpack reaches roofs and ledges that someone teleported there couldn't get down from.
            if (canLeaveTheGround(player.Slot) || player.PlayerPawn is not { IsValid: true } pawn ||
                !IsStandingOnTheMap(pawn) || pawn.AbsOrigin is not { } origin)
            {
                continue;
            }

            _spots[((int)MathF.Floor(origin.X / CellSize), (int)MathF.Floor(origin.Y / CellSize), (int)MathF.Floor(origin.Z / CellSize))] = origin;
        }
    }

    /// <summary>
    /// Upright on the map itself: not noclipping, not on another player's head or a moving prop, and not
    /// crouched - a spot under something low would leave a standing player stuck in it.
    /// </summary>
    private static bool IsStandingOnTheMap(CCSPlayerPawn pawn) =>
        pawn.MoveType == MoveType_t.MOVETYPE_WALK &&
        (pawn.Flags & (uint)Flags_t.FL_ONGROUND) != 0 &&
        (pawn.Flags & (uint)Flags_t.FL_DUCKING) == 0 &&
        pawn.GroundEntity.EntityIndex == 0; // the world

    /// <summary>A random spot well away from this player and clear of everyone else, or null when none is known.</summary>
    public Vector? PickFor(IPlayer player)
    {
        if (player.PlayerPawn?.AbsOrigin is not { } from)
        {
            return null;
        }

        IEnumerable<Vector> spots = _spots.Values;
        if (_spots.Count < EnoughSpots && !IsWingman())
        {
            spots = spots.Concat(core.EntitySystem.GetAllEntitiesByDesignerName<CInfoDeathmatchSpawn>("info_deathmatch_spawn")
                .Where(s => s.IsValid && s.Enabled && s.AbsOrigin is not null)
                .Select(s => s.AbsOrigin!.Value));
        }

        var others = core.PlayerManager.GetAlive()
            .Where(p => p.Slot != player.Slot)
            .Select(p => p.PlayerPawn?.AbsOrigin)
            .OfType<Vector>()
            .ToList();

        var usable = spots
            .Where(s => DistanceSquared(s, from) >= MinDistance * MinDistance && others.All(o => DistanceSquared(s, o) >= ClearRadius * ClearRadius))
            .ToList();

        return usable.Count > 0 ? usable[Random.Shared.Next(usable.Count)] : null;
    }

    /// <summary>Wingman plays on part of the map, but the deathmatch spawns still cover all of it.</summary>
    private bool IsWingman() =>
        core.ConVar.FindAsString("game_type")?.ValueAsString == "0" && core.ConVar.FindAsString("game_mode")?.ValueAsString == "2";

    private static float DistanceSquared(Vector a, Vector b)
    {
        var (x, y, z) = (a.X - b.X, a.Y - b.Y, a.Z - b.Z);
        return (x * x) + (y * y) + (z * z);
    }
}
