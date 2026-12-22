using Microsoft.Extensions.Logging;

using SwiftlyS2.Shared.EntitySystem;
using SwiftlyS2.Shared.Events;
using SwiftlyS2.Shared.Misc;
using SwiftlyS2.Shared.Natives;
using SwiftlyS2.Shared.Players;
using SwiftlyS2.Shared.SchemaDefinitions;

using CSRoll.Core;

namespace CSRoll.Modifiers;

/// <summary>
/// Wallhack. Two independent mechanisms, each behind its own config switch, both on by default:
///
/// 1. Glow props (Xray.GlowProps) - the through-wall outlines: a glowing duplicate of each player's
///    model, bone-merged to them and transmitted only to holders. CS2 has no per-viewer glow on a real
///    pawn, so a separate prop with its own transmit state is what keeps the outline private.
/// 2. Radar spotting (Xray.RadarSpotting) - everyone is continuously marked as spotted for the holder
///    alone, through the per-viewer bitmask in CCSPlayerPawn.EntitySpottedState.SpottedByMask.
///
/// Rules the glow half paid for in server crashes - keep to them:
/// - Never call the parent GlowUpdated(). Only the per-field notifiers (GlowTypeUpdated, ...). The parent
///   one corrupted the networked state, and whichever engine call came next took the server down.
/// - Give the prop its model and origin as spawn keyvalues. Spawned bare and SetModel'd afterwards it has
///   no render bounds, and crashed on the first Teleport.
/// - Check CSRollUtils.IsUsableHandle on schema subobjects, not IsValid: an unresolved field still reports
///   IsValid with an all-ones address.
/// - Remember props by entity index and re-check the designer name on every use. The engine deletes props on
///   its own and reuses indices, and despawning a stranger's entity is an instant crash.
///
/// Interaction with invisibility: every holder is also granted into CSRollUtils' shared x-ray registry,
/// which GameModifierInvisibleBase reads to exempt those viewers from its own transmit block - so a
/// Wallhack holder sees players hidden by ConditionalInvisibility/Vanish too.
/// </summary>
public abstract class GameModifierXrayBase : GameModifierBase
{
    // Alpha given explicitly - a glow colour with zero alpha draws nothing.
    private static readonly Color TerroristGlowColor = new(255, 165, 0, 255);
    private static readonly Color CounterTerroristGlowColor = new(135, 206, 235, 255);
    /// <summary>Alpha 1: the duplicate itself is meant to be invisible, so that only its outline draws.</summary>
    private static readonly Color GlowPropRenderColor = new(255, 255, 255, 1);

    /// <summary>CGlowProperty.GlowType value for a through-wall outline.</summary>
    private const int GlowTypeOutline = 3;

    /// <summary>How far the outline stays visible, in world units. Comfortably past the length of any competitive map sightline.</summary>
    private const int GlowRangeUnits = 5000;

    /// <summary>The only classname this modifier ever creates - checked before anything is despawned, since CS2 recycles entity indices aggressively.</summary>
    private const string GlowChainPropDesignerName = "prop_dynamic";

    protected readonly HashSet<int> CachedXrayEnabledSlots = [];

    /// <summary>Target slot -> that target's visible glow prop entity index.</summary>
    private readonly Dictionary<int, uint> _glowPropEntityIndex = [];

    /// <summary>
    /// Target slot -> the invisible relay prop that bone-merges to the real pawn, with the glow prop
    /// bone-merged to it in turn. The merge (the FollowEntity input) is what makes the outline copy the
    /// player's animation; moving a prop along with Teleport left it standing in its spawn pose.
    /// </summary>
    private readonly Dictionary<int, uint> _relayEntityIndex = [];

    /// <summary>Slots whose prop build failed, so the per-tick loop does not retry it 64 times a second forever.</summary>
    private readonly HashSet<int> _glowPropBuildFailed = [];

    protected override void OnRegistered()
    {
        Core.Event.OnClientConnected += OnClientConnected;
        Core.Event.OnClientDisconnected += OnClientDisconnected;
    }

    protected override void OnUnregistered()
    {
        Core.Event.OnClientConnected -= OnClientConnected;
        Core.Event.OnClientDisconnected -= OnClientDisconnected;
    }

    protected override void OnEnabled()
    {
        Core.Event.OnTick += OnTick;
        SetupXray();
    }

    protected override void OnDisabled()
    {
        Core.Event.OnTick -= OnTick;

        ClearRadarSpotting(CachedXrayEnabledSlots);

        foreach (var slot in _glowPropEntityIndex.Keys.ToList())
        {
            RemoveXrayFromSlot(slot);
        }

        _glowPropBuildFailed.Clear();

        foreach (var slot in CachedXrayEnabledSlots)
        {
            CSRollUtils.RevokeXrayVision(slot);
        }

        CachedXrayEnabledSlots.Clear();
    }

    /// <summary>Determines which currently-connected players are granted x-ray vision. Evaluated once per activation (a re-roll happens naturally via random-rounds' disable/re-enable cycle).</summary>
    protected virtual void SetupXray()
    {
        foreach (var player in Core.PlayerManager.GetAllValidPlayers())
        {
            if (CheckEnableXray(player))
            {
                CachedXrayEnabledSlots.Add(player.Slot);
                CSRollUtils.GrantXrayVision(player.Slot);
            }
        }
    }

    protected virtual bool CheckEnableXray(IPlayer viewer) => false;

    /// <summary>
    /// Grants x-ray to players scoped onto an ALREADY-ACTIVE Wallhack.
    ///
    /// Bug fix: SetupXray runs from OnEnabled, which by design does not re-run when a second player
    /// is added to a live modifier (see GameModifierBase.OnSlotsAdded). So the first player to roll
    /// Wallhack got it and the second got nothing at all - no outlines, no radar - because their
    /// slot never reached CachedXrayEnabledSlots. Reachable any time two players roll it in the same
    /// round, and also every time Mimic or ButterflyEffect hands it to someone.
    /// </summary>
    protected override void OnSlotsAdded(IReadOnlyCollection<int> slots)
    {
        foreach (var slot in slots)
        {
            if (Core.PlayerManager.GetPlayer(slot) is { IsValid: true } viewer && CheckEnableXray(viewer))
            {
                CachedXrayEnabledSlots.Add(slot);
                CSRollUtils.GrantXrayVision(slot);
            }
        }
    }

    /// <summary>
    /// Revokes x-ray from a player un-scoped off a still-active Wallhack - the mirror of
    /// OnSlotsAdded, and reachable whenever Mimic steals it away or ButterflyEffect re-rolls it.
    ///
    /// Without this they kept seeing through walls for the rest of the round: OnDisabled is what
    /// clears CachedXrayEnabledSlots, and it only runs when the LAST owner loses the modifier.
    /// </summary>
    protected override void OnSlotsRemoved(IReadOnlyCollection<int> slots)
    {
        ClearRadarSpotting(slots);

        foreach (var slot in slots)
        {
            if (CachedXrayEnabledSlots.Remove(slot))
            {
                CSRollUtils.RevokeXrayVision(slot);
            }
        }
    }

    private void OnTick()
    {
        if (CachedXrayEnabledSlots.Count == 0)
        {
            return;
        }

        RefreshRadarSpotting();
        RefreshGlowProps();
    }

    // ---------------------------------------------------------------------------------------
    // Radar spotting
    // ---------------------------------------------------------------------------------------

    /// <summary>
    /// Marks every other alive player as spotted for the x-ray holders only, so they hold everyone
    /// on the radar through walls.
    ///
    /// Re-asserted every tick rather than set once: the engine recomputes real visibility each frame
    /// and clears bits it does not agree with. The already-set check keeps this to a network update
    /// only on the frames the engine actually cleared the bit.
    /// </summary>
    private void RefreshRadarSpotting()
    {
        if (!Runtime.Config.Xray.RadarSpotting)
        {
            return;
        }

        foreach (var target in Core.PlayerManager.GetAlive())
        {
            if (target.PlayerPawn is not { } pawn || !CSRollUtils.IsUsableHandle(pawn))
            {
                continue;
            }

            var changed = false;
            foreach (var viewerSlot in CachedXrayEnabledSlots)
            {
                if (viewerSlot != target.Slot)
                {
                    changed |= SetSpottedBit(pawn, viewerSlot, spotted: true);
                }
            }

            if (changed)
            {
                pawn.EntitySpottedState.SpottedByMaskUpdated();
            }
        }
    }

    /// <summary>Takes back every bit this modifier set, so a holder losing x-ray stops seeing the radar contacts immediately.</summary>
    private void ClearRadarSpotting(IReadOnlyCollection<int> viewerSlots)
    {
        foreach (var target in Core.PlayerManager.GetAllValidPlayers())
        {
            if (target.PlayerPawn is not { } pawn || !CSRollUtils.IsUsableHandle(pawn))
            {
                continue;
            }

            var changed = false;
            foreach (var viewerSlot in viewerSlots)
            {
                changed |= SetSpottedBit(pawn, viewerSlot, spotted: false);
            }

            if (changed)
            {
                pawn.EntitySpottedState.SpottedByMaskUpdated();
            }
        }
    }

    /// <summary>
    /// Flips one viewer's bit in a pawn's spotted mask, returning whether it actually changed so the
    /// caller can skip the network update when nothing moved. Bounds-checked against the array's own
    /// ElementCount rather than an assumed length of two - a slot index past the end would be a raw
    /// out-of-bounds write into engine memory.
    /// </summary>
    private static bool SetSpottedBit(CCSPlayerPawn pawn, int viewerSlot, bool spotted)
    {
        // IsUsableHandle, not IsValid. An unresolved schema field still reports IsValid true - it
        // just carries an all-ones address - which is exactly how this path faulted at
        // 0xFFFFFFFFFFFFFFFF while every IsValid guard around it passed. See CSRollUtils.
        var spottedState = pawn.EntitySpottedState;
        if (!CSRollUtils.IsUsableHandle(spottedState))
        {
            return false;
        }

        var mask = spottedState.SpottedByMask;
        var word = viewerSlot / 32;
        if (!CSRollUtils.IsUsableHandle(mask) || viewerSlot < 0 || word >= mask.ElementCount)
        {
            return false;
        }

        var bit = 1u << (viewerSlot % 32);
        var isSet = (mask[word] & bit) != 0;
        if (isSet == spotted)
        {
            return false;
        }

        if (spotted)
        {
            mask[word] |= bit;
        }
        else
        {
            mask[word] &= ~bit;
        }

        return true;
    }

    // ---------------------------------------------------------------------------------------
    // Glow props
    // ---------------------------------------------------------------------------------------

    /// <summary>
    /// Builds a glow prop for every alive target that lacks one, keeps each existing one sitting on
    /// its target, and tears down the ones whose target has died or left.
    ///
    /// Driving this from the tick loop rather than from spawn/death hooks is what removes the whole
    /// class of bug the old implementation kept hitting: there is no deferred callback that can
    /// outlive a deactivation, no window between despawning an old prop and building its
    /// replacement, and no long-lived direct entity reference held across frames (which the
    /// SwiftlyS2 docs warn against). The prop is re-resolved from its index every tick and simply
    /// rebuilt if it has gone, which is also what makes it safe for the engine to delete one behind
    /// our back - the case the final minidump proved was happening.
    /// </summary>
    private void RefreshGlowProps()
    {
        if (!Runtime.Config.Xray.GlowProps)
        {
            return;
        }

        foreach (var slot in _glowPropEntityIndex.Keys.ToList())
        {
            if (Core.PlayerManager.GetPlayer(slot) is not { IsValid: true, IsAlive: true })
            {
                RemoveXrayFromSlot(slot);
            }
        }

        foreach (var target in Core.PlayerManager.GetAlive())
        {
            if (target.PlayerPawn is not { } pawn || !CSRollUtils.IsUsableHandle(pawn))
            {
                continue;
            }

            if (TryResolveGlowProp(target.Slot) is { } prop)
            {
                // No Teleport here any more. The chain is bone-merged to the pawn via FollowEntity,
                // so the engine drives position, angles AND pose; writing a transform on top of that
                // every tick would fight the parent and lose the animation that is the whole point.
                //
                // Transmit state is still re-asserted per tick: a block set once does not reliably
                // survive a viewer respawning, a full update, or someone joining mid-round, and the
                // failure mode is an enemy seeing a duplicate standing on top of a player.
                ApplyTransmitStateForAllViewers((int)prop.Index, target.Slot);
                if (_relayEntityIndex.TryGetValue(target.Slot, out var relayIndex))
                {
                    ApplyTransmitStateForAllViewers((int)relayIndex, target.Slot);
                }

                continue;
            }

            if (!_glowPropBuildFailed.Contains(target.Slot))
            {
                TryBuildGlowProp(target, pawn);
            }
        }
    }

    /// <summary>
    /// Resolves this slot's glow prop, or null if it no longer exists. The designer-name check is
    /// what makes a recycled index harmless: CS2 reuses entity indices aggressively, so a remembered
    /// index can easily point at somebody's pawn or a weapon by the time it is read back - and
    /// despawning one of those is an instant crash.
    /// </summary>
    private CDynamicProp? TryResolveGlowProp(int slot)
    {
        if (!_glowPropEntityIndex.TryGetValue(slot, out var index))
        {
            return null;
        }

        var entity = Core.EntitySystem.GetEntityByIndex<CDynamicProp>(index);
        if (entity is not { IsValid: true } || entity.DesignerName != GlowChainPropDesignerName)
        {
            _glowPropEntityIndex.Remove(slot);
            return null;
        }

        return entity;
    }

    /// <summary>
    /// Spawns one bare prop_dynamic carrying the target's model, fully configured at spawn time.
    /// Shared by both links of the chain; the caller decides how each one renders.
    /// </summary>
    private CDynamicProp? SpawnChainProp(int slot, string modelName, Vector origin, string role)
    {
        var prop = Core.EntitySystem.CreateEntityByDesignerName<CDynamicProp>(GlowChainPropDesignerName);
        if (!prop.IsValid)
        {
            Core.Logger.LogWarning("[CSRoll] XRAY slot {Slot}: {Role} creation returned an invalid handle.", slot, role);
            return null;
        }

        // As keyvalues, not SetModel afterwards - see the class comment.
        using (var keyValues = new CEntityKeyValues())
        {
            keyValues.SetString("model", modelName);
            keyValues.SetVector("origin", origin);
            prop.DispatchSpawn(keyValues);
        }

        if (!prop.IsValid)
        {
            Core.Logger.LogWarning("[CSRoll] XRAY slot {Slot}: {Role} was destroyed during DispatchSpawn.", slot, role);
            return null;
        }

        // Non-solid: these overlap the real player and must never physically collide with anyone.
        if (prop.Collision.IsValid)
        {
            prop.Collision.CollisionGroup = (byte)CollisionGroup.Nonphysical;
            prop.Collision.CollisionGroupUpdated();
            prop.Collision.SolidFlags = 4; // FSOLID_NOT_SOLID
            prop.Collision.SolidFlagsUpdated();
            prop.Collision.SolidType = SolidType_t.SOLID_NONE;
            prop.Collision.SolidTypeUpdated();
        }

        return prop;
    }

    /// <summary>
    /// Builds the two-hop chain that makes the outline mimic the player: an invisible relay
    /// bone-merged to the real pawn, and the visible glow prop bone-merged to the relay.
    ///
    /// The relay hop is the original author's, kept because their reason for it stands - a single
    /// prop merged straight onto a pawn was observed vanishing after about a second.
    /// </summary>
    private void TryBuildGlowProp(IPlayer target, CCSPlayerPawn pawn)
    {
        var slot = target.Slot;

        var modelName = pawn.GetModel();
        if (string.IsNullOrEmpty(modelName) || pawn.AbsOrigin is not { } origin)
        {
            return;
        }

        var relay = SpawnChainProp(slot, modelName, origin, "relay");
        if (relay is null)
        {
            _glowPropBuildFailed.Add(slot);
            return;
        }

        // The relay exists only to carry the merged skeleton; it must never be drawn.
        relay.RenderMode = RenderMode_t.kRenderNone;
        relay.RenderModeUpdated();

        var glow = SpawnChainProp(slot, modelName, origin, "glow");
        if (glow is null)
        {
            relay.Despawn();
            _glowPropBuildFailed.Add(slot);
            return;
        }

        // Alpha is ignored in kRenderNormal, so the near-zero alpha above only hides the model once
        // the entity is translucent. kRenderNone would take the glow with it, leaving TransAlpha as
        // the only mode that renders an outline and nothing else.
        glow.RenderMode = RenderMode_t.kRenderTransAlpha;
        glow.RenderModeUpdated();
        glow.Render = GlowPropRenderColor;
        glow.RenderUpdated();

        var glowProperties = glow.Glow;
        if (!CSRollUtils.IsUsableHandle(glowProperties))
        {
            Core.Logger.LogWarning("[CSRoll] XRAY slot {Slot}: Glow subobject unusable - tearing the chain down.", slot);
            relay.Despawn();
            glow.Despawn();
            _glowPropBuildFailed.Add(slot);
            return;
        }

        glowProperties.GlowColorOverride = target.Controller is { IsValid: true, Team: Team.T } ? TerroristGlowColor : CounterTerroristGlowColor;
        glowProperties.GlowRange = GlowRangeUnits;
        glowProperties.GlowRangeMin = 20;
        glowProperties.GlowTeam = -1;
        glowProperties.GlowType = GlowTypeOutline;

        // Per-field notifiers only, never the parent GlowUpdated() - see the class comment.
        glowProperties.GlowColorOverrideUpdated();
        glowProperties.GlowRangeUpdated();
        glowProperties.GlowRangeMinUpdated();
        glowProperties.GlowTeamUpdated();
        glowProperties.GlowTypeUpdated();

        // FollowEntity is a bone merge, not a parent-and-follow. This is what makes the outline
        // copy the player's pose instead of standing in its spawn stance, and it is the single
        // reason the relay chain exists at all.
        relay.AcceptInput("FollowEntity", "!activator", pawn, pawn, 0);
        glow.AcceptInput("FollowEntity", "!activator", relay, relay, 0);

        _relayEntityIndex[slot] = relay.Index;
        _glowPropEntityIndex[slot] = glow.Index;

        ApplyTransmitStateForAllViewers((int)relay.Index, slot);
        ApplyTransmitStateForAllViewers((int)glow.Index, slot);

        if (Runtime.DebugMode)
        {
            Core.Logger.LogInformation(
                "[CSRoll] XRAY slot {Slot}: glow chain built (relay={Relay}, glow={Glow}, model={Model}).",
                slot, relay.Index, glow.Index, modelName);
        }
    }

    /// <summary>
    /// Explicitly sets transmit state in BOTH directions for every connected viewer: blocked for
    /// non-x-ray viewers, and explicitly un-blocked (not just left as a default) for x-ray-enabled
    /// viewers. The explicit un-block is what makes the prop visible to holders only.
    /// </summary>
    private void ApplyTransmitStateForAllViewers(int entityIndex, int targetSlot)
    {
        foreach (var viewer in Core.PlayerManager.GetAllValidPlayers())
        {
            // A holder sees every outline except the one standing on themselves. Excluding it here,
            // per viewer, rather than by refusing to build the prop at all, is what makes a global
            // !rolltoggle work: with an empty AssignedSlots every player is a holder, so skipping
            // holders at BUILD time meant no prop was ever created for anyone and the modifier did
            // visibly nothing. The prop exists for every target now; who receives it is decided
            // here.
            var shouldSee = CachedXrayEnabledSlots.Contains(viewer.Slot) && viewer.Slot != targetSlot;
            viewer.ShouldBlockTransmitEntity(entityIndex, !shouldSee);
        }
    }

    protected void RemoveXrayFromSlot(int slot)
    {
        _glowPropBuildFailed.Remove(slot);

        DespawnChainProp(_glowPropEntityIndex, slot);
        DespawnChainProp(_relayEntityIndex, slot);
    }

    /// <summary>
    /// Removes one tracked chain prop, unblocking it for every viewer first.
    ///
    /// The unblock has to happen while the entity still exists: CS2 recycles entity indices, so a
    /// block left behind on this one would later hide whatever entity inherits it - a weapon, a
    /// pawn, the bomb - from every viewer that was blocked here. The designer-name check inside
    /// TryResolve is the other half of that same problem, guarding against despawning a stranger.
    /// </summary>
    private void DespawnChainProp(Dictionary<int, uint> tracker, int slot)
    {
        if (!tracker.Remove(slot, out var index))
        {
            return;
        }

        var entity = Core.EntitySystem.GetEntityByIndex<CDynamicProp>(index);
        if (entity is not { IsValid: true } || entity.DesignerName != GlowChainPropDesignerName)
        {
            return;
        }

        foreach (var viewer in Core.PlayerManager.GetAllValidPlayers())
        {
            viewer.ShouldBlockTransmitEntity((int)index, false);
        }

        entity.Despawn();
    }

    private void OnClientConnected(IOnClientConnectedEvent @event)
    {
        if (!IsActive || Core.PlayerManager.GetPlayer(@event.PlayerId) is not { IsValid: true } viewer)
        {
            return;
        }

        // A newly connected viewer must be told about every currently glowing target individually.
        var isXrayEnabled = CachedXrayEnabledSlots.Contains(viewer.Slot);
        foreach (var (targetSlot, entityIndex) in _glowPropEntityIndex)
        {
            viewer.ShouldBlockTransmitEntity((int)entityIndex, !(isXrayEnabled && viewer.Slot != targetSlot));
        }
    }

    private void OnClientDisconnected(IOnClientDisconnectedEvent @event)
    {
        RemoveXrayFromSlot(@event.PlayerId);
        CachedXrayEnabledSlots.Remove(@event.PlayerId);
        CSRollUtils.RevokeXrayVision(@event.PlayerId);
    }
}

public sealed class GameModifierXrayAll : GameModifierXrayBase
{
    public GameModifierXrayAll()
    {
        Name = "Wallhack";
        Description = "You can see everyone through walls";
        SupportsRandomRounds = true;
        SupportsPerPlayerRandomization = true;
    }

    // IsAssignedTo, not an unconditional true - when this rolls for a specific player via
    // per-player random rounds, only that assigned player gets x-ray; a global !rolltoggle (no
    // specific assignment) still means everyone, same as before.
    protected override bool CheckEnableXray(IPlayer viewer) => IsAssignedTo(viewer.Slot);
}
