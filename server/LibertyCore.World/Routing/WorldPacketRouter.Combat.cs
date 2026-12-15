using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Security.Cryptography;
using System.Threading.Channels;
using Google.Protobuf;
using LibertyCore.Shared.Ipc;
using LibertyCore.Shared.Packets;
using LibertyCore.Shared.Persistence;
using LibertyCore.Shared.Protocol;
using LibertyCore.Shared.World;
using LibertyCore.World.Combat;
using LibertyCore.World.Handlers;
using LibertyCore.World.Simulation;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LibertyCore.World.Networking;


public sealed partial class WorldPacketRouter
{
    private bool HandleTargetSelect(
        WorldSessionState session,
        ReadOnlyMemory<byte> payload,
        ChannelWriter<RawPacketFrame> outboundWriter)
    {
        // TODO: Unverified wire field — C2S 0x12346F23 is stream-encrypted post-key-exchange (5B=select, 2B=clear).
        bool clearing = payload.Length <= 3;
        ulong selectedTargetId = 1;
        lock (session.SyncRoot)
        {
            if (!clearing)
            {
                ulong targetId = 1;
                if (TryParseProto(payload.Span, ZoneTargetSelectNotify.Parser, out ZoneTargetSelectNotify? decoded) &&
                    decoded.TargetEntityId > 1)
                {
                    targetId = decoded.TargetEntityId;
                }
                else
                {
                    float refX = session.HasPlaintextPosition ? session.X : session.AnchorX;
                    float refY = session.HasPlaintextPosition ? session.Y : session.AnchorY;
                    bool isOpenWorld = session.ZoneId != TutorialZoneId;
                    const float openWorldHostileRangeSq = 5000.0f * 5000.0f;
                    const float openWorldFriendlyRangeSq = 1500.0f * 1500.0f;

                    List<NpcRuntimeState> nearbyHostiles = session.SpawnedNpcs.Values
                        .Where(n => n.CurrentHp > 0 && n.IsHostile &&
                                    (!isOpenWorld || (((n.X - refX) * (n.X - refX)) + ((n.Y - refY) * (n.Y - refY))) <= openWorldHostileRangeSq))
                        .OrderBy(n => ((n.X - refX) * (n.X - refX)) + ((n.Y - refY) * (n.Y - refY)))
                        .ToList();

                    if (nearbyHostiles.Count > 0)
                    {
                        // If the player re-selects target while already locked onto a nearby hostile and another
                        // hostile is also within 16m, cycle to the other nearby monster instead of sticking on a stale ID.
                        NpcRuntimeState? alternate = session.CurrentTargetEntityId > 0
                            ? nearbyHostiles.FirstOrDefault(n =>
                                n.EntityId != session.CurrentTargetEntityId &&
                                (((n.X - refX) * (n.X - refX)) + ((n.Y - refY) * (n.Y - refY))) <= 1600.0f * 1600.0f)
                            : null;
                        targetId = (alternate ?? nearbyHostiles[0]).EntityId;
                    }
                    else if (isOpenWorld)
                    {
                        List<NpcRuntimeState> nearbyFriendlies = session.SpawnedNpcs.Values
                            .Where(n => n.CurrentHp > 0 && !n.IsHostile &&
                                        (((n.X - refX) * (n.X - refX)) + ((n.Y - refY) * (n.Y - refY))) <= openWorldFriendlyRangeSq)
                            .OrderBy(n => ((n.X - refX) * (n.X - refX)) + ((n.Y - refY) * (n.Y - refY)))
                            .ToList();
                        if (nearbyFriendlies.Count > 0)
                        {
                            NpcRuntimeState? altFriendly = session.CurrentTargetEntityId > 0
                                ? nearbyFriendlies.FirstOrDefault(n => n.EntityId != session.CurrentTargetEntityId)
                                : null;
                            targetId = (altFriendly ?? nearbyFriendlies[0]).EntityId;
                        }
                    }
                }

                session.CurrentTargetEntityId = targetId > 1 ? targetId : 0UL;
                if (session.CurrentTargetEntityId > 0)
                {
                    selectedTargetId = session.CurrentTargetEntityId;
                    bool selectedIsHostile = !session.SpawnedNpcs.TryGetValue(selectedTargetId, out NpcRuntimeState? selectedNpc) || selectedNpc.IsHostile;
                    if (selectedIsHostile)
                    {
                        session.PrimaryCombatNpcEntityId = session.CurrentTargetEntityId;
                    }

                    if (!session.HasPlaintextPosition &&
                        selectedNpc is not null &&
                        selectedNpc.IsHostile &&
                        (session.EncryptedMoveCreditCm > 0.0f || session.EncryptedStepsWithoutCast > 0))
                    {
                        float sdx = selectedNpc.X - session.AnchorX;
                        float sdy = selectedNpc.Y - session.AnchorY;
                        if (session.ZoneId == TutorialZoneId || ((sdx * sdx) + (sdy * sdy)) <= 10_000.0f * 10_000.0f)
                        {
                            string eqCat = _equipmentHandler.ResolveEquippedWeaponCategory(session, session.ActiveWeaponSlot);
                            bool isRangedOrMagic = session.ZoneId != TutorialZoneId
                                ? eqCat is "Longbow" or "Crossbow" or "Staff" or "Wand" or "Orb"
                                : session.ActiveWeaponSlot == 1;
                            AdvanceCombatAnchorByMoveCredit(
                                session,
                                selectedNpc,
                                isRangedOrMagic ? 1000 : 280,
                                _floorGrid);
                        }
                    }
                }
            }
            else
            {
                session.CurrentTargetEntityId = 0;
                session.PrimaryCombatNpcEntityId = 0;
                session.AutoAttackEngaged = false;
            }
        }

        var notify = new ZoneTargetSelectNotify
        {
            SourceEntityId = session.EntityId,
            TargetEntityId = clearing || selectedTargetId <= 1 ? 1UL : selectedTargetId,
            Mode3 = 2,
            OwnerEntityId = clearing || selectedTargetId <= 1 ? 1UL : session.EntityId
        };
        if (!clearing && selectedTargetId > 1)
        {
            notify.Mode5 = 2;
        }

        outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.ZoneTargetSelectNotifyS2C, notify.ToByteArray()));
        logger.LogInformation(
            "World [C2S] TargetSelect (0x{Req:X8}, {Len}B, Clear={Clearing}) -> [S2C] 0x{Res:X8} Target={Target} on session {SessionId}.",
            WorldOpcodes.ZoneTargetSelectC2S,
            payload.Length,
            clearing,
            WorldOpcodes.ZoneTargetSelectNotifyS2C,
            notify.TargetEntityId,
            session.SessionId);

        // Verified 110200.pcapng (+17291.9ms): TargetSelect (0x12346F23) only locks/clears target via 0x12346F2E;
        // never auto-fire a basic attack here, otherwise clicking a hotbar skill without a target locked gets
        // hijacked by a basic attack and AnimationLock before the paired 0x12344473 hotbar packet arrives.
        return true;
    }

    private bool HandleSkillTrigger(
        WorldSessionState session,
        ReadOnlyMemory<byte> payload,
        ChannelWriter<RawPacketFrame> outboundWriter)
    {
        // Verified 110200.pcapng (+18500ms / +63766ms) & 134548.log (+20825ms / +27827ms / +82349ms / +90642ms):
        // C2S 0x12344457 (6B) is the LMB / 'E' basic-attack engage trigger.
        // - When sent standalone while idle (>= 650ms since last cast, no pending hits), execute 0-MP LMB basic attack
        //   directly so LMB clicks never hit dead air.
        // - Never fire hotbar skills from 0x12344457, and ignore paired heartbeats within 650ms of an active cast.
        DateTimeOffset now = DateTimeOffset.UtcNow;
        bool hasPendingCharge = false;
        bool shouldFireIdleBasic = false;
        lock (session.SyncRoot)
        {
            if (session.PendingChargeSkillHash != 0u &&
                (now - session.PendingChargeStartedUtc) <= TimeSpan.FromSeconds(5))
            {
                hasPendingCharge = true;
            }
            else
            {
                session.AutoAttackEngaged = true;
                session.AutoAttackEngagedUtc = now;
                DateTimeOffset earliestNextCastUtc = session.ActionLockUntilUtc > DateTimeOffset.MinValue
                    ? session.ActionLockUntilUtc.AddMilliseconds(-ActionLockInputBufferMs)
                    : DateTimeOffset.MinValue;
                if (session.CutsceneCompleted &&
                    session.PendingPlayerHits.Count == 0 &&
                    (now - session.LastSkillCastUtc) >= TimeSpan.FromMilliseconds(550) &&
                    now >= earliestNextCastUtc)
                {
                    shouldFireIdleBasic = true;
                }
            }
        }

        if (hasPendingCharge)
        {
            // Verified 203335.log (+130614ms -> +131846ms): releasing a charged bow cast (0x12344443 -> 0x12344444)
            // sends C2S 0x12344457 (6B); dispatch without forceBasicAttack so HandleSkillCast fires the pending charge.
            return HandleSkillCast(
                session,
                ReadOnlyMemory<byte>.Empty,
                outboundWriter,
                forceRmbSkill: false,
                forceBasicAttack: false,
                sourceOpcode: WorldOpcodes.ZoneSkillTriggerC2S);
        }

        if (shouldFireIdleBasic)
        {
            return HandleSkillCast(
                session,
                ReadOnlyMemory<byte>.Empty,
                outboundWriter,
                forceRmbSkill: false,
                forceBasicAttack: true,
                sourceOpcode: WorldOpcodes.ZoneSkillTriggerC2S);
        }

        logger.LogDebug(
            "World [C2S] SkillTrigger (0x{Opcode:X8}, {Len}B, AutoAttackEngaged=true) on session {SessionId}.",
            WorldOpcodes.ZoneSkillTriggerC2S,
            payload.Length,
            session.SessionId);
        return true;
    }

    private bool HandleWeaponSwap(
        WorldSessionState session,
        ChannelWriter<RawPacketFrame> outboundWriter,
        uint triggerOpcode = WorldOpcodes.ZoneWeaponSwapRequestC2S) =>
        _equipmentHandler.HandleWeaponSwap(session, outboundWriter, triggerOpcode);

    private bool HandleCombatStateToggle(
        WorldSessionState session,
        ChannelWriter<RawPacketFrame> outboundWriter)
    {
        uint activeAutoBaseId;
        uint activePrimeSkillId;
        lock (session.SyncRoot)
        {
            activeAutoBaseId = session.ActiveWeaponSlot == 1 ? DaggerAutoBaseId : GreatswordAutoBaseId;
            activePrimeSkillId = EquipmentAndWeaponHandler.ResolveActivePrimeSkillId(session, gameDataRepository);
            session.InCombatStance = false;
            session.AutoAttackEngaged = false;
            session.PendingCastEndAtUtc = null;
        }

        outboundWriter.TryWrite(new RawPacketFrame(
            WorldOpcodes.ZoneSkillInstanceEndNotifyS2C,
            new ZoneSkillInstanceEndNotify { InstanceHash = activeAutoBaseId, Flag2 = 0 }.ToByteArray()));
        if (activePrimeSkillId != 0u && activePrimeSkillId != activeAutoBaseId)
        {
            outboundWriter.TryWrite(new RawPacketFrame(
                WorldOpcodes.ZoneSkillInstanceEndNotifyS2C,
                new ZoneSkillInstanceEndNotify { InstanceHash = activePrimeSkillId, Flag2 = 0 }.ToByteArray()));
        }
        outboundWriter.TryWrite(new RawPacketFrame(
            WorldOpcodes.ZoneSkillCastEndNotifyS2C,
            new ZoneSkillCastEndNotify { EntityId = session.EntityId, Flag2 = 0 }.ToByteArray()));
        return true;
    }

    private const uint GreatswordAutoBaseId = 1897506892u;
    private const uint DaggerAutoBaseId = 1895118858u;
    private const float RangeToleranceCm = 150.0f;
    public const int ActionLockInputBufferMs = 200;
    public const int ComboResetIdleMs = 2600;

    private readonly record struct SkillCastProfile(
        uint SkillHash,
        uint EffectId,
        int TimerA,
        int TimerB,
        int HitCount,
        int PerHitDamage,
        int HitTimeMs,
        int ReactionFlags,
        int MpCost,
        int ImpactDelayMs,
        int RangeCm = 350,
        int StaminaCost = 0,
        int CooldownMs = 1000,
        int WeaponSlot = 0,
        uint ParentSkillId = 0,
        int CooldownFeatureId = 0,
        bool IsDefenseBlock = false,
        int AnimationLockMs = 850);

    private static readonly SkillCastProfile BlockSkillProfile =
        new(1936926228u, 1909076552u, 4000, 2000, 0, 0, 4000, 70, 0, 0, RangeCm: 0, StaminaCost: 60, CooldownMs: 1000, WeaponSlot: 0, ParentSkillId: 1926432504u, CooldownFeatureId: 118, IsDefenseBlock: true, AnimationLockMs: 900);

    private static readonly SkillCastProfile PrimaryRmbSkillProfile =
        new(1912351328u, 1910778464u, 674, 1350, 3, 116, 198, 50, 34, 135, RangeCm: 350, CooldownMs: 9000, WeaponSlot: 0, ParentSkillId: 1897769536u, CooldownFeatureId: 120, AnimationLockMs: 1050);

    private static readonly SkillCastProfile SecondaryRmbSkillProfile =
        new(1924544902u, 1894979982u, 2024, 1350, 1, 356, 1014, 156, 54, 440, RangeCm: 1450, CooldownMs: 18000, WeaponSlot: 1, ParentSkillId: 1895119842u, CooldownFeatureId: 152, AnimationLockMs: 1200);

    private static readonly SkillCastProfile[] GreatswordLmbProfiles =
    [
        // Verified Greatsword LMB 4-hit retail PCAP timings (231357.pcapng [625], [711]..[840]):
        // Hit 0->1: 852-880ms, Hit 1->2: 984-1011ms, Hit 2->3: 838ms, Hit 3->0 reset: 870ms.
        new(1895908316u, 1896301532u, 1398, 1350, 1, 82, 520, 30, 0, 230, RangeCm: 350, CooldownMs: 860, WeaponSlot: 0, ParentSkillId: 1897506892u, AnimationLockMs: 860),
        new(1896825994u, 1897350784u, 1398, 1350, 1, 104, 438, 118, 0, 140, RangeCm: 350, CooldownMs: 990, WeaponSlot: 0, ParentSkillId: 1897506892u, AnimationLockMs: 990),
        new(1896694938u, 1897219732u, 1200, 1350, 1, 112, 800, 162, 0, 265, RangeCm: 350, CooldownMs: 840, WeaponSlot: 0, ParentSkillId: 1897506892u, AnimationLockMs: 840),
        new(1897088176u, 1897612968u, 1398, 1350, 1, 96, 520, 142, 0, 140, RangeCm: 350, CooldownMs: 870, WeaponSlot: 0, ParentSkillId: 1897506892u, AnimationLockMs: 870)
    ];

    private static readonly SkillCastProfile[] DaggerLmbProfiles =
    [
        // Verified Secondary LMB 3-hit TimerA/TimerB timings from 231357.pcapng ([1254]..[1268], [2261]..[2289])
        new(1895103854u, 1894972782u, 1188, 1350, 1, 126, 480, 140, 0, 160, RangeCm: 1450, CooldownMs: 820, WeaponSlot: 1, ParentSkillId: 1895118858u, AnimationLockMs: 820),
        new(1895046634u, 1891463244u, 930, 1350, 1, 140, 460, 52, 0, 150, RangeCm: 1450, CooldownMs: 780, WeaponSlot: 1, ParentSkillId: 1895118858u, AnimationLockMs: 780),
        new(1894915604u, 1891332288u, 1848, 1350, 1, 164, 520, 32, 0, 170, RangeCm: 1450, CooldownMs: 960, WeaponSlot: 1, ParentSkillId: 1895118858u, AnimationLockMs: 960)
    ];

    private static readonly SkillCastProfile[] StarterHotbarProfiles =
    [
        // Greatsword hotbar active skills — real ms cooldowns (wire 0x12346F72 encodes 2x zigzag: 18000/30000/48000/24000 in 110200.pcapng)
        new(1912351328u, 1910778464u, 674, 1350, 3, 116, 198, 50, 34, 135, RangeCm: 320, CooldownMs: 9000, WeaponSlot: 0, ParentSkillId: 1897769536u, CooldownFeatureId: 120, AnimationLockMs: 1050),
        new(1911937964u, 1882443436u, 944, 1350, 1, 108, 220, 106, 90, 160, RangeCm: 1450, CooldownMs: 15000, WeaponSlot: 0, ParentSkillId: 1898294348u, CooldownFeatureId: 122, AnimationLockMs: 820),
        new(1911735536u, 1897039624u, 1350, 1350, 1, 146, 444, 200, 108, 170, RangeCm: 350, CooldownMs: 24000, WeaponSlot: 0, ParentSkillId: 1898032096u, CooldownFeatureId: 124, AnimationLockMs: 920),
        new(1934119240u, 1881267626u, 2024, 1350, 1, 494, 1106, 74, 164, 620, RangeCm: 350, CooldownMs: 12000, WeaponSlot: 0, ParentSkillId: 1898819232u, CooldownFeatureId: 128, AnimationLockMs: 1200),
        // Longbow hotbar active skills — real ms cooldowns (wire 0x12346F72 encodes 2x zigzag: 24000/18000/12000/30000 in 231357.pcapng)
        new(1924544902u, 1894979982u, 2024, 1350, 1, 356, 1014, 156, 54, 440, RangeCm: 1450, CooldownMs: 12000, WeaponSlot: 1, ParentSkillId: 1895119842u, CooldownFeatureId: 152, AnimationLockMs: 1200),
        new(1927947934u, 1927816886u, 1350, 1350, 1, 184, 650, 100, 50, 300, RangeCm: 1450, CooldownMs: 9000, WeaponSlot: 1, ParentSkillId: 1894858088u, CooldownFeatureId: 142, AnimationLockMs: 950),
        new(1929163952u, 1928650306u, 606, 1350, 1, 374, 550, 56, 62, 260, RangeCm: 1450, CooldownMs: 6000, WeaponSlot: 1, ParentSkillId: 1894071908u, CooldownFeatureId: 140, AnimationLockMs: 700),
        new(1891348088u, 1891149490u, 1350, 1350, 4, 130, 766, 176, 254, 355, RangeCm: 1450, CooldownMs: 15000, WeaponSlot: 1, ParentSkillId: 1891454478u, CooldownFeatureId: 148, AnimationLockMs: 1100)
    ];

    public readonly record struct DecodedSkillCastRequest(
        uint SkillHash,
        ulong TargetEntityId,
        int CastSequence,
        bool HasAimPosition,
        float AimX,
        float AimY,
        float AimZ);

    /// <summary>
    /// Attempts to decode a plaintext or RX-decrypted <c>[C2S] 0x12344473</c> skill cast payload.
    /// Returns <c>false</c> for encrypted/unrecognized payloads so live sessions fall back cleanly
    /// to verified length heuristics until the <c>TL.exe</c> C2S KDF is recovered.
    /// </summary>
    public static bool TryDecodePlaintextSkillCastRequest(
        ReadOnlySpan<byte> payload,
        IGameDataRepository? repo,
        out DecodedSkillCastRequest decoded)
    {
        decoded = default;
        if (payload.Length < 4)
        {
            return false;
        }

        uint skillHash = 0;
        ulong targetEntityId = 0;
        int castSeq = 0;
        bool hasAim = false;
        float aimX = 0, aimY = 0, aimZ = 0;

        try
        {
            var cis = new CodedInputStream(payload.ToArray());
            uint tag;
            while ((tag = cis.ReadTag()) != 0)
            {
                int fn = WireFormat.GetTagFieldNumber(tag);
                WireFormat.WireType wt = WireFormat.GetTagWireType(tag);
                if (fn is 1 or 4 && wt == WireFormat.WireType.Varint)
                {
                    ulong val = cis.ReadUInt64();
                    if (val <= uint.MaxValue && IsKnownSkillHash((uint)val, repo))
                    {
                        skillHash = (uint)val;
                    }
                    else if (fn == 1 && targetEntityId == 0 && val > 1000)
                    {
                        targetEntityId = val;
                    }
                }
                else if (fn == 2 && wt == WireFormat.WireType.Varint)
                {
                    targetEntityId = cis.ReadUInt64();
                }
                else if (fn == 3 && wt == WireFormat.WireType.Varint)
                {
                    castSeq = cis.ReadInt32();
                }
                else if (fn is 7 or 8 && wt == WireFormat.WireType.LengthDelimited)
                {
                    byte[] sub = cis.ReadBytes().ToByteArray();
                    if (TryReadVector3(sub, out float vx, out float vy, out float vz))
                    {
                        hasAim = true;
                        aimX = vx;
                        aimY = vy;
                        aimZ = vz;
                    }
                }
                else
                {
                    cis.SkipLastField();
                }
            }

            if (!cis.IsAtEnd || skillHash == 0)
            {
                return false;
            }
        }
        catch
        {
            return false;
        }

        decoded = new DecodedSkillCastRequest(skillHash, targetEntityId, castSeq, hasAim, aimX, aimY, aimZ);
        return true;
    }

    private static bool IsKnownSkillHash(uint skillHash, IGameDataRepository? repo)
    {
        if (skillHash == 0)
        {
            return false;
        }

        if (skillHash == BlockSkillProfile.SkillHash ||
            skillHash == PrimaryRmbSkillProfile.SkillHash ||
            skillHash == SecondaryRmbSkillProfile.SkillHash ||
            StarterHotbarProfiles.Any(p => p.SkillHash == skillHash || p.ParentSkillId == skillHash) ||
            GreatswordLmbProfiles.Any(p => p.SkillHash == skillHash || p.ParentSkillId == skillHash) ||
            DaggerLmbProfiles.Any(p => p.SkillHash == skillHash || p.ParentSkillId == skillHash))
        {
            return true;
        }

        return repo?.CachedCatalog?.Skills is { Count: > 0 } skills &&
               (skills.ContainsKey(unchecked((int)skillHash)) || skills.ContainsKey(unchecked((int)(skillHash >> 1))));
    }

    private static bool TryReadVector3(byte[] bytes, out float x, out float y, out float z)
    {
        x = y = z = 0;
        if (bytes.Length < 12)
        {
            return false;
        }

        try
        {
            var cis = new CodedInputStream(bytes);
            uint tag;
            bool gotX = false, gotY = false;
            while ((tag = cis.ReadTag()) != 0)
            {
                int fn = WireFormat.GetTagFieldNumber(tag);
                WireFormat.WireType wt = WireFormat.GetTagWireType(tag);
                if (fn == 1 && wt == WireFormat.WireType.Fixed32) { x = cis.ReadFloat(); gotX = true; }
                else if (fn == 2 && wt == WireFormat.WireType.Fixed32) { y = cis.ReadFloat(); gotY = true; }
                else if (fn == 3 && wt == WireFormat.WireType.Fixed32) { z = cis.ReadFloat(); }
                else if (fn == 1 && wt == WireFormat.WireType.LengthDelimited)
                {
                    return TryReadVector3(cis.ReadBytes().ToByteArray(), out x, out y, out z);
                }
                else
                {
                    cis.SkipLastField();
                }
            }

            return gotX && gotY && float.IsFinite(x) && float.IsFinite(y) && float.IsFinite(z);
        }
        catch
        {
            return false;
        }
    }

    private bool HandleSkillCast(
        WorldSessionState session,
        ReadOnlyMemory<byte> payload,
        ChannelWriter<RawPacketFrame> outboundWriter,
        bool forceRmbSkill = false,
        bool forceBasicAttack = false,
        uint sourceOpcode = WorldOpcodes.ZoneActionOrSkillCastC2S,
        bool forceHotbarSkill = false)
    {
        // Attempt protobuf decode of plaintext or RX-decrypted C2S 0x12344473 before falling back to length heuristics.
        bool hasDecodedCast = TryDecodePlaintextSkillCastRequest(payload.Span, gameDataRepository, out DecodedSkillCastRequest decodedCast);
        if (hasDecodedCast)
        {
            logger.LogInformation(
                "World [C2S] Decoded 0x{Opcode:X8} SkillCast: SkillHash={SkillHash} (0x{SkillHashHex:X8}), Target={TargetEntityId}, CastSeq={CastSeq}, HasAim={HasAim} ({AimX:F1},{AimY:F1},{AimZ:F1}) on session {SessionId}.",
                sourceOpcode,
                decodedCast.SkillHash,
                decodedCast.SkillHash,
                decodedCast.TargetEntityId,
                decodedCast.CastSequence,
                decodedCast.HasAimPosition,
                decodedCast.AimX,
                decodedCast.AimY,
                decodedCast.AimZ,
                session.SessionId);
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        int castSeq;
        int actionSlot3;
        int actorStateSeq = 0;
        SkillCastProfile profile;
        NpcRuntimeState? targetNpc = null;
        bool autoLockedTarget = false;
        bool emitCombatStance = false;
        bool isLmbAutoAttack = false;
        bool autoSwappedWeapon = false;
        bool autoCancelMorph = false;
        int activeWeaponSlot;
        uint activeAutoBaseId;
        uint nextComboVariantId = 0;
        int levelSummaryValue;
        int tier;
        int effectiveMpCost;
        int effectiveStaminaCost;
        int effectiveRangeCm;
        int effectiveCooldownMs;
        int currentMp;
        int maxMp;
        int currentStamina;
        float casterX;
        float casterY;
        float casterZ;
        uint casterHeading;
        bool isDashSkill = false;
        ResolvedSkillExecution resolvedSpec = default;
        string? rejectReason = null;
        bool rejectedByAnimationLock = false;

        lock (session.SyncRoot)
        {
            bool weaponSwapUnlocked = TutorialDirector.IsWeaponSwapUnlocked(session);
            if (!weaponSwapUnlocked && session.ActiveWeaponSlot != 0)
            {
                session.ActiveWeaponSlot = 0;
            }

            activeWeaponSlot = session.ActiveWeaponSlot;
            // - 70-71B 0x12344473 -> Q Defense Block (Iron Point Parry, FeatureId 118).
            // - 54B 0x12344473 -> 0-MP LMB / 'E' basic attack combo (never emits hotbar cooldown sweeps).
            // - 53B 0x12344473 -> RMB signature active skill (Valiant Brawl / Decisive Sniping).
            // - 55..58B 0x12344473 arriving within 1100ms of C2S 0x12344457 (0ms in 134548.log, 65ms in 110200.pcapng,
            //   371..602ms in 152442.log) -> paired basic-attack packet (never spills over into hotbar cooldowns).
            // - Standalone 55..58B 0x12344473 -> Active Greatsword/Longbow hotbar skills (1-4), falling back cleanly
            //   to 0-MP LMB basic attack whenever all 4 hotbar skills are on cooldown.
            bool pairedWithLmbTrigger = !forceRmbSkill && !forceHotbarSkill &&
                                        payload.Length is >= 55 and <= 58 &&
                                        session.AutoAttackEngagedUtc != DateTimeOffset.MinValue &&
                                        (now - session.AutoAttackEngagedUtc) <= TimeSpan.FromMilliseconds(1100);
            if (pairedWithLmbTrigger &&
                session.PendingChargeSkillHash == 0u &&
                session.LastAutoAttackUtc != DateTimeOffset.MinValue &&
                (now - session.LastAutoAttackUtc) < TimeSpan.FromMilliseconds(650))
            {
                // Already executed by HandleSkillTrigger 0..650ms ago; absorb the paired 57B sub-packet cleanly
                // so RMB/LMB basic attacks never spill over into Greatsword hotbar cooldowns.
                return true;
            }

            bool isLmbLength = !forceRmbSkill && !forceHotbarSkill && (payload.Length == 54 || pairedWithLmbTrigger);
            bool isRmbCast = !forceBasicAttack && !forceHotbarSkill && !pairedWithLmbTrigger && (forceRmbSkill || payload.Length == 53);

            // Ignore paired 15B hotbar confirmation sub-packets arriving within 150ms of the primary cast packet
            // so UE4's two-packet hotbar click doesn't self-reject with OnCooldown.
            if (!forceBasicAttack && !forceHotbarSkill && !isLmbLength && !isRmbCast && payload.Length == 15 &&
                (now - session.LastSkillCastUtc) < TimeSpan.FromMilliseconds(150))
            {
                return true;
            }

            bool isChargeRelease = !forceBasicAttack &&
                                   payload.Length < 65 &&
                                   session.PendingChargeSkillHash != 0u &&
                                   (now - session.PendingChargeStartedUtc) <= TimeSpan.FromSeconds(5);
            int chargeReleaseSeq = 0;
            int chargeReleaseSlot3 = 0;

            if (hasDecodedCast)
            {
                if (decodedCast.TargetEntityId > 0)
                {
                    session.CurrentTargetEntityId = decodedCast.TargetEntityId;
                }

                if (StarterHotbarProfiles.FirstOrDefault(p => p.SkillHash == decodedCast.SkillHash || p.ParentSkillId == decodedCast.SkillHash) is { SkillHash: > 0 } matchedHotbar)
                {
                    profile = matchedHotbar;
                }
                else if (GreatswordLmbProfiles.FirstOrDefault(p => p.SkillHash == decodedCast.SkillHash || p.ParentSkillId == decodedCast.SkillHash) is { SkillHash: > 0 } matchedGsLmb)
                {
                    isLmbAutoAttack = true;
                    profile = matchedGsLmb;
                }
                else if (DaggerLmbProfiles.FirstOrDefault(p => p.SkillHash == decodedCast.SkillHash || p.ParentSkillId == decodedCast.SkillHash) is { SkillHash: > 0 } matchedDagLmb)
                {
                    isLmbAutoAttack = true;
                    profile = matchedDagLmb;
                }
                else if (decodedCast.SkillHash == BlockSkillProfile.SkillHash || decodedCast.SkillHash == BlockSkillProfile.ParentSkillId)
                {
                    profile = ResolveDefenseCastProfile(session);
                }
                else
                {
                    SkillCastProfile fallback = activeWeaponSlot == 1 ? SecondaryRmbSkillProfile : PrimaryRmbSkillProfile;
                    profile = fallback with
                    {
                        SkillHash = decodedCast.SkillHash,
                        ParentSkillId = decodedCast.SkillHash,
                        WeaponSlot = activeWeaponSlot
                    };
                }
            }
            else if (isChargeRelease)
            {
                // Verified 231357.pcapng [1287..1292]: releasing a charged bow cast (0x12344443 -> 0x12344444)
                // MUST emit 0x12344474 with the exact same SkillHash (1929163952u), CastSequence, and ActionSlot3.
                uint chargedHash = session.PendingChargeSkillHash;
                chargeReleaseSeq = session.PendingChargeSequence;
                chargeReleaseSlot3 = session.PendingChargeActionSlot3;
                session.PendingChargeSkillHash = 0u;
                session.PendingChargeSequence = 0;
                session.PendingChargeActionSlot3 = 0;
                if (StarterHotbarProfiles.FirstOrDefault(p => p.SkillHash == chargedHash) is { SkillHash: > 0 } matchedCharge)
                {
                    profile = matchedCharge;
                }
                else if (session.ZoneId != TutorialZoneId && chargedHash != 0u)
                {
                    string eqCat = _equipmentHandler.ResolveEquippedWeaponCategory(session, activeWeaponSlot);
                    DamageType dmgType = CombatDamageCalculator.InferDamageType(eqCat, activeWeaponSlot);
                    int rangeCm = dmgType == DamageType.Melee ? 350 : 1450;
                    SkillCastProfile baseProfile = dmgType == DamageType.Melee
                        ? PrimaryRmbSkillProfile with { HitCount = 1 }
                        : SecondaryRmbSkillProfile;
                    profile = baseProfile with
                    {
                        SkillHash = chargedHash,
                        ParentSkillId = chargedHash,
                        WeaponSlot = activeWeaponSlot,
                        RangeCm = rangeCm
                    };
                }
                else
                {
                    profile = SecondaryRmbSkillProfile;
                }
            }
            else if (payload.Length >= 65 && !forceRmbSkill && !forceBasicAttack && !forceHotbarSkill)
            {
                if (!TutorialDirector.IsDefenseBlockUnlocked(session))
                {
                    // Retail tutorial: Q Defense Block is locked on Boss 1 until Boss 2 (Room 2) spawns.
                    logger.LogDebug(
                        "World [C2S] DefenseBlock (0x{Req:X8}, {Len}B) ignored: locked until Boss 2 on session {SessionId}.",
                        sourceOpcode,
                        payload.Length,
                        session.SessionId);
                    return true;
                }

                // 66-71B C2S 0x12344473 matches verified 'Q' defense/block cast (66-67B stationary in 202627.log, 70-71B moving in 231357.pcapng).
                // Resolve weapon-specific defense binding (auto-swapping to Greatsword when Iron Point Parry 1936926228u is cast from Longbow).
                profile = ResolveDefenseCastProfile(session);
            }
            else if (forceBasicAttack || isLmbLength)
            {
                // Verified 54B C2S 0x12344473 (PROTOCOL.md) maps to 0-MP LMB basic attack combo for the active weapon.
                // Reset ComboIndex to 0 if the player paused attacking longer than ComboResetIdleMs (2600ms).
                if (session.LastAutoAttackUtc != DateTimeOffset.MinValue &&
                    (now - session.LastAutoAttackUtc) > TimeSpan.FromMilliseconds(ComboResetIdleMs))
                {
                    session.AutoAttackComboStep = 0;
                }

                isLmbAutoAttack = true;
                SkillCastProfile[] lmbChain = activeWeaponSlot == 1 ? DaggerLmbProfiles : GreatswordLmbProfiles;
                int currentStep = session.AutoAttackComboStep % lmbChain.Length;
                profile = ResolveOpenWorldWeaponProfile(session, activeWeaponSlot, isLmbAutoAttack: true, lmbChain[currentStep]);
            }
            else if (isRmbCast)
            {
                // Verified 53B C2S 0x12344473 ([642]) executes the active weapon's RMB signature skill.
                SkillCastProfile fallbackRmb = activeWeaponSlot == 1 ? SecondaryRmbSkillProfile : PrimaryRmbSkillProfile;
                profile = ResolveOpenWorldWeaponProfile(session, activeWeaponSlot, isLmbAutoAttack: false, fallbackRmb);
            }
            else
            {
                // Gate 1 / Room 2 lock: only cycle active weapon's hotbar skills (WeaponSlot == activeWeaponSlot, or WeaponSlot == 0 while locked).
                SkillCastProfile[]? openWorldPool = ResolveOpenWorldHotbarPool(session, activeWeaponSlot);
                SkillCastProfile[] allowedPool = openWorldPool
                    ?? (weaponSwapUnlocked
                        ? StarterHotbarProfiles.Where(p => p.WeaponSlot == activeWeaponSlot).ToArray()
                        : StarterHotbarProfiles.Where(p => p.WeaponSlot == 0).ToArray());
                if (allowedPool.Length == 0)
                {
                    allowedPool = StarterHotbarProfiles;
                }
                int startIdx = session.HotbarCycleIndex;
                SkillCastProfile? readyChoice = null;
                for (int offset = 0; offset < allowedPool.Length; offset++)
                {
                    SkillCastProfile candidate = allowedPool[(startIdx + offset) % allowedPool.Length];
                    if (!session.SkillCooldownsUtc.TryGetValue(candidate.SkillHash, out DateTimeOffset cdUntil) || now >= cdUntil)
                    {
                        readyChoice = candidate;
                        session.HotbarCycleIndex = startIdx + offset + 1;
                        break;
                    }
                }

                if (readyChoice is { } chosen)
                {
                    profile = chosen;
                }
                else if (payload.Length is >= 55 and <= 58 && !forceHotbarSkill)
                {
                    // All hotbar skills on cooldown: fall back cleanly to 0-MP LMB basic attack combo so LMB never dead-ends.
                    isLmbAutoAttack = true;
                    SkillCastProfile[] lmbChain = activeWeaponSlot == 1 ? DaggerLmbProfiles : GreatswordLmbProfiles;
                    profile = ResolveOpenWorldWeaponProfile(
                        session,
                        activeWeaponSlot,
                        isLmbAutoAttack: true,
                        lmbChain[session.AutoAttackComboStep % lmbChain.Length]);
                }
                else
                {
                    session.HotbarCycleIndex++;
                    profile = allowedPool[startIdx % allowedPool.Length];
                }
            }

            ResolvedSkillExecution execSpec = SkillExecutionEngine.Resolve(
                session,
                gameDataRepository,
                profile.SkillHash,
                profile.ParentSkillId,
                profile.MpCost,
                profile.StaminaCost,
                profile.RangeCm,
                profile.CooldownMs,
                profile.WeaponSlot);
            effectiveMpCost = (isLmbAutoAttack || session.InfiniteMp) ? 0 : execSpec.MpCost;
            effectiveStaminaCost = session.InfiniteMp ? 0 : execSpec.StaminaCost;
            effectiveRangeCm = execSpec.MaxRangeCm;
            effectiveCooldownMs = session.NoCooldown ? 0 : execSpec.CooldownMs;
            int requiredWeaponSlot = execSpec.WeaponSlot;
            isDashSkill = execSpec.IsDash;
            resolvedSpec = execSpec;

            uint resolvedPrimeId = EquipmentAndWeaponHandler.ResolveActivePrimeSkillId(session, gameDataRepository);
            activeAutoBaseId = resolvedPrimeId != 0u
                ? resolvedPrimeId
                : (activeWeaponSlot == 1 ? DaggerAutoBaseId : GreatswordAutoBaseId);
            levelSummaryValue = activeWeaponSlot == 1 ? 804 : 3344;
            tier = activeWeaponSlot == 1 ? 3 : 5;
            string activeWeaponCategory = _equipmentHandler.ResolveEquippedWeaponCategory(session, activeWeaponSlot);
            bool isRangedOrMagic = session.ZoneId != TutorialZoneId
                ? activeWeaponCategory is "Longbow" or "Crossbow" or "Staff" or "Wand" or "Orb"
                : activeWeaponSlot == 1;

            if (!profile.IsDefenseBlock)
            {
                float refX = session.HasPlaintextPosition ? session.X : session.AnchorX;
                float refY = session.HasPlaintextPosition ? session.Y : session.AnchorY;

                ulong targetId = session.CurrentTargetEntityId > 0
                    ? session.CurrentTargetEntityId
                    : session.PrimaryCombatNpcEntityId;

                if (targetId == 0 || !session.SpawnedNpcs.TryGetValue(targetId, out targetNpc) || targetNpc.CurrentHp <= 0)
                {
                    float maxAutoSelectDist = isRangedOrMagic
                        ? MathF.Max(effectiveRangeCm, 1800.0f)
                        : (!session.HasPlaintextPosition
                            ? MathF.Max(effectiveRangeCm + 1450.0f, 1800.0f)
                            : MathF.Min(MathF.Max(effectiveRangeCm, 350.0f) + 100.0f, 450.0f));
                    float maxAutoSelectDistSq = maxAutoSelectDist * maxAutoSelectDist;
                    targetNpc = session.SpawnedNpcs.Values
                        .Where(n => n.CurrentHp > 0 && n.IsHostile &&
                                    (((n.X - refX) * (n.X - refX)) + ((n.Y - refY) * (n.Y - refY))) <= maxAutoSelectDistSq)
                        .OrderBy(n => n.HasDiedOnce ? 1 : 0)
                        .ThenBy(n => ((n.X - refX) * (n.X - refX)) + ((n.Y - refY) * (n.Y - refY)))
                        .FirstOrDefault();

                    if (targetNpc is not null)
                    {
                        session.CurrentTargetEntityId = targetNpc.EntityId;
                        session.PrimaryCombatNpcEntityId = targetNpc.EntityId;
                        autoLockedTarget = true;
                    }
                }
                else if (!targetNpc.IsHostile)
                {
                    if (session.CurrentTargetEntityId == targetNpc.EntityId)
                    {
                        rejectReason = "TargetNotHostile";
                    }
                    else
                    {
                        targetNpc = null;
                    }
                }

                if (targetNpc is not null && rejectReason is null)
                {
                    if (session.HasPlaintextPosition)
                    {
                        casterX = session.X;
                        casterY = session.Y;
                        casterZ = session.Z;
                    }
                    else
                    {
                        // Only advance Anchor by actual earned encrypted move credit so melee skills
                        // cannot hit distant monsters from across the room.
                        AdvanceCombatAnchorByMoveCredit(session, targetNpc, effectiveRangeCm, _floorGrid);
                        casterX = session.AnchorX;
                        casterY = session.AnchorY;
                        casterZ = session.AnchorZ;
                    }

                    float distanceCm = Vector3.Distance(
                        new Vector3(casterX, casterY, casterZ),
                        new Vector3(targetNpc.X, targetNpc.Y, targetNpc.Z));
                    float allowedToleranceCm = isRangedOrMagic ? RangeToleranceCm : 100.0f;

                    if (effectiveRangeCm > 0 && distanceCm > effectiveRangeCm + allowedToleranceCm)
                    {
                        // Only auto-switch target when the player did NOT explicitly lock a live target;
                        // never rip the player's target lock away to a nearby aggroed mob.
                        if (session.CurrentTargetEntityId == 0)
                        {
                            float maxSwapDist = !session.HasPlaintextPosition
                                ? MathF.Max(effectiveRangeCm + 1450.0f, 1800.0f)
                                : effectiveRangeCm + allowedToleranceCm;
                            float maxSwapDistSq = maxSwapDist * maxSwapDist;
                            NpcRuntimeState? inRangeNpc = session.SpawnedNpcs.Values
                                .Where(n => n.CurrentHp > 0 && n.IsHostile && n.EntityId != targetNpc.EntityId &&
                                            (((n.X - casterX) * (n.X - casterX)) + ((n.Y - casterY) * (n.Y - casterY))) <= maxSwapDistSq)
                                .OrderBy(n => ((n.X - casterX) * (n.X - casterX)) + ((n.Y - casterY) * (n.Y - casterY)))
                                .FirstOrDefault();
                            if (inRangeNpc is not null)
                            {
                                targetNpc = inRangeNpc;
                                session.CurrentTargetEntityId = inRangeNpc.EntityId;
                                session.PrimaryCombatNpcEntityId = inRangeNpc.EntityId;
                                autoLockedTarget = true;
                            }
                            else if (!session.HasPlaintextPosition)
                            {
                                // Encrypted movement: player ran up to the active encounter while Anchor lagged behind.
                                float standDist = MathF.Min(effectiveRangeCm * 0.85f, isRangedOrMagic ? 800.0f : 190.0f);
                                float dxT = targetNpc.X - casterX;
                                float dyT = targetNpc.Y - casterY;
                                float distT = MathF.Sqrt((dxT * dxT) + (dyT * dyT));
                                if (distT > standDist && distT > 1.0f)
                                {
                                    float moveDist = distT - standDist;
                                    casterX += (dxT / distT) * moveDist;
                                    casterY += (dyT / distT) * moveDist;
                                    casterZ = EstimateSafeAnchorZ(session, casterX, casterY, targetNpc.Z);
                                    session.AnchorX = casterX;
                                    session.AnchorY = casterY;
                                    session.AnchorZ = casterZ;
                                }
                            }
                            else
                            {
                                rejectReason = $"OutOfRange (Dist={distanceCm:F1}cm > Allowed={effectiveRangeCm + allowedToleranceCm:F0}cm)";
                            }
                        }
                        else if (!session.HasPlaintextPosition)
                        {
                            // Encrypted movement: player walked toward their explicitly locked target while Anchor lagged behind;
                            // advance Anchor smoothly up to skill standoff instead of rejecting or hijacking target.
                            float standDist = MathF.Min(effectiveRangeCm * 0.85f, isRangedOrMagic ? 800.0f : 190.0f);
                            float dxT = targetNpc.X - casterX;
                            float dyT = targetNpc.Y - casterY;
                            float distT = MathF.Sqrt((dxT * dxT) + (dyT * dyT));
                            if (distT > standDist && distT > 1.0f)
                            {
                                float moveDist = distT - standDist;
                                casterX += (dxT / distT) * moveDist;
                                casterY += (dyT / distT) * moveDist;
                                casterZ = EstimateSafeAnchorZ(session, casterX, casterY, targetNpc.Z);
                                session.AnchorX = casterX;
                                session.AnchorY = casterY;
                                session.AnchorZ = casterZ;
                            }
                        }
                        else
                        {
                            rejectReason = $"OutOfRange (Dist={distanceCm:F1}cm > Allowed={effectiveRangeCm + allowedToleranceCm:F0}cm)";
                        }
                    }

                    casterHeading = ComputeWireHeading(targetNpc.X - casterX, targetNpc.Y - casterY);
                }
                else
                {
                    casterX = refX;
                    casterY = refY;
                    casterZ = session.HasPlaintextPosition ? session.Z : session.AnchorZ;
                    casterHeading = session.Heading;
                }
            }
            else
            {
                casterX = session.HasPlaintextPosition ? session.X : session.AnchorX;
                casterY = session.HasPlaintextPosition ? session.Y : session.AnchorY;
                casterZ = session.HasPlaintextPosition ? session.Z : session.AnchorZ;
                casterHeading = session.Heading;
            }

            DateTimeOffset earliestNextCastUtc = session.ActionLockUntilUtc > DateTimeOffset.MinValue
                ? session.ActionLockUntilUtc.AddMilliseconds(-ActionLockInputBufferMs)
                : DateTimeOffset.MinValue;

            // Enforce strict server-side animation lock (with 200ms input-buffer tail) so spam clicks never clip active swings.
            // Q Defense Block is an intentional retail cancel (verified 231357.pcapng [676], 25.7ms after swing start).
            // Allow hotbar skills (non-basic-attack) to weave/cancel an active basic-attack swing cleanly so UE4 never hangs on "Skill pending".
            bool activeIsBasicAttack =
                GreatswordLmbProfiles.Any(p => p.SkillHash == session.ActiveCastSkillHash) ||
                DaggerLmbProfiles.Any(p => p.SkillHash == session.ActiveCastSkillHash) ||
                (session.ZoneId != TutorialZoneId &&
                 session.ActiveCastSkillHash != 0u &&
                 session.ActiveCastSkillHash == _equipmentHandler.ResolveWeaponHotbarFromCatalog(
                     _equipmentHandler.ResolveEquippedWeaponCategory(session, activeWeaponSlot)).PrimeSkillId);
            bool canCancelAutoAttack = !isLmbAutoAttack &&
                (session.PendingPlayerHits.Count == 0 ||
                 (activeIsBasicAttack && (now - session.LastAutoAttackUtc) >= TimeSpan.FromMilliseconds(100)));
            if (!session.IsAlive)
            {
                rejectReason = "PlayerDead";
            }
            else if (profile.IsDefenseBlock && session.HasDefenseDisableAbnormal)
            {
                rejectReason = "DefenseDisabled";
            }
            else if (!profile.IsDefenseBlock && session.HasAttackDisableAbnormal)
            {
                rejectReason = "AttackDisabled";
            }
            else if (rejectReason is null && !profile.IsDefenseBlock && !canCancelAutoAttack && !isChargeRelease && now < earliestNextCastUtc)
            {
                rejectedByAnimationLock = true;
                rejectReason = $"AnimationLocked ({(earliestNextCastUtc - now).TotalMilliseconds:F0}ms remaining)";
            }
            else if (rejectReason is null && !session.NoCooldown && !profile.IsDefenseBlock && !isLmbAutoAttack && !isRmbCast && !isChargeRelease &&
                     !SkillCooldownTracker.IsGlobalCooldownReady(session, now, out double gcdRemMs))
            {
                rejectReason = $"GlobalCooldown ({gcdRemMs:F0}ms remaining)";
            }
            else if (rejectReason is null && !session.NoCooldown && !isLmbAutoAttack && !isChargeRelease &&
                     !SkillCooldownTracker.IsSkillReady(session, profile.SkillHash, now, out double cdRemMs))
            {
                rejectReason = $"OnCooldown ({cdRemMs:F0}ms remaining)";
            }
            else if (rejectReason is null && effectiveMpCost > 0 && session.CurrentMp < effectiveMpCost)
            {
                rejectReason = $"InsufficientMP (Have={session.CurrentMp}, Need={effectiveMpCost})";
            }
            else if (rejectReason is null && effectiveStaminaCost > 0 && session.CurrentStamina < effectiveStaminaCost)
            {
                rejectReason = $"InsufficientStamina (Have={session.CurrentStamina}, Need={effectiveStaminaCost})";
            }

            currentMp = session.CurrentMp;
            maxMp = session.MaxMp > 0 ? session.MaxMp : 450;
            currentStamina = session.CurrentStamina;

            if (rejectReason is not null)
            {
                castSeq = session.CastSequence;
                actionSlot3 = session.ActionSlotSequence;
            }
            else
            {
                autoCancelMorph = session.ZoneId != TutorialZoneId && session.IsMorphed;
                if (isChargeRelease && chargeReleaseSeq > 0)
                {
                    castSeq = chargeReleaseSeq;
                    actionSlot3 = chargeReleaseSlot3;
                }
                else
                {
                    castSeq = session.CastSequence += 6;
                    actionSlot3 = session.ActionSlotSequence += 2;
                }
                actorStateSeq = session.ActorStateSequence += 2;
                session.EncryptedStepsWithoutCast = 0;
                session.LastSkillCastUtc = now;
                if (forceHotbarSkill)
                {
                    session.LastHotbarTriggerUtc = now;
                }
                session.ActiveCastSkillHash = profile.SkillHash;
                session.ActiveCastSkillHashes.Add(profile.SkillHash);
                session.ActiveCastParentSkillId = profile.ParentSkillId;
                session.CurrentMp = Math.Max(0, session.CurrentMp - effectiveMpCost);
                session.CurrentStamina = Math.Max(0, session.CurrentStamina - effectiveStaminaCost);
                currentMp = session.CurrentMp;
                currentStamina = session.CurrentStamina;
                SkillCooldownTracker.RecordCooldown(
                    session,
                    profile.SkillHash,
                    effectiveCooldownMs,
                    profile.CooldownFeatureId,
                    resolvedSpec.GlobalCooldownMs,
                    isLmbAutoAttack,
                    profile.IsDefenseBlock,
                    now);

                if (requiredWeaponSlot >= 0 && requiredWeaponSlot != session.ActiveWeaponSlot &&
                    (requiredWeaponSlot == 0 || weaponSwapUnlocked))
                {
                    session.ActiveWeaponSlot = requiredWeaponSlot;
                    session.AutoAttackComboStep = 0;
                    activeWeaponSlot = requiredWeaponSlot;
                    activeWeaponCategory = _equipmentHandler.ResolveEquippedWeaponCategory(session, activeWeaponSlot);
                    uint swappedPrimeId = EquipmentAndWeaponHandler.ResolveActivePrimeSkillId(session, gameDataRepository);
                    activeAutoBaseId = swappedPrimeId != 0u
                        ? swappedPrimeId
                        : (activeWeaponSlot == 1 ? DaggerAutoBaseId : GreatswordAutoBaseId);
                    levelSummaryValue = activeWeaponSlot == 1 ? 804 : 3344;
                    tier = activeWeaponSlot == 1 ? 3 : 5;
                    autoSwappedWeapon = true;
                }

                if (isLmbAutoAttack)
                {
                    if (session.ZoneId == TutorialZoneId)
                    {
                        SkillCastProfile[] lmbChain = activeWeaponSlot == 1 ? DaggerLmbProfiles : GreatswordLmbProfiles;
                        int nextStep = (session.AutoAttackComboStep + 1) % lmbChain.Length;
                        session.AutoAttackComboStep = nextStep;
                        session.LastAutoAttackUtc = now;
                        nextComboVariantId = lmbChain[nextStep].SkillHash;
                    }
                    else if (activeWeaponCategory.Equals("Greatsword", StringComparison.OrdinalIgnoreCase))
                    {
                        int nextStep = (session.AutoAttackComboStep + 1) % GreatswordLmbProfiles.Length;
                        session.AutoAttackComboStep = nextStep;
                        session.LastAutoAttackUtc = now;
                        nextComboVariantId = GreatswordLmbProfiles[nextStep].SkillHash;
                    }
                    else if (activeWeaponCategory.Equals("Longbow", StringComparison.OrdinalIgnoreCase))
                    {
                        int nextStep = (session.AutoAttackComboStep + 1) % DaggerLmbProfiles.Length;
                        session.AutoAttackComboStep = nextStep;
                        session.LastAutoAttackUtc = now;
                        nextComboVariantId = DaggerLmbProfiles[nextStep].SkillHash;
                    }
                    else
                    {
                        session.LastAutoAttackUtc = now;
                        nextComboVariantId = profile.SkillHash;
                    }
                }

                SkillDefinition? registeredDef = SkillDefinitionRegistry.Default.TryGet(profile.SkillHash);
                if (registeredDef is not null)
                {
                    SkillEffectProcessor.ApplyCastEffects(session, registeredDef.Effects, now);
                    if (!isLmbAutoAttack && !profile.IsDefenseBlock)
                    {
                        SkillChainTracker.OnActiveSkillCast(session, SkillDefinitionRegistry.Default, profile.SkillHash, now);
                    }
                }

                int animationLockMs = CombatMath.ComputeActionLockMs(
                    profile.IsDefenseBlock,
                    isLmbAutoAttack,
                    resolvedSpec.AnimationDurationMs,
                    resolvedSpec.CastTimeMs,
                    profile.AnimationLockMs);
                if (profile.IsDefenseBlock)
                {
                    // Verified 231357.pcapng [684]: Q defense block resets LMB combo chain back to Hit 0.
                    SkillChainTracker.ResetBasicChain(session);
                    session.BlockActiveUntilUtc = now.AddSeconds(2.5);
                    session.ActionLockUntilUtc = now.AddMilliseconds(animationLockMs);
                    session.PendingCastEndAtUtc = now.AddMilliseconds(animationLockMs);
                }
                else
                {
                    if (!session.InCombatStance)
                    {
                        session.InCombatStance = true;
                        emitCombatStance = true;
                    }

                    SkillAreaSpec areaSpec = registeredDef?.Area ?? new SkillAreaSpec(
                        SkillAreaShape.SingleTarget,
                        RadiusOrLengthCm: effectiveRangeCm > 0 ? effectiveRangeCm : 350f,
                        WidthOrAngle: 0f,
                        MaxTargets: 1);

                    List<NpcRuntimeState> hitTargets = SkillAreaResolver.ResolveTargets(
                        session,
                        areaSpec,
                        targetNpc,
                        casterX,
                        casterY,
                        casterHeading);
                    hitTargets.RemoveAll(n => !n.IsHostile);

                    if (hitTargets.Count > 0)
                    {
                        targetNpc ??= hitTargets[0];
                        int impactDelayMs = resolvedSpec.HitFrameMs > 0
                            ? resolvedSpec.HitFrameMs
                            : Math.Max(120, profile.ImpactDelayMs);
                        int effectiveHitTimeMs = resolvedSpec.HitTimeMs > 0
                            ? resolvedSpec.HitTimeMs
                            : profile.HitTimeMs;
                        int lastHitLandMs = impactDelayMs;

                        WorldTemplateCatalog? catalog = gameDataRepository?.CachedCatalog;
                        SkillTemplateEntity? skillTpl = null;
                        SkillEffectEntity? skillEff = null;
                        int wireSkillKey = unchecked((int)profile.SkillHash);
                        int parentSkillKey = unchecked((int)profile.ParentSkillId);
                        if (catalog is not null)
                        {
                            if (!catalog.Skills.TryGetValue(wireSkillKey, out skillTpl) && parentSkillKey != 0)
                            {
                                catalog.Skills.TryGetValue(parentSkillKey, out skillTpl);
                            }

                            if (catalog.SkillEffects is not null &&
                                !catalog.SkillEffects.TryGetValue(wireSkillKey, out skillEff) && parentSkillKey != 0)
                            {
                                catalog.SkillEffects.TryGetValue(parentSkillKey, out skillEff);
                            }
                        }

                        string? damageWeaponType = skillTpl?.WeaponType;
                        if (session.ZoneId != TutorialZoneId)
                        {
                            string equippedWeapon = _equipmentHandler.ResolveEquippedWeaponCategory(session, activeWeaponSlot);
                            if (!string.IsNullOrWhiteSpace(equippedWeapon))
                            {
                                damageWeaponType = equippedWeapon;
                            }
                        }

                        DamageType damageType = CombatDamageCalculator.InferDamageType(damageWeaponType, activeWeaponSlot);
                        CombatantStats attackerStats = CombatantStats.ForPlayer(session, damageType);
                        float avgWeaponBase = (attackerStats.MinDamage + attackerStats.MaxDamage) * 0.5f;
                        SkillPotency skillPotency = CombatDamageCalculator.ResolveSkillPotency(
                            skillTpl,
                            skillEff,
                            profile.PerHitDamage,
                            damageType,
                            avgWeaponBase);

                        for (int targetIdx = 0; targetIdx < hitTargets.Count; targetIdx++)
                        {
                            NpcRuntimeState victim = hitTargets[targetIdx];
                            victim.IsAggroed = true;
                            NpcTemplateEntity? npcTpl = null;
                            catalog?.Npcs.TryGetValue(victim.NpcTemplateId, out npcTpl);
                            CombatantStats defenderStats = CombatantStats.ForNpc(victim, npcTpl);
                            float distToVictim = MathF.Sqrt(((victim.X - casterX) * (victim.X - casterX)) + ((victim.Y - casterY) * (victim.Y - casterY)));
                            int flightMs = areaSpec.FlightMs(distToVictim);

                            for (int hitIndex = 0; hitIndex < profile.HitCount; hitIndex++)
                            {
                                // Keep all 3 Valiant Brawl hits on 1912351328u (matching the single 0x12344474 cast start)
                                // so UE4 never receives orphaned 1912482400u/1910516320u 0x1234446E/0x12344A7F frames
                                // without matching 0x12344474/0x1234443B (which locked skills + WASD in 212148.log +8265ms).
                                bool isValiantBrawlChain = profile.SkillHash == 1912351328u && profile.HitCount == 3;
                                uint hitSkillHash = profile.SkillHash;
                                uint hitEffectId = isValiantBrawlChain && hitIndex == 2
                                    ? 1905880654u
                                    : profile.EffectId;
                                int hitReactionFlags = isValiantBrawlChain
                                    ? hitIndex switch { 1 => 168, 2 => 36, _ => 50 }
                                    : profile.ReactionFlags;
                                int hitTimeForRow = isValiantBrawlChain && hitIndex == 2
                                    ? 598
                                    : effectiveHitTimeMs;
                                int hitLandMs = isValiantBrawlChain
                                    ? (hitIndex switch { 0 => 130, 1 => 475, _ => 985 }) + flightMs
                                    : CombatMath.ComputeHitLandMs(impactDelayMs, hitIndex) + flightMs;
                                lastHitLandMs = Math.Max(lastHitLandMs, hitLandMs);
                                DamageCalculationResult rolled = CombatDamageCalculator.CalculateHit(
                                    new DamageRollInput(
                                        Attacker: attackerStats,
                                        Defender: defenderStats,
                                        Skill: skillPotency,
                                        DefaultReactionFlags: hitReactionFlags,
                                        DefaultEffectId: hitEffectId,
                                        DefaultSkillHash: hitSkillHash,
                                        DefenderCurrentHp: victim.CurrentHp));

                                session.PendingPlayerHits.Add(new PendingPlayerSkillImpact
                                {
                                    ExecSyncDueAtUtc = now.AddMilliseconds(Math.Max(60, hitLandMs / 2)),
                                    DueAtUtc = now.AddMilliseconds(hitLandMs),
                                    TargetEntityId = victim.EntityId,
                                    CastSequence = castSeq,
                                    ActionSlot3 = actionSlot3,
                                    SkillHash = hitSkillHash,
                                    EffectId = hitEffectId,
                                    RawDamage = rolled.RawDamage,
                                    IsCritical = rolled.IsCritical,
                                    IsGlancing = rolled.IsGlancing,
                                    IsHeavyAttack = rolled.IsHeavyAttack,
                                    IsEvaded = rolled.IsEvaded,
                                    HitCount = rolled.HitCount,
                                    Flag21 = rolled.Flag21,
                                    HitTimeMs = hitTimeForRow,
                                    ReactionFlags = rolled.ReactionFlags,
                                    CooldownFeatureId = profile.CooldownFeatureId,
                                    IsFinalHitOfCast = targetIdx == hitTargets.Count - 1 && hitIndex == profile.HitCount - 1
                                });
                            }
                        }

                        session.PendingPlayerHits.Sort((a, b) => a.DueAtUtc.CompareTo(b.DueAtUtc));

                        // Sync action lock and cast-end clear cleanly right after the hit lands so skills never stall on "skill pending".
                        int swingEndMs = Math.Clamp(lastHitLandMs + 220, 450, animationLockMs);
                        session.ActionLockUntilUtc = now.AddMilliseconds(swingEndMs);
                        session.PendingCastEndAtUtc = now.AddMilliseconds(Math.Max(lastHitLandMs + 160, swingEndMs - 60));
                    }
                    else
                    {
                        session.ActionLockUntilUtc = now.AddMilliseconds(animationLockMs);
                        session.PendingCastEndAtUtc = now.AddMilliseconds(animationLockMs);
                    }
                }
            }
        }

        if (rejectReason is not null)
        {
            if (rejectedByAnimationLock)
            {
                // For LMB basic-attack spam or sub-25ms double-tap spam during an active swing, ignore silently.
                // For intentional hotbar clicks (>=25ms after a prior cast, e.g. 204642.log +19765ms at 38ms),
                // emit clean skill-end (Flag2=0) for both variant + parent hash so UE4 never hangs on "Skill pending".
                if (!isLmbAutoAttack && !profile.IsDefenseBlock && (now - session.LastSkillCastUtc) >= TimeSpan.FromMilliseconds(25))
                {
                    outboundWriter.TryWrite(new RawPacketFrame(
                        WorldOpcodes.ZoneSkillInstanceEndNotifyS2C,
                        new ZoneSkillInstanceEndNotify { InstanceHash = profile.SkillHash, Flag2 = 0 }.ToByteArray()));
                    if (profile.ParentSkillId != 0u && profile.ParentSkillId != profile.SkillHash)
                    {
                        outboundWriter.TryWrite(new RawPacketFrame(
                            WorldOpcodes.ZoneSkillInstanceEndNotifyS2C,
                            new ZoneSkillInstanceEndNotify { InstanceHash = profile.ParentSkillId, Flag2 = 0 }.ToByteArray()));
                    }

                    outboundWriter.TryWrite(new RawPacketFrame(
                        WorldOpcodes.ZoneSkillCastEndNotifyS2C,
                        new ZoneSkillCastEndNotify { EntityId = session.EntityId, Flag2 = 0 }.ToByteArray()));
                }

                logger.LogDebug(
                    "World [C2S] SkillCast IGNORED ({Reason}, Skill=0x{Skill:X8}) -> Target={Target} on session {SessionId}.",
                    rejectReason,
                    profile.SkillHash,
                    targetNpc?.EntityId ?? 0UL,
                    session.SessionId);
                return true;
            }

            // Emit clean skill-end for BOTH the rejected skill hash and active auto-attack (Flag2=0 omitted -> clears "Skill pending") + input-control unlock.
            outboundWriter.TryWrite(new RawPacketFrame(
                WorldOpcodes.ZoneSkillInstanceEndNotifyS2C,
                new ZoneSkillInstanceEndNotify { InstanceHash = profile.SkillHash, Flag2 = 0 }.ToByteArray()));
            if (profile.SkillHash != activeAutoBaseId)
            {
                outboundWriter.TryWrite(new RawPacketFrame(
                    WorldOpcodes.ZoneSkillInstanceEndNotifyS2C,
                    new ZoneSkillInstanceEndNotify { InstanceHash = activeAutoBaseId, Flag2 = 0 }.ToByteArray()));
            }

            outboundWriter.TryWrite(new RawPacketFrame(
                WorldOpcodes.ZoneSkillCastEndNotifyS2C,
                new ZoneSkillCastEndNotify { EntityId = session.EntityId, Flag2 = 0 }.ToByteArray()));
            outboundWriter.TryWrite(new RawPacketFrame(
                WorldOpcodes.ZonePlayerStatsUpdateS2C,
                new ZonePlayerStatsUpdate
                {
                    Delta = new ZonePlayerStatsDelta
                    {
                        CurrentMp = new ZoneStatIntValue { Value = currentMp },
                        CurrentStamina = new ZoneStatIntValue { Value = currentStamina },
                        LevelSummary = new ZonePlayerLevelSummary
                        {
                            Summary = new ZonePlayerLevelValue { Id = 12, Value = levelSummaryValue },
                            Tier = tier
                        },
                        Entries =
                        {
                            new ZoneStatEntry { StatId = 28, BaseValue = maxMp, TotalValue = maxMp }
                        }
                    },
                    UnknownField2 = ByteString.Empty
                }.ToByteArray()));
            outboundWriter.TryWrite(new RawPacketFrame(
                WorldOpcodes.ZoneInputControlNotifyS2C,
                new ZoneInputControlNotify { UnknownField2 = 1 }.ToByteArray()));

            logger.LogInformation(
                "World [C2S] SkillCast REJECTED ({Reason}, Skill=0x{Skill:X8}) -> Target={Target} on session {SessionId}.",
                rejectReason,
                profile.SkillHash,
                targetNpc?.EntityId ?? 0UL,
                session.SessionId);
            return true;
        }

        if (autoCancelMorph)
        {
            HandleMorphCancel(session, outboundWriter);
        }

        if (autoSwappedWeapon)
        {
            _equipmentHandler.EmitWeaponSwapBatch(session, activeWeaponSlot, outboundWriter, now);
        }

        if (autoLockedTarget && targetNpc is not null)
        {
            outboundWriter.TryWrite(new RawPacketFrame(
                WorldOpcodes.ZoneTargetSelectNotifyS2C,
                new ZoneTargetSelectNotify
                {
                    SourceEntityId = session.EntityId,
                    TargetEntityId = targetNpc.EntityId,
                    Mode3 = 2,
                    OwnerEntityId = session.EntityId,
                    Mode5 = 2
                }.ToByteArray()));
        }

        if (emitCombatStance)
        {
            outboundWriter.TryWrite(new RawPacketFrame(
                WorldOpcodes.ZoneTargetRelationNotifyS2C,
                new ZoneTargetRelationNotify
                {
                    EntityId = session.EntityId,
                    Flag2 = 2
                }.ToByteArray()));
        }

        var timestamp = new GateTimestamp
        {
            Seconds = now.ToUnixTimeSeconds(),
            Nanos = (int)((now.Ticks % TimeSpan.TicksPerSecond) * 100)
        };

        if (casterX == 0.0f && casterY == 0.0f && casterZ == 0.0f)
        {
            casterX = session.X;
            casterY = session.Y;
            casterZ = session.Z;
        }

        // Guard against out-of-bounds or below-map Transform coordinates on Q Defense Block / encrypted-position casts
        // so UE4 never teleports the caster under the terrain when applying 0x12344474.
        if (_floorGrid.TryResolveFloorZ(session.ZoneId, casterX, casterY, casterZ, maxDeltaZ: 250.0f, out float safeFloorZ))
        {
            if (casterZ < safeFloorZ - 20.0f)
            {
                casterZ = safeFloorZ + 10.0f;
            }
        }
        else if (profile.IsDefenseBlock && !session.HasPlaintextPosition && (session.X != 0.0f || session.Y != 0.0f))
        {
            casterX = session.X;
            casterY = session.Y;
            casterZ = session.Z;
        }

        if (profile.IsDefenseBlock && casterZ < session.Z - 200.0f && session.Z != 0.0f)
        {
            casterZ = session.Z;
        }

        double aimRad = (casterHeading * Math.PI) / 65536.0;
        // Stationary Q Defense Block (Iron Point Parry / Overtaker) MUST keep PositionOnly == Transform (zero offset)
        // and never overwrite or translate the player's (X, Y, Z) coordinates.
        float aimX = profile.IsDefenseBlock
            ? casterX
            : (targetNpc is not null ? targetNpc.X : casterX + (MathF.Cos((float)aimRad) * 400.0f));
        float aimY = profile.IsDefenseBlock
            ? casterY
            : (targetNpc is not null ? targetNpc.Y : casterY + (MathF.Sin((float)aimRad) * 400.0f));
        float aimZ = profile.IsDefenseBlock
            ? casterZ
            : (targetNpc is not null ? targetNpc.Z : casterZ);
        ZoneDashMotion? dashMotion = null;

        if (isDashSkill && !profile.IsDefenseBlock && (targetNpc is not null || session.HasPlaintextPosition))
        {
            // Verified 231357.pcapng [646]/[974]/[2073] & 204642.log (+19727ms):
            // Precision Dash (1911937964u) MUST emit #10 DashMotion (270ms) so UE4 executes the dash and exits
            // its ability state cleanly (omitting #10 when HasPlaintextPosition==false leaves UE4 stuck in "Skill pending").
            // When targetNpc is present, ApplyDashMovement targets targetNpc's standoff directly so it never slingshots backwards.
            (float destX, float destY, float destZ, ZoneDashMotion motion) = SkillExecutionEngine.ApplyDashMovement(
                session,
                resolvedSpec,
                casterX,
                casterY,
                casterZ,
                casterHeading,
                targetNpc,
                EstimateSafeAnchorZ,
                now,
                _floorGrid);
            aimX = destX;
            aimY = destY;
            aimZ = destZ;
            dashMotion = motion;
            if (!session.HasPlaintextPosition &&
                _floorGrid.HasCoverageNear(session.ZoneId, casterX, casterY) &&
                !_floorGrid.IsOnWalkableFloor(session.ZoneId, casterX, casterY, 280.0f, out _))
            {
                // Never emit an off-navmesh #7 Transform in 0x12344474 when encrypted anchor drifted.
                casterX = destX;
                casterY = destY;
                casterZ = destZ;
            }
        }

        // Verified in 231357.pcapng (100% of 0x12344474 frames) and 135442.log:
        // Field #7 (Transform) MUST always be populated with valid world coordinates; omitting #7 causes UE4 to
        // deserialize default (0, 0, 0) and teleport the caster to world origin.
        // For dash/charge skills (Precision Dash 1911937964, [646]/[974]/[2073]), #10 (DashMotion) carries the
        // 270ms destination transform and #9 OwnerOrFlag=1 so UE4 dashes forward instead of snapping back to #7.
        var skillStart = new ZoneEntityCombatStateNotify
        {
            EntityId = session.EntityId,
            Sequence = castSeq,
            ActionSlot3 = actionSlot3,
            StateHash = profile.SkillHash,
            TimerA = (!profile.IsDefenseBlock && resolvedSpec.TimerAMs > 0) ? resolvedSpec.TimerAMs : profile.TimerA,
            TimerB = profile.TimerB,
            Transform = new WorldTransform
            {
                Position = new WorldVector3 { X = casterX, Y = casterY, Z = casterZ },
                Heading = casterHeading
            },
            PositionOnly = new WorldTransform
            {
                Position = new WorldVector3 { X = aimX, Y = aimY, Z = aimZ }
            },
            OwnerOrFlag = profile.IsDefenseBlock || isDashSkill || targetNpc is null ? 1UL : targetNpc.EntityId,
            DashMotion = dashMotion,
            ServerTime = timestamp
        };

        if (profile.IsDefenseBlock)
        {
            skillStart.AliveFlag = 1;
        }

        int resolvedCastMs = resolvedSpec.CastTimeMs > 0 ? resolvedSpec.CastTimeMs : skillStart.TimerA;
        int resolvedHitFrameMs = resolvedSpec.HitFrameMs > 0 ? resolvedSpec.HitFrameMs : Math.Max(120, profile.ImpactDelayMs);
        uint castOpcode = forceRmbSkill ? WorldOpcodes.ZoneSkillTriggerC2S : WorldOpcodes.ZoneActionOrSkillCastC2S;
        int loggedComboIndex = isLmbAutoAttack
            ? (session.AutoAttackComboStep == 0 ? (activeWeaponSlot == 1 ? 2 : 3) : session.AutoAttackComboStep - 1)
            : -1;
        logger.LogInformation(
            "[SkillTiming] Opcode=0x{Opcode:X8} Skill=0x{SkillHash:X8} Status={Status} Source={Source} ComboIndex={ComboIndex} CastMs={CastMs} HitFrameMs={HitFrameMs} TimerA={TimerA} TimerB={TimerB}",
            castOpcode,
            profile.SkillHash,
            resolvedSpec.CatalogHit ? "CatalogHit" : "FallbackMiss",
            resolvedSpec.TimingSource,
            loggedComboIndex,
            resolvedCastMs,
            resolvedHitFrameMs,
            skillStart.TimerA,
            skillStart.TimerB);

        var mpDelta = new ZonePlayerStatsUpdate
        {
            Delta = new ZonePlayerStatsDelta
            {
                CurrentMp = new ZoneStatIntValue { Value = currentMp },
                CurrentStamina = new ZoneStatIntValue { Value = currentStamina },
                LevelSummary = new ZonePlayerLevelSummary
                {
                    Summary = new ZonePlayerLevelValue { Id = 12, Value = levelSummaryValue },
                    Tier = tier
                },
                Entries =
                {
                    new ZoneStatEntry { StatId = 28, BaseValue = maxMp, TotalValue = maxMp }
                }
            },
            UnknownField2 = ByteString.Empty
        };

        outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.ZoneEntityCombatStateNotifyS2C, skillStart.ToByteArray()));
        // Verified 110200.pcapng: 0x12346F72 DurationMs / RemainingMs are zigzag-encoded (2 * realMs) on the wire.
        // Never emit hotbar cooldown sweeps for 0-MP basic attacks.
        if (!isLmbAutoAttack && profile.CooldownFeatureId > 0 && effectiveCooldownMs > 0)
        {
            int wireCooldownMs = effectiveCooldownMs * 2;
            outboundWriter.TryWrite(new RawPacketFrame(
                WorldOpcodes.ZoneFeatureUnlockNotifyS2C,
                new ZoneTutorialFeatureUnlockNotify
                {
                    Entries =
                    {
                        new ZoneFeatureUnlockEntry
                        {
                            FeatureId = profile.CooldownFeatureId,
                            DurationMs = wireCooldownMs,
                            RemainingMs = wireCooldownMs
                        }
                    }
                }.ToByteArray()));
        }

        outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.ZonePlayerStatsUpdateS2C, mpDelta.ToByteArray()));

        // Verified 110200.pcapng [280..289]: Valiant Brawl and standard active skills NEVER emit 0x12344A7B (1881241310u).
        // Only Precision Dash (isDashSkill, 231357.pcapng [649]/[977]/[2076]) emits the dash actor montage state.
        if (isDashSkill && !profile.IsDefenseBlock && !isLmbAutoAttack)
        {
            int prevMontageSeq;
            uint prevMontageSlot;
            lock (session.SyncRoot)
            {
                prevMontageSeq = session.ActiveCastMontageSeq;
                prevMontageSlot = session.ActiveCastMontageSlotType;
                session.ActiveCastMontageSeq = actorStateSeq;
                session.ActiveCastMontageSlotType = (uint)castSeq;
            }

            if (prevMontageSeq > 0)
            {
                outboundWriter.TryWrite(new RawPacketFrame(
                    WorldOpcodes.ZoneActorStateRemoveNotifyS2C,
                    new ZoneActorStateRemoveNotify
                    {
                        StateHash = 1881241310u,
                        EntityId = session.EntityId,
                        SlotType = prevMontageSlot > 0 ? prevMontageSlot : 44u,
                        TargetEntityId = session.EntityId,
                        Sequence = prevMontageSeq,
                        Flag6 = 1
                    }.ToByteArray()));
            }

            // Verified active-skill actor combat montage state ([649], [977], [2076] in 231357.pcapng).
            outboundWriter.TryWrite(new RawPacketFrame(
                WorldOpcodes.ZoneActorStateNotifyS2C,
                new ZoneActorStateNotify
                {
                    StateHash = 1881241310u,
                    EntityId = session.EntityId,
                    SlotType = (uint)castSeq,
                    TargetEntityId = session.EntityId,
                    StateFlagA = 6000,
                    StateFlagB = 6000,
                    LifeMode = 2,
                    Sequence = actorStateSeq,
                    ParentHash = profile.SkillHash,
                    ActorFlags = 2
                }.ToByteArray()));
        }

        if (profile.IsDefenseBlock)
        {
            var blockFeatures = new ZoneTutorialFeatureUnlockNotify
            {
                Entries =
                {
                    new ZoneFeatureUnlockEntry { FeatureId = 118, DurationMs = 2000, RemainingMs = 2000 },
                    new ZoneFeatureUnlockEntry { FeatureId = 8000, DurationMs = 1000, RemainingMs = 1000 },
                    new ZoneFeatureUnlockEntry { FeatureId = 8002, DurationMs = 1000, RemainingMs = 1000 },
                    new ZoneFeatureUnlockEntry { FeatureId = 8004, DurationMs = 1000, RemainingMs = 1000 },
                    new ZoneFeatureUnlockEntry { FeatureId = 8006, DurationMs = 1000, RemainingMs = 1000 }
                }
            };
            outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.ZoneFeatureUnlockNotifyS2C, blockFeatures.ToByteArray()));
        }

        if (isLmbAutoAttack && nextComboVariantId != 0)
        {
            outboundWriter.TryWrite(new RawPacketFrame(
                WorldOpcodes.ZoneActiveSkillBarNotifyS2C,
                new ZoneActiveSkillBarNotify
                {
                    PresetId = 1,
                    Entries =
                    {
                        new ZoneActiveSkillEntry
                        {
                            SkillId = activeAutoBaseId,
                            EquippedVariantOrFlag = nextComboVariantId,
                            UnknownField3 = 1
                        }
                    }
                }.ToByteArray()));
        }

        logger.LogInformation(
            "World [C2S] SkillCast (0x{Req:X8}, {Len}B, Seq={Seq}, Skill=0x{Skill:X8}, Block={IsBlock}, Swap={AutoSwap}, MpCost={MpCost}, StamCost={StamCost}, MP={Mp}/{MaxMp}, Stam={Stam}/{MaxStam}) -> Target={Target} on session {SessionId}.",
            sourceOpcode,
            payload.Length,
            castSeq,
            profile.SkillHash,
            profile.IsDefenseBlock,
            autoSwappedWeapon,
            effectiveMpCost,
            effectiveStaminaCost,
            currentMp,
            session.MaxMp,
            currentStamina,
            session.MaxStamina,
            targetNpc?.EntityId ?? 0UL,
            session.SessionId);
        return true;
    }


    private SkillCastProfile ResolveDefenseCastProfile(WorldSessionState session)
    {
        WeaponDefenseSkillBinding activeBinding = _equipmentHandler.ResolveActiveDefenseBinding(session);
        if (activeBinding.ActiveVariantSkillId != 0u)
        {
            return BlockSkillProfile with
            {
                SkillHash = activeBinding.ActiveVariantSkillId,
                ParentSkillId = activeBinding.BaseSkillId,
                WeaponSlot = session.ActiveWeaponSlot
            };
        }

        if (session.ZoneId != TutorialZoneId)
        {
            string equipped = _equipmentHandler.ResolveEquippedWeaponCategory(session, session.ActiveWeaponSlot);
            (_, _, uint defId) = _equipmentHandler.ResolveWeaponHotbarFromCatalog(equipped);
            if (defId != 0u)
            {
                return BlockSkillProfile with
                {
                    SkillHash = defId,
                    ParentSkillId = defId,
                    WeaponSlot = session.ActiveWeaponSlot
                };
            }
        }

        // Longbow (1926003110u, Overtaker) active variant wire ID is unverified; fall back to verified Greatsword
        // Iron Point Parry (1926432504u -> 1936926228u) with WeaponSlot=0 so HandleSkillCast auto-swaps cleanly.
        return BlockSkillProfile;
    }


    private (int MpCost, int StaminaCost, int RangeCm, int CooldownMs, int WeaponSlot) ResolveEffectiveSkillSpec(
        WorldSessionState session,
        SkillCastProfile profile)
    {
        SkillTemplateEntity? tpl = null;
        IReadOnlyDictionary<int, SkillTemplateEntity>? skillSource =
            session.SkillTemplates.Count > 0
                ? session.SkillTemplates
                : gameDataRepository?.CachedCatalog?.Skills;

        if (skillSource is { Count: > 0 })
        {
            int hashKey = unchecked((int)profile.SkillHash);
            int halfHashKey = unchecked((int)(profile.SkillHash >> 1));
            int parentKey = unchecked((int)profile.ParentSkillId);
            int halfParentKey = unchecked((int)(profile.ParentSkillId >> 1));

            if (!skillSource.TryGetValue(hashKey, out tpl) &&
                (profile.ParentSkillId == 0 || !skillSource.TryGetValue(parentKey, out tpl)) &&
                !skillSource.TryGetValue(halfHashKey, out tpl) &&
                profile.ParentSkillId != 0)
            {
                skillSource.TryGetValue(halfParentKey, out tpl);
            }
        }

        SkillSetComboMetadata? comboMeta = null;
        if (gameDataRepository?.CachedCatalog?.SkillSetCombos is { Count: > 0 } combos)
        {
            if (!combos.TryGetValue(profile.ParentSkillId, out comboMeta))
            {
                combos.TryGetValue(profile.SkillHash, out comboMeta);
            }
        }

        int rawMpCost = tpl is { ManaCost: > 0 }
            ? (tpl.ManaCost > 500 ? tpl.ManaCost / 10 : tpl.ManaCost)
            : (comboMeta is { IsBasicAttack: true } ? 0 : profile.MpCost);
        int mpCost = rawMpCost > 0 && session.MaxMp > 0 && session.MaxMp < 3000
            ? Math.Max(8, (int)Math.Round(rawMpCost * (session.MaxMp / 3000.0)))
            : rawMpCost;
        int staminaCost = profile.StaminaCost;
        int rangeCm = tpl is { RangeCm: > 0 }
            ? (tpl.RangeCm <= 50 ? tpl.RangeCm * 100 : tpl.RangeCm)
            : profile.RangeCm;
        int cooldownMs = tpl is { CooldownMs: > 0 } ? tpl.CooldownMs : profile.CooldownMs;

        int weaponSlot = profile.WeaponSlot;
        string weaponType = !string.IsNullOrWhiteSpace(tpl?.WeaponType)
            ? tpl.WeaponType
            : (comboMeta?.WeaponType ?? string.Empty);
        if (!string.IsNullOrWhiteSpace(weaponType))
        {
            string slot0Cat = _equipmentHandler.ResolveEquippedWeaponCategory(session, 0);
            string slot1Cat = _equipmentHandler.ResolveEquippedWeaponCategory(session, 1);
            weaponSlot = LibertyCore.World.OpenWorld.OpenWorldRpgService.ResolveWeaponSlotForType(
                weaponType, slot0Cat, slot1Cat, weaponSlot);
        }

        return (mpCost, staminaCost, rangeCm, cooldownMs, weaponSlot);
    }

    private SkillCastProfile ResolveOpenWorldWeaponProfile(
        WorldSessionState session,
        int activeWeaponSlot,
        bool isLmbAutoAttack,
        SkillCastProfile fallback)
    {
        if (session.ZoneId == TutorialZoneId)
        {
            return fallback;
        }

        string equipped = _equipmentHandler.ResolveEquippedWeaponCategory(session, activeWeaponSlot);
        int rmbFeatureId = activeWeaponSlot == 1 ? 152 : 120;
        if (equipped.Equals("Greatsword", StringComparison.OrdinalIgnoreCase))
        {
            if (activeWeaponSlot == 0)
            {
                return fallback;
            }

            return isLmbAutoAttack
                ? GreatswordLmbProfiles[session.AutoAttackComboStep % GreatswordLmbProfiles.Length] with { WeaponSlot = 1 }
                : PrimaryRmbSkillProfile with { WeaponSlot = 1, CooldownFeatureId = rmbFeatureId };
        }

        if (equipped.Equals("Longbow", StringComparison.OrdinalIgnoreCase))
        {
            if (activeWeaponSlot == 1)
            {
                return fallback;
            }

            return isLmbAutoAttack
                ? DaggerLmbProfiles[session.AutoAttackComboStep % DaggerLmbProfiles.Length] with { WeaponSlot = 0 }
                : SecondaryRmbSkillProfile with { WeaponSlot = 0, CooldownFeatureId = rmbFeatureId };
        }

        (uint primeId, List<uint> buttons, _) = _equipmentHandler.ResolveWeaponHotbarFromCatalog(equipped);
        DamageType dmgType = CombatDamageCalculator.InferDamageType(equipped, activeWeaponSlot);
        int rangeCm = dmgType == DamageType.Melee ? 350 : 1450;

        if (isLmbAutoAttack && primeId != 0u)
        {
            return fallback with { SkillHash = primeId, ParentSkillId = primeId, WeaponSlot = activeWeaponSlot, RangeCm = rangeCm };
        }

        if (!isLmbAutoAttack && buttons.Count > 0)
        {
            SkillCastProfile baseProfile = dmgType == DamageType.Melee
                ? PrimaryRmbSkillProfile with { HitCount = 1 }
                : SecondaryRmbSkillProfile;
            return baseProfile with
            {
                SkillHash = buttons[0],
                ParentSkillId = buttons[0],
                WeaponSlot = activeWeaponSlot,
                RangeCm = rangeCm,
                CooldownFeatureId = rmbFeatureId
            };
        }

        return fallback;
    }

    private SkillCastProfile[]? ResolveOpenWorldHotbarPool(WorldSessionState session, int activeWeaponSlot)
    {
        if (session.ZoneId == TutorialZoneId)
        {
            return null;
        }

        string equipped = _equipmentHandler.ResolveEquippedWeaponCategory(session, activeWeaponSlot);
        if ((activeWeaponSlot == 0 && equipped.Equals("Greatsword", StringComparison.OrdinalIgnoreCase)) ||
            (activeWeaponSlot == 1 && equipped.Equals("Longbow", StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        int[] slotFeatureIds = activeWeaponSlot == 1 ? [152, 142, 140, 148] : [120, 122, 124, 128];
        if (equipped.Equals("Greatsword", StringComparison.OrdinalIgnoreCase) && activeWeaponSlot == 1)
        {
            return StarterHotbarProfiles
                .Where(p => p.WeaponSlot == 0)
                .Select((p, idx) => p with { WeaponSlot = 1, CooldownFeatureId = slotFeatureIds[idx % slotFeatureIds.Length] })
                .ToArray();
        }

        if (equipped.Equals("Longbow", StringComparison.OrdinalIgnoreCase) && activeWeaponSlot == 0)
        {
            return StarterHotbarProfiles
                .Where(p => p.WeaponSlot == 1)
                .Select((p, idx) => p with { WeaponSlot = 0, CooldownFeatureId = slotFeatureIds[idx % slotFeatureIds.Length] })
                .ToArray();
        }

        (_, List<uint> buttons, _) = _equipmentHandler.ResolveWeaponHotbarFromCatalog(equipped);
        if (buttons.Count == 0)
        {
            return null;
        }

        DamageType dmgType = CombatDamageCalculator.InferDamageType(equipped, activeWeaponSlot);
        int rangeCm = dmgType == DamageType.Melee ? 350 : 1450;
        SkillCastProfile baseProfile = dmgType == DamageType.Melee
            ? PrimaryRmbSkillProfile with { HitCount = 1 }
            : SecondaryRmbSkillProfile;

        return buttons
            .Select((btnId, idx) => baseProfile with
            {
                SkillHash = btnId,
                ParentSkillId = btnId,
                WeaponSlot = activeWeaponSlot,
                RangeCm = rangeCm,
                CooldownFeatureId = slotFeatureIds[idx % slotFeatureIds.Length]
            })
            .ToArray();
    }
}
