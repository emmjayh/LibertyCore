using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;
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
        // Verified live decrypted payloads (2026-12-15): C2S 0x12346F23 is ZoneTargetSelectRequest
        // (#1 = target entity id; 5B 08C088EB0C = 26920000, 5B 08C288EB0C = 26920002, 2B 0801 = 1 clear).
        if (!TryParseProto(payload.Span, ZoneTargetSelectRequest.Parser, out ZoneTargetSelectRequest? request))
        {
            logger.LogDebug(
                "World [C2S] TargetSelect (0x{Req:X8}, {Len}B) ignored: undecodable payload on session {SessionId}.",
                WorldOpcodes.ZoneTargetSelectC2S,
                payload.Length,
                session.SessionId);
            return true;
        }

        ulong selectedTargetId = request.TargetEntityId;
        bool clearing = selectedTargetId <= 1;
        lock (session.SyncRoot)
        {
            if (!clearing)
            {
                session.CurrentTargetEntityId = selectedTargetId;
                bool selectedIsHostile = !session.SpawnedNpcs.TryGetValue(selectedTargetId, out NpcRuntimeState? selectedNpc) || selectedNpc.IsHostile;
                if (selectedIsHostile)
                {
                    session.PrimaryCombatNpcEntityId = selectedTargetId;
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
        // Verified live decrypted payloads (2026-12-15): C2S 0x12344457 is ZoneSkillTriggerRequest
        // (#1 = basic-attack SkillSet base hash; observed 0x7100F280 Staff, 0x7119A84C Greatsword).
        // It repeats while LMB/E is held (~1s cadence); fire the next basic attack only when idle.
        DateTimeOffset now = DateTimeOffset.UtcNow;
        bool hasPendingCharge = false;
        bool shouldFireIdleBasic = false;
        bool hasTriggerHash = TryParseProto(payload.Span, ZoneSkillTriggerRequest.Parser, out ZoneSkillTriggerRequest? triggerRequest) &&
                              triggerRequest.BaseSkillHash != 0u;
        uint triggerBaseHash = hasTriggerHash ? triggerRequest!.BaseSkillHash : 0u;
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
                    !session.HasPendingDirectHits &&
                    !session.IsAutoAttackSuppressed(now) &&
                    (now - session.LastSkillCastUtc) >= TimeSpan.FromMilliseconds(550) &&
                    now >= earliestNextCastUtc)
                {
                    shouldFireIdleBasic = true;
                }
            }
        }

        if (hasPendingCharge)
        {
            if (!hasTriggerHash)
            {
                logger.LogDebug(
                    "World [C2S] SkillTrigger (0x{Opcode:X8}, {Len}B) ignored: charge release missing skill hash on session {SessionId}.",
                    WorldOpcodes.ZoneSkillTriggerC2S,
                    payload.Length,
                    session.SessionId);
                return true;
            }

            // Verified 203335.log (+130614ms -> +131846ms): releasing a charged cast sends C2S 0x12344457.
            return HandleSkillCast(
                session,
                ReadOnlyMemory<byte>.Empty,
                outboundWriter,
                sourceOpcode: WorldOpcodes.ZoneSkillTriggerC2S,
                chargeRelease: true);
        }

        if (!shouldFireIdleBasic)
        {
            logger.LogDebug(
                "World [C2S] SkillTrigger (0x{Opcode:X8}, {Len}B, AutoAttackEngaged=true) on session {SessionId}.",
                WorldOpcodes.ZoneSkillTriggerC2S,
                payload.Length,
                session.SessionId);
            return true;
        }

        if (!hasTriggerHash)
        {
            logger.LogDebug(
                "World [C2S] SkillTrigger (0x{Opcode:X8}, {Len}B) ignored: undecodable payload on session {SessionId}.",
                WorldOpcodes.ZoneSkillTriggerC2S,
                payload.Length,
                session.SessionId);
            return true;
        }

        var basicRequest = new ZoneActionOrSkillCastRequest
        {
            BaseSkillHash = triggerBaseHash,
            TargetEntityId = session.CurrentTargetEntityId > 1 ? session.CurrentTargetEntityId : session.EntityId
        };
        return HandleSkillCast(
            session,
            ReadOnlyMemory<byte>.Empty,
            outboundWriter,
            sourceOpcode: WorldOpcodes.ZoneSkillTriggerC2S,
            decodedCast: basicRequest,
            basicAttackTrigger: true);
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
            session.AutoAttackBlockedUntilUtc = DateTimeOffset.MinValue;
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
    private const uint GreatswordBasicBaseId = 1897506892u;
    private const uint LongbowBasicBaseId = 1895118858u;
    private static readonly ConditionalWeakTable<WorldTemplateCatalog, Dictionary<uint, uint[]>> PrimeBasicChainCache = new();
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
        new(1924544902u, 1894979982u, 2024, 1350, 1, 356, 1014, 156, 54, 440, RangeCm: 1450, CooldownMs: 18000, WeaponSlot: 1, ParentSkillId: 1895119842u, CooldownFeatureId: 140, AnimationLockMs: 1200);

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
        new(1924544902u, 1894979982u, 2024, 1350, 1, 356, 1014, 156, 54, 440, RangeCm: 1450, CooldownMs: 12000, WeaponSlot: 1, ParentSkillId: 1895119842u, CooldownFeatureId: 140, AnimationLockMs: 1200),
        new(1927947934u, 1927816886u, 1350, 1350, 1, 184, 650, 100, 50, 300, RangeCm: 1450, CooldownMs: 9000, WeaponSlot: 1, ParentSkillId: 1894858088u, CooldownFeatureId: 142, AnimationLockMs: 950),
        new(1929163952u, 1928650306u, 606, 1350, 1, 374, 550, 56, 62, 260, RangeCm: 1450, CooldownMs: 6000, WeaponSlot: 1, ParentSkillId: 1894071908u, CooldownFeatureId: 148, AnimationLockMs: 700),
        new(1891348088u, 1891149490u, 1350, 1350, 4, 130, 766, 176, 254, 355, RangeCm: 1450, CooldownMs: 15000, WeaponSlot: 1, ParentSkillId: 1891454478u, CooldownFeatureId: 152, AnimationLockMs: 1100)
    ];

    private bool HandleSkillCast(
        WorldSessionState session,
        ReadOnlyMemory<byte> payload,
        ChannelWriter<RawPacketFrame> outboundWriter,
        uint sourceOpcode = WorldOpcodes.ZoneActionOrSkillCastC2S,
        ZoneActionOrSkillCastRequest? decodedCast = null,
        bool basicAttackTrigger = false,
        bool chargeRelease = false)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (decodedCast is null && !chargeRelease &&
            !TryParseProto(payload.Span, ZoneActionOrSkillCastRequest.Parser, out decodedCast))
        {
            logger.LogDebug(
                "World [C2S] SkillCast (0x{Req:X8}, {Len}B) ignored: undecodable payload on session {SessionId}.",
                sourceOpcode,
                payload.Length,
                session.SessionId);
            return true;
        }

        int castSeq;
        int actionSlot3;
        int actorStateSeq = 0;
        SkillCastProfile profile;
        NpcRuntimeState? targetNpc = null;
        bool autoLockedTarget = false;
        bool emitCombatStance = false;
        bool isLmbAutoAttack = false;
        bool isBasicAttack = false;
        bool autoSwappedWeapon = false;
        bool autoCancelMorph = false;
        int activeWeaponSlot;
        uint activeAutoBaseId;
        uint nextComboVariantId = 0;
        int loggedComboIndex = -1;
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
        bool isGroundTargetedSkill = false;
        float groundAimX = 0f;
        float groundAimY = 0f;
        float groundAimZ = 0f;
        ResolvedSkillExecution resolvedSpec = default;
        string? rejectReason = null;
        bool rejectedByAnimationLock = false;
        bool isChargeRelease = chargeRelease;
        int chargeReleaseSeq = 0;
        int chargeReleaseSlot3 = 0;
        ulong castTargetId = decodedCast?.TargetEntityId ?? 0UL;
        bool hasClientCastPosition = false;
        bool hasClientAimPosition = false;
        float clientCastX = 0f;
        float clientCastY = 0f;
        float clientCastZ = 0f;
        float clientAimX = 0f;
        float clientAimY = 0f;
        float clientAimZ = 0f;

        lock (session.SyncRoot)
        {
            bool weaponSwapUnlocked = TutorialDirector.IsWeaponSwapUnlocked(session);
            if (!weaponSwapUnlocked && session.ActiveWeaponSlot != 0)
            {
                session.ActiveWeaponSlot = 0;
            }

            activeWeaponSlot = session.ActiveWeaponSlot;
            WorldTemplateCatalog? catalog = gameDataRepository?.CachedCatalog;
            string equippedCategory = _equipmentHandler.ResolveEquippedWeaponCategory(session, activeWeaponSlot);

            // Verified live C2S 0x12344473 #7/#8: a direct cast carries the caster's real world position (#7)
            // and the aim/target position (#8, dash destination on dash casts). When movement is encrypted
            // (0x12347A62) the client position replaces the old anchor-drift estimate before range checks.
            hasClientCastPosition = TryGetUsableCastPosition(decodedCast?.Position, out clientCastX, out clientCastY, out clientCastZ);
            hasClientAimPosition = TryGetUsableCastPosition(decodedCast?.TargetPosition, out clientAimX, out clientAimY, out clientAimZ);
            if (hasClientCastPosition && !session.HasPlaintextPosition && session.ZoneId != TutorialZoneId)
            {
                session.X = clientCastX;
                session.Y = clientCastY;
                session.Z = clientCastZ;
                session.AnchorX = clientCastX;
                session.AnchorY = clientCastY;
                session.AnchorZ = clientCastZ;
                session.EncryptedMoveCreditCm = 0.0f;
                session.EncryptedStepsWithoutCast = 0;
            }

            uint baseSkillHash;
            uint variantSkillHash;
            bool isDefenseAction = false;
            int cooldownFeatureId = 0;
            SkillCastProfile? verifiedProfile = null;
            SkillTemplateEntity? castTemplate = null;

            if (isChargeRelease)
            {
                // Verified 231357.pcapng [1287..1292]: releasing a charged cast (0x12344443 -> 0x12344444 -> 0x12344457)
                // echoes the pending charge sequence/action slot and casts the pending skill.
                uint chargedHash = session.PendingChargeSkillHash;
                chargeReleaseSeq = session.PendingChargeSequence;
                chargeReleaseSlot3 = session.PendingChargeActionSlot3;
                session.PendingChargeSkillHash = 0u;
                session.PendingChargeSequence = 0;
                session.PendingChargeActionSlot3 = 0;
                if (chargedHash == 0u)
                {
                    return true;
                }

                baseSkillHash = chargedHash;
                variantSkillHash = SkillCatalogResolver.ResolveVariantWireHash(catalog, chargedHash);
                if (variantSkillHash == 0u)
                {
                    variantSkillHash = chargedHash;
                }

                if (catalog is not null)
                {
                    SkillCatalogResolver.TryResolveTemplate(catalog, variantSkillHash, baseSkillHash, out castTemplate);
                }

                isBasicAttack = false;
                isDefenseAction = IsDefenseActionSkill(catalog, baseSkillHash);
                cooldownFeatureId = ResolveCastCooldownFeatureId(session, baseSkillHash, variantSkillHash, isBasicAttack: false, isDefenseAction);
                if (TryGetVerifiedProfile(variantSkillHash, out verifiedProfile) && verifiedProfile is { } chargeVerified && !isDefenseAction)
                {
                    profile = chargeVerified with { WeaponSlot = activeWeaponSlot, CooldownFeatureId = cooldownFeatureId };
                }
                else
                {
                    string castWeapon = !string.IsNullOrWhiteSpace(castTemplate?.WeaponType) ? castTemplate!.WeaponType : equippedCategory;
                    DamageType dmgType = CombatDamageCalculator.InferDamageType(castWeapon, activeWeaponSlot);
                    int rangeCm = dmgType == DamageType.Melee ? 350 : 1450;
                    SkillCastProfile fallback = (dmgType == DamageType.Melee
                        ? PrimaryRmbSkillProfile with { HitCount = 1 }
                        : SecondaryRmbSkillProfile) with { HitCount = 1, WeaponSlot = activeWeaponSlot, RangeCm = rangeCm };
                    profile = BuildCatalogSkillProfile(variantSkillHash, baseSkillHash, activeWeaponSlot, cooldownFeatureId, fallback);
                }
            }
            else
            {
                baseSkillHash = decodedCast!.BaseSkillHash;
                variantSkillHash = decodedCast.SkillHash;

                if (basicAttackTrigger)
                {
                    // LMB hold / 'E' trigger: verified Greatsword/Longbow combo chains, otherwise real catalog variant.
                    if (session.LastAutoAttackUtc != DateTimeOffset.MinValue &&
                        (now - session.LastAutoAttackUtc) > TimeSpan.FromMilliseconds(ComboResetIdleMs))
                    {
                        session.AutoAttackComboStep = 0;
                    }

                    uint[] primeChain = ResolvePrimeBasicChain(catalog, baseSkillHash);
                    if (baseSkillHash == GreatswordBasicBaseId)
                    {
                        variantSkillHash = GreatswordLmbProfiles[session.AutoAttackComboStep % GreatswordLmbProfiles.Length].SkillHash;
                    }
                    else if (baseSkillHash == LongbowBasicBaseId)
                    {
                        variantSkillHash = DaggerLmbProfiles[session.AutoAttackComboStep % DaggerLmbProfiles.Length].SkillHash;
                    }
                    else if (primeChain.Length > 0)
                    {
                        // Real prime-skill chain from skill_sets.json (e.g. Staff BasicAttack_1 -> BasicAttack_2 ->
                        // BasicAttack_3). Each stage variant wire hash is 2 * TLSkill skill_id.
                        variantSkillHash = primeChain[session.AutoAttackComboStep % primeChain.Length];
                    }
                    else if (baseSkillHash != 0u)
                    {
                        uint resolved = SkillCatalogResolver.ResolveVariantWireHash(catalog, baseSkillHash);
                        variantSkillHash = resolved != 0u ? resolved : baseSkillHash;
                    }
                }
                else
                {
                    if (variantSkillHash == 0u && baseSkillHash != 0u)
                    {
                        variantSkillHash = SkillCatalogResolver.ResolveVariantWireHash(catalog, baseSkillHash);
                    }

                    if (variantSkillHash == 0u)
                    {
                        logger.LogDebug(
                            "World [C2S] SkillCast ignored: missing skill hash on session {SessionId}.",
                            session.SessionId);
                        return true;
                    }

                    if (baseSkillHash == 0u)
                    {
                        baseSkillHash = variantSkillHash;
                    }

                    if (session.LastAutoAttackUtc != DateTimeOffset.MinValue &&
                        (now - session.LastAutoAttackUtc) > TimeSpan.FromMilliseconds(ComboResetIdleMs))
                    {
                        session.AutoAttackComboStep = 0;
                    }
                }

                isBasicAttack = basicAttackTrigger || IsBasicAttackSkill(catalog, baseSkillHash, variantSkillHash);
                isDefenseAction = !isBasicAttack && IsDefenseActionSkill(catalog, baseSkillHash);
                if (catalog is not null && variantSkillHash != 0u)
                {
                    SkillCatalogResolver.TryResolveTemplate(catalog, variantSkillHash, baseSkillHash, out castTemplate);
                }

                cooldownFeatureId = ResolveCastCooldownFeatureId(session, baseSkillHash, variantSkillHash, isBasicAttack, isDefenseAction);
                isLmbAutoAttack = isBasicAttack;

                if (isDefenseAction && !TutorialDirector.IsDefenseBlockUnlocked(session))
                {
                    // Retail tutorial: Q Defense Block is locked on Boss 1 until Boss 2 (Room 2) spawns.
                    logger.LogDebug(
                        "World [C2S] DefenseBlock (0x{Req:X8}, {Len}B) ignored: locked until Boss 2 on session {SessionId}.",
                        sourceOpcode,
                        payload.Length,
                        session.SessionId);
                    return true;
                }

                if (isBasicAttack)
                {
                    SkillCastProfile[] chain = baseSkillHash == LongbowBasicBaseId
                        ? DaggerLmbProfiles
                        : baseSkillHash == GreatswordBasicBaseId
                            ? GreatswordLmbProfiles
                            : [];
                    int chainIndex = chain.Length > 0 ? Array.FindIndex(chain, p => p.SkillHash == variantSkillHash) : -1;
                    if (chainIndex >= 0)
                    {
                        profile = chain[chainIndex] with
                        {
                            WeaponSlot = activeWeaponSlot,
                            ParentSkillId = baseSkillHash != 0u ? baseSkillHash : chain[chainIndex].ParentSkillId,
                            CooldownFeatureId = 0
                        };
                    }
                    else
                    {
                        string castWeapon = !string.IsNullOrWhiteSpace(castTemplate?.WeaponType) ? castTemplate!.WeaponType : equippedCategory;
                        DamageType dmgType = CombatDamageCalculator.InferDamageType(castWeapon, activeWeaponSlot);
                        SkillCastProfile fallback = (dmgType == DamageType.Melee ? PrimaryRmbSkillProfile : SecondaryRmbSkillProfile) with
                        {
                            HitCount = 1,
                            WeaponSlot = activeWeaponSlot
                        };
                        profile = BuildCatalogSkillProfile(variantSkillHash, baseSkillHash != 0u ? baseSkillHash : variantSkillHash, activeWeaponSlot, 0, fallback);
                    }

                    profile = profile with { IsDefenseBlock = false, HitCount = Math.Max(1, profile.HitCount), CooldownFeatureId = 0 };
                }
                else if (TryGetVerifiedProfile(variantSkillHash, out verifiedProfile) && verifiedProfile is { } castVerified && !isDefenseAction)
                {
                    profile = castVerified with { WeaponSlot = activeWeaponSlot, CooldownFeatureId = cooldownFeatureId };
                }
                else if (!isDefenseAction && !IsKnownCatalogSkill(catalog, variantSkillHash, baseSkillHash, castTemplate))
                {
                    logger.LogDebug(
                        "World [C2S] SkillCast ignored: unknown skill hash 0x{Hash:X8} (base 0x{Base:X8}) on session {SessionId}.",
                        variantSkillHash,
                        baseSkillHash,
                        session.SessionId);
                    return true;
                }
                else
                {
                    string castWeapon = !string.IsNullOrWhiteSpace(castTemplate?.WeaponType) ? castTemplate!.WeaponType : equippedCategory;
                    DamageType dmgType = CombatDamageCalculator.InferDamageType(castWeapon, activeWeaponSlot);
                    SkillCastProfile fallback = isDefenseAction
                        ? BlockSkillProfile
                        : (dmgType == DamageType.Melee ? PrimaryRmbSkillProfile with { HitCount = 1 } : SecondaryRmbSkillProfile);
                    profile = BuildCatalogSkillProfile(variantSkillHash, baseSkillHash, activeWeaponSlot, cooldownFeatureId, fallback);
                    if (isDefenseAction)
                    {
                        profile = profile with
                        {
                            IsDefenseBlock = true,
                            HitCount = 0,
                            TimerB = 2000,
                            TimerA = profile.TimerA > 0 ? profile.TimerA : BlockSkillProfile.TimerA,
                            ParentSkillId = baseSkillHash
                        };
                    }
                    else
                    {
                        profile = profile with { IsDefenseBlock = false };
                    }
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
            // Friendly self-cast skills: catalog target_relation kFriendly/kParty with a caster/friendly target base
            // (or effect_type heal) and no damaging Direct_Damage descriptor with positive potency. Hotbar examples:
            // Crossbow Step, Dagger Poison Enchant, Orb Phasing, Wand Heal, Gauntlet Battle Trance (self-buff whose
            // Continuous_Damage descriptor is a stored-damage pool, not a cast hit). They never need a hostile target
            // and never schedule NPC damage hits; their effects apply at cast. Friendly-tagged attacks that carry real
            // direct damage (Sword BuffAttack, Sword ShieldThrow, Bow DoubleShot, Crossbow ElementalBolt, Dagger
            // ShadowChaser, Staff ManaRengeUp, Wand HealAll/HealField, ...) still target and hit NPCs.
            SkillEffectEntity? selfCastEffect = null;
            if (gameDataRepository?.CachedCatalog is not null)
            {
                SkillCatalogResolver.TryResolveEffect(gameDataRepository.CachedCatalog, profile.SkillHash, profile.ParentSkillId, out selfCastEffect);
            }
            bool selfCastHasDamage = selfCastEffect?.Effects is { Count: > 0 } selfCastDescriptors &&
                selfCastDescriptors.Any(d => d.IsDirectDamage && d.Potency > 0f);
            bool isSelfCastSkill = !profile.IsDefenseBlock &&
                castTemplate is not null &&
                !selfCastHasDamage &&
                (string.Equals(execSpec.EffectType, "heal", StringComparison.OrdinalIgnoreCase) ||
                 ((string.Equals(castTemplate.TargetRelation, "kFriendly", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(castTemplate.TargetRelation, "kParty", StringComparison.OrdinalIgnoreCase)) &&
                  (string.Equals(castTemplate.TargetBase, "kCaster", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(castTemplate.TargetBase, "kTarget", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(castTemplate.TargetBase, "kNonFighterTargetPos", StringComparison.OrdinalIgnoreCase))));

            // Cursor ground-targeted (target-area) skills: cast #8 is the ground aim point; the cast must not snap to
            // a mob and hits resolve in a circle around that point (Staff Serial Fire Bombs / Frost Smokescreen, Bow
            // DropShot, Wand HealField, Orb summons...). Narrowed so melee/targeted TargetAreaRange rows stay normal.
            isGroundTargetedSkill = !profile.IsDefenseBlock &&
                !isBasicAttack &&
                !isSelfCastSkill &&
                SkillCatalogResolver.IsCursorGroundTargeted(castTemplate, selfCastEffect);

            // Open world: weapon-affinity guard. A skill belongs to the weapon that owns it; a skill whose
            // catalog weapon_type does not match the currently wielded weapon must do nothing (no MP/cooldown/damage).
            // Tutorial (20202) keeps the verified auto-swap behavior for its combined starter bar.
            if (session.ZoneId != TutorialZoneId &&
                !profile.IsDefenseBlock &&
                !SkillCatalogResolver.IsSkillAllowedForWeapon(gameDataRepository?.CachedCatalog, profile.SkillHash, profile.ParentSkillId, activeWeaponCategory))
            {
                rejectReason = $"WeaponMismatch (Equipped={activeWeaponCategory})";
            }

            if (!profile.IsDefenseBlock && !isSelfCastSkill && isGroundTargetedSkill)
            {
                // Target-area (ground-targeted) casts: keep the client's aim point (#8 target_position); the current/
                // explicit target is metadata only (never required, never used as the area centre).
                if (session.HasPlaintextPosition)
                {
                    casterX = session.X;
                    casterY = session.Y;
                    casterZ = session.Z;
                }
                else
                {
                    casterX = session.AnchorX;
                    casterY = session.AnchorY;
                    casterZ = session.AnchorZ;
                }

                if (castTargetId > 1UL && castTargetId != session.EntityId)
                {
                    if (session.SpawnedNpcs.TryGetValue(castTargetId, out NpcRuntimeState? groundExplicit) &&
                        groundExplicit.CurrentHp > 0)
                    {
                        session.CurrentTargetEntityId = castTargetId;
                        session.PrimaryCombatNpcEntityId = groundExplicit.IsHostile ? castTargetId : 0UL;
                        targetNpc = groundExplicit;
                        if (!groundExplicit.IsHostile)
                        {
                            rejectReason = "TargetNotHostile";
                        }
                    }
                    else
                    {
                        rejectReason = $"TargetNotFound ({castTargetId})";
                    }
                }
                else if (session.CurrentTargetEntityId > 0 &&
                    session.SpawnedNpcs.TryGetValue(session.CurrentTargetEntityId, out NpcRuntimeState? groundCurrent) &&
                    groundCurrent.CurrentHp > 0 &&
                    groundCurrent.IsHostile)
                {
                    targetNpc = groundCurrent;
                }

                bool hasGroundAim = hasClientAimPosition && (MathF.Abs(clientAimX) > 1.0f || MathF.Abs(clientAimY) > 1.0f);
                if (rejectReason is null && targetNpc is null && !hasGroundAim)
                {
                    // No explicit target and no client aim point (e.g. simplified payload): auto-select the nearest
                    // live hostile NPC in range as the ground point.
                    float maxGroundSelectDist = MathF.Max(effectiveRangeCm, 1800.0f);
                    float maxGroundSelectDistSq = maxGroundSelectDist * maxGroundSelectDist;
                    NpcRuntimeState? groundAuto = session.SpawnedNpcs.Values
                        .Where(n => n.CurrentHp > 0 && n.IsHostile &&
                                    (((n.X - casterX) * (n.X - casterX)) + ((n.Y - casterY) * (n.Y - casterY))) <= maxGroundSelectDistSq)
                        .OrderBy(n => ((n.X - casterX) * (n.X - casterX)) + ((n.Y - casterY) * (n.Y - casterY)))
                        .FirstOrDefault();
                    if (groundAuto is not null)
                    {
                        targetNpc = groundAuto;
                        session.CurrentTargetEntityId = groundAuto.EntityId;
                        session.PrimaryCombatNpcEntityId = groundAuto.EntityId;
                    }
                }

                if (hasGroundAim)
                {
                    groundAimX = clientAimX;
                    groundAimY = clientAimY;
                    groundAimZ = clientAimZ;
                }
                else if (targetNpc is not null)
                {
                    groundAimX = targetNpc.X;
                    groundAimY = targetNpc.Y;
                    groundAimZ = targetNpc.Z;
                }
                else
                {
                    double fallbackRad = (session.Heading * Math.PI) / 65536.0;
                    float ahead = MathF.Min(effectiveRangeCm > 0 ? effectiveRangeCm : 400.0f, 400.0f);
                    groundAimX = casterX + (MathF.Cos((float)fallbackRad) * ahead);
                    groundAimY = casterY + (MathF.Sin((float)fallbackRad) * ahead);
                    groundAimZ = casterZ;
                }

                casterHeading = ComputeWireHeading(groundAimX - casterX, groundAimY - casterY);
                // Range to the ground aim point is horizontal (2D): cursor Z routinely differs from terrain/caster Z.
                float groundDx = groundAimX - casterX;
                float groundDy = groundAimY - casterY;
                float groundDistanceCm = MathF.Sqrt((groundDx * groundDx) + (groundDy * groundDy));
                float groundToleranceCm = isRangedOrMagic ? RangeToleranceCm : 100.0f;
                if (effectiveRangeCm > 0 && groundDistanceCm > effectiveRangeCm + groundToleranceCm)
                {
                    rejectReason = $"OutOfRange (Dist={groundDistanceCm:F1}cm > Allowed={effectiveRangeCm + groundToleranceCm:F0}cm)";
                }
            }
            else if (!profile.IsDefenseBlock && !isSelfCastSkill)
            {
                float refX = session.HasPlaintextPosition ? session.X : session.AnchorX;
                float refY = session.HasPlaintextPosition ? session.Y : session.AnchorY;

                // Verified live decrypted payloads: cast #9 carries the client's real target entity id
                // (hostile NPC id for enemy-target skills, caster entity id on self-cast, 1 when unset).
                // Apply explicit hostile/friendly targets; a dead or unknown explicit id rejects instead of
                // silently auto-selecting a different nearby mob.
                if (castTargetId > 1UL && castTargetId != session.EntityId)
                {
                    if (session.SpawnedNpcs.TryGetValue(castTargetId, out NpcRuntimeState? castTargetNpc) &&
                        castTargetNpc.CurrentHp > 0)
                    {
                        session.CurrentTargetEntityId = castTargetId;
                        session.PrimaryCombatNpcEntityId = castTargetNpc.IsHostile ? castTargetId : 0UL;
                    }
                    else
                    {
                        rejectReason = $"TargetNotFound ({castTargetId})";
                    }
                }

                ulong targetId = session.CurrentTargetEntityId > 0
                    ? session.CurrentTargetEntityId
                    : session.PrimaryCombatNpcEntityId;

                if (rejectReason is null &&
                    (targetId == 0 || !session.SpawnedNpcs.TryGetValue(targetId, out targetNpc) || targetNpc.CurrentHp <= 0))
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
                else if (rejectReason is null && targetNpc is not null && !targetNpc.IsHostile)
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
                            else if (!session.HasPlaintextPosition && !hasClientCastPosition)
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
                        else if (!session.HasPlaintextPosition && !hasClientCastPosition)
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
                targetNpc = null;
                casterX = session.HasPlaintextPosition ? session.X : session.AnchorX;
                casterY = session.HasPlaintextPosition ? session.Y : session.AnchorY;
                casterZ = session.HasPlaintextPosition ? session.Z : session.AnchorZ;
                casterHeading = session.Heading;
            }

            // Hybrid heal skills (Wand Heal All / Heal Field: effect_type heal with a Direct_Damage component) must
            // still cast when no hostile target is found. Fall back to self-cast so the heal applies at cast and no
            // NPC hits are scheduled; when a hostile target exists the normal target/hit path above is kept.
            if (!profile.IsDefenseBlock && !isSelfCastSkill && rejectReason is null && targetNpc is null &&
                string.Equals(execSpec.EffectType, "heal", StringComparison.OrdinalIgnoreCase))
            {
                isSelfCastSkill = true;
            }

            DateTimeOffset earliestNextCastUtc = session.ActionLockUntilUtc > DateTimeOffset.MinValue
                ? session.ActionLockUntilUtc.AddMilliseconds(-ActionLockInputBufferMs)
                : DateTimeOffset.MinValue;

            // Enforce strict server-side animation lock (with 200ms input-buffer tail) so spam clicks never clip active swings.
            // Q Defense Block is an intentional retail cancel (verified 231357.pcapng [676], 25.7ms after swing start).
            // Allow hotbar skills (non-basic-attack) to weave/cancel an active basic-attack swing cleanly so UE4 never hangs on "Skill pending".
            uint activePrimeBaseId = _equipmentHandler.ResolveWeaponHotbarFromCatalog(
                _equipmentHandler.ResolveEquippedWeaponCategory(session, activeWeaponSlot)).PrimeSkillId;
            bool activeIsBasicAttack =
                GreatswordLmbProfiles.Any(p => p.SkillHash == session.ActiveCastSkillHash) ||
                DaggerLmbProfiles.Any(p => p.SkillHash == session.ActiveCastSkillHash) ||
                SkillDefinitionRegistry.Default.TryGet(session.ActiveCastSkillHash)?.IsBasicAttack == true ||
                (session.ZoneId != TutorialZoneId &&
                 session.ActiveCastSkillHash != 0u &&
                 (session.ActiveCastSkillHash == activePrimeBaseId ||
                  session.ActiveCastParentSkillId == activePrimeBaseId));
            // A hotbar skill press must always cancel a basic-attack swing immediately (never be rejected into auto attack).
            bool canCancelAutoAttack = !isLmbAutoAttack &&
                (!session.HasPendingDirectHits || activeIsBasicAttack);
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
            else if (rejectReason is null && !isChargeRelease && isBasicAttack && session.IsAutoAttackSuppressed(now))
            {
                // Basic auto attacks sent as full 57B casts (0x12344473) must not replace a running hotbar skill either.
                rejectedByAnimationLock = true;
                rejectReason = $"AutoAttackSuppressed ({(session.AutoAttackBlockedUntilUtc - now).TotalMilliseconds:F0}ms remaining)";
            }
            else if (rejectReason is null && !profile.IsDefenseBlock && !canCancelAutoAttack && !isChargeRelease && now < earliestNextCastUtc)
            {
                rejectedByAnimationLock = true;
                rejectReason = $"AnimationLocked ({(earliestNextCastUtc - now).TotalMilliseconds:F0}ms remaining)";
            }
            else if (rejectReason is null && !session.NoCooldown && !profile.IsDefenseBlock && !isLmbAutoAttack && !isChargeRelease &&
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
                session.ActiveCastSkillHash = profile.SkillHash;
                session.ActiveCastSkillHashes.Add(profile.SkillHash);
                session.ActiveCastParentSkillId = profile.ParentSkillId;
                if (!isLmbAutoAttack && !profile.IsDefenseBlock)
                {
                    // Keep idle basic-attack triggers out for the whole non-basic cast animation (TimerA / animation lock).
                    session.AutoAttackBlockedUntilUtc = now.AddMilliseconds(Math.Max(profile.TimerA, profile.AnimationLockMs));
                }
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
                    uint[] primeChain = ResolvePrimeBasicChain(catalog, baseSkillHash);
                    if (primeChain.Length == 0 || Array.IndexOf(primeChain, profile.SkillHash) < 0)
                    {
                        uint[] activePrimeChain = ResolvePrimeBasicChain(catalog, activeAutoBaseId);
                        if (activePrimeChain.Length > 0 && Array.IndexOf(activePrimeChain, profile.SkillHash) >= 0)
                        {
                            primeChain = activePrimeChain;
                        }
                    }

                    bool useGreatswordChain = activeWeaponCategory.Equals("Greatsword", StringComparison.OrdinalIgnoreCase) ||
                        (session.ZoneId == TutorialZoneId && activeWeaponSlot == 0);
                    bool useLongbowChain = activeWeaponCategory.Equals("Longbow", StringComparison.OrdinalIgnoreCase) ||
                        (session.ZoneId == TutorialZoneId && activeWeaponSlot == 1);
                    if (useGreatswordChain || useLongbowChain)
                    {
                        SkillCastProfile[] lmbChain = useGreatswordChain ? GreatswordLmbProfiles : DaggerLmbProfiles;
                        int currentIndex = Array.FindIndex(lmbChain, p => p.SkillHash == profile.SkillHash);
                        loggedComboIndex = currentIndex >= 0 ? currentIndex : Math.Max(0, session.AutoAttackComboStep - 1);
                        int nextStep = (currentIndex >= 0 ? currentIndex + 1 : session.AutoAttackComboStep + 1) % lmbChain.Length;
                        session.AutoAttackComboStep = nextStep;
                        session.LastAutoAttackUtc = now;
                        nextComboVariantId = lmbChain[nextStep].SkillHash;
                    }
                    else if (primeChain.Length > 0 && Array.IndexOf(primeChain, profile.SkillHash) >= 0)
                    {
                        // Real prime-skill chain from skill_sets.json (Staff: BasicAttack_1 -> 2 -> 3 -> 1...).
                        int currentIndex = Array.IndexOf(primeChain, profile.SkillHash);
                        loggedComboIndex = currentIndex;
                        int nextStep = (currentIndex + 1) % primeChain.Length;
                        session.AutoAttackComboStep = nextStep;
                        session.LastAutoAttackUtc = now;
                        nextComboVariantId = primeChain[nextStep];
                    }
                    else
                    {
                        loggedComboIndex = 0;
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

                // Registry HpHeal already applied above; still run catalog cast effects so self-buffs/debuffs on
                // buff-type skills (descriptor abnormal stat effects) reach the caster without double-healing.
                bool registryAlreadyHealed = registeredDef?.Effects.Any(e => e.Kind == SkillEffectKind.HpHeal) == true;
                SkillEffectProcessor.ApplyCatalogCastEffects(session, gameDataRepository, profile.SkillHash, profile.ParentSkillId, now, skipHeal: registryAlreadyHealed);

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

                    // Self-cast skills (friendly heals/buffs/self-enchants) never hit hostile NPCs; their effects
                    // were applied at cast and the cast still locks for AnimationLockMs / clears normally.
                    List<NpcRuntimeState> hitTargets = isSelfCastSkill
                        ? []
                        : isGroundTargetedSkill
                            ? SkillAreaResolver.ResolveTargetsAtPoint(session, areaSpec, groundAimX, groundAimY)
                            : SkillAreaResolver.ResolveTargets(
                                session,
                                areaSpec,
                                targetNpc,
                                casterX,
                                casterY,
                                casterHeading);
                    if (!isSelfCastSkill)
                    {
                        hitTargets.RemoveAll(n => !n.IsHostile);
                    }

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

                        WorldTemplateCatalog? hitCatalog = gameDataRepository?.CachedCatalog;
                        SkillTemplateEntity? skillTpl = null;
                        SkillEffectEntity? skillEff = null;
                        if (hitCatalog is not null)
                        {
                            SkillCatalogResolver.TryResolveTemplate(hitCatalog, profile.SkillHash, profile.ParentSkillId, out skillTpl);
                            SkillCatalogResolver.TryResolveEffect(hitCatalog, profile.SkillHash, profile.ParentSkillId, out skillEff);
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
            : isGroundTargetedSkill
                ? groundAimX
                : (targetNpc is not null ? targetNpc.X : casterX + (MathF.Cos((float)aimRad) * 400.0f));
        float aimY = profile.IsDefenseBlock
            ? casterY
            : isGroundTargetedSkill
                ? groundAimY
                : (targetNpc is not null ? targetNpc.Y : casterY + (MathF.Sin((float)aimRad) * 400.0f));
        float aimZ = profile.IsDefenseBlock
            ? casterZ
            : isGroundTargetedSkill
                ? groundAimZ
                : (targetNpc is not null ? targetNpc.Z : casterZ);
        ZoneDashMotion? dashMotion = null;

        WorldVector3? clientDashDestination = null;
        if (hasClientAimPosition &&
            (MathF.Abs(clientAimX - casterX) > 1.0f || MathF.Abs(clientAimY - casterY) > 1.0f))
        {
            // Verified live C2S 0x12344473 #8: dash casts carry the client's aim/dash destination position.
            clientDashDestination = new WorldVector3 { X = clientAimX, Y = clientAimY, Z = clientAimZ };
        }

        if (isDashSkill && !profile.IsDefenseBlock && (targetNpc is not null || session.HasPlaintextPosition || clientDashDestination is not null))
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
                _floorGrid,
                clientDashDestination);
            if (motion is not null)
            {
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
            OwnerOrFlag = profile.IsDefenseBlock || isDashSkill || isGroundTargetedSkill || targetNpc is null ? 1UL : targetNpc.EntityId,
            DashMotion = dashMotion,
            ServerTime = timestamp
        };

        if (profile.IsDefenseBlock)
        {
            skillStart.AliveFlag = 1;
        }

        int resolvedCastMs = resolvedSpec.CastTimeMs > 0 ? resolvedSpec.CastTimeMs : skillStart.TimerA;
        int resolvedHitFrameMs = resolvedSpec.HitFrameMs > 0 ? resolvedSpec.HitFrameMs : Math.Max(120, profile.ImpactDelayMs);
        uint castOpcode = sourceOpcode;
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



    private static bool TryGetUsableCastPosition(WorldVector3? position, out float x, out float y, out float z)
    {
        x = 0f;
        y = 0f;
        z = 0f;
        if (position is null)
        {
            return false;
        }

        x = position.X;
        y = position.Y;
        z = position.Z;
        return float.IsFinite(x) && float.IsFinite(y) && float.IsFinite(z) &&
               (MathF.Abs(x) > 1.0f || MathF.Abs(y) > 1.0f);
    }

    /// <summary>
    /// Builds a weapon's LMB basic-attack chain from <c>skill_sets.json</c> kPrimeSkill rows grouped by their
    /// SkillSet base wire hash, ordered by combo_index. Alternative stage rows (<c>_Mastery</c>, <c>_CP_</c>,
    /// <c>_Orc_</c>, <c>_VMP_</c>, <c>_SE</c>, <c>_copy</c>, <c>_Gladiator</c>) are skipped. Each stage is resolved
    /// from its TLSkill <c>name_key</c> to wire variant <c>2 * skill_id</c> (e.g. Staff 0x7100F280 ->
    /// 1896723514 BasicAttack_1, 1897384560 BasicAttack_2, 1897646740 BasicAttack_3).
    /// </summary>
    private static uint[] ResolvePrimeBasicChain(WorldTemplateCatalog? catalog, uint primeBaseHash)
    {
        if (catalog?.SkillSets is not { Count: > 0 } sets || catalog.Skills is not { Count: > 0 } || primeBaseHash == 0u)
        {
            return [];
        }

        Dictionary<uint, uint[]> chains = PrimeBasicChainCache.GetValue(catalog, static c => BuildPrimeBasicChains(c));
        return chains.TryGetValue(primeBaseHash, out uint[]? chain) ? chain : [];
    }

    private static Dictionary<uint, uint[]> BuildPrimeBasicChains(WorldTemplateCatalog catalog)
    {
        var result = new Dictionary<uint, uint[]>();
        if (catalog.SkillSets is not { Count: > 0 } sets || catalog.Skills is not { Count: > 0 } skills)
        {
            return result;
        }

        var skillIdByNameKey = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (SkillTemplateEntity template in skills.Values)
        {
            if (!string.IsNullOrWhiteSpace(template.NameKey))
            {
                skillIdByNameKey.TryAdd(template.NameKey, template.SkillId);
                foreach (string candidate in SkillCatalogResolver.EnumerateSkillKeyCandidates(template.NameKey))
                {
                    skillIdByNameKey.TryAdd(candidate, template.SkillId);
                }
            }
        }

        var stages = new Dictionary<uint, List<(int Step, uint Hash)>>();
        foreach (SkillSetEntity entry in sets)
        {
            string skillIdKey = entry.SkillIdKey ?? string.Empty;
            if (!string.Equals(entry.SlotAffinity, "kPrimeSkill", StringComparison.OrdinalIgnoreCase) ||
                entry.WireSkillHash <= 0 ||
                string.IsNullOrWhiteSpace(skillIdKey))
            {
                continue;
            }

            int catalogSkillId = 0;
            bool resolvedStageKey = false;
            if (!IsAlternativePrimeStage(skillIdKey))
            {
                foreach (string candidate in SkillCatalogResolver.EnumerateSkillKeyCandidates(skillIdKey))
                {
                    if (skillIdByNameKey.TryGetValue(candidate, out catalogSkillId))
                    {
                        resolvedStageKey = true;
                        break;
                    }
                }
            }

            if (!resolvedStageKey || catalogSkillId <= 0)
            {
                continue;
            }

            uint baseHash = unchecked((uint)entry.WireSkillHash);
            uint variantHash = unchecked((uint)catalogSkillId * 2u);
            if (!stages.TryGetValue(baseHash, out List<(int Step, uint Hash)>? list))
            {
                list = [];
                stages[baseHash] = list;
            }

            if (list.All(s => s.Hash != variantHash))
            {
                list.Add((entry.ComboStep, variantHash));
            }
        }

        foreach ((uint baseHash, List<(int Step, uint Hash)> list) in stages)
        {
            result[baseHash] = list.OrderBy(s => s.Step).Select(s => s.Hash).ToArray();
        }

        return result;
    }

    private static bool IsAlternativePrimeStage(string skillIdKey) =>
        skillIdKey.Contains("_Mastery", StringComparison.OrdinalIgnoreCase) ||
        skillIdKey.Contains("_CP_", StringComparison.OrdinalIgnoreCase) ||
        skillIdKey.Contains("_Orc_", StringComparison.OrdinalIgnoreCase) ||
        skillIdKey.Contains("_VMP_", StringComparison.OrdinalIgnoreCase) ||
        skillIdKey.Contains("_CL_", StringComparison.OrdinalIgnoreCase) ||
        skillIdKey.Contains("_SE", StringComparison.OrdinalIgnoreCase) ||
        skillIdKey.Contains("_copy", StringComparison.OrdinalIgnoreCase) ||
        skillIdKey.Contains("_Gladiator", StringComparison.OrdinalIgnoreCase);

    private (int MpCost, int StaminaCost, int RangeCm, int CooldownMs, int WeaponSlot) ResolveEffectiveSkillSpec(
        WorldSessionState session,
        SkillCastProfile profile)
    {
        SkillTemplateEntity? tpl = null;
        WorldTemplateCatalog? skillCatalog = gameDataRepository?.CachedCatalog;
        if (skillCatalog is not null)
        {
            SkillCatalogResolver.TryResolveTemplate(skillCatalog, profile.SkillHash, profile.ParentSkillId, out tpl);
        }

        if (tpl is null)
        {
            IReadOnlyDictionary<int, SkillTemplateEntity>? skillSource =
                session.SkillTemplates.Count > 0
                    ? session.SkillTemplates
                    : skillCatalog?.Skills;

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

    private static bool TryGetVerifiedProfile(uint skillHash, out SkillCastProfile? profile)
    {
        foreach (SkillCastProfile candidate in StarterHotbarProfiles)
        {
            if (candidate.SkillHash == skillHash)
            {
                profile = candidate;
                return true;
            }
        }

        foreach (SkillCastProfile candidate in GreatswordLmbProfiles)
        {
            if (candidate.SkillHash == skillHash)
            {
                profile = candidate;
                return true;
            }
        }

        foreach (SkillCastProfile candidate in DaggerLmbProfiles)
        {
            if (candidate.SkillHash == skillHash)
            {
                profile = candidate;
                return true;
            }
        }

        if (BlockSkillProfile.SkillHash == skillHash)
        {
            profile = BlockSkillProfile;
            return true;
        }

        profile = null;
        return false;
    }

    private static bool IsBasicAttackSkill(WorldTemplateCatalog? catalog, uint baseHash, uint skillHash)
    {
        if (SkillDefinitionRegistry.Default.TryGet(skillHash) is { IsBasicAttack: true })
        {
            return true;
        }

        if (catalog?.SkillSets is { Count: > 0 } sets)
        {
            foreach (SkillSetEntity setRow in sets)
            {
                if (setRow.WireSkillHash <= 0)
                {
                    continue;
                }

                uint wire = unchecked((uint)setRow.WireSkillHash);
                if ((wire == baseHash || wire == skillHash) &&
                    (setRow.IsBasicAttack || setRow.SlotAffinity.Equals("kPrimeSkill", StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool IsDefenseActionSkill(WorldTemplateCatalog? catalog, uint baseHash)
    {
        if (baseHash == 0u)
        {
            return false;
        }

        if (SkillDefinitionRegistry.Default.TryGet(baseHash) is { IsDefenseBlock: true })
        {
            return true;
        }

        if (catalog?.SkillSets is { Count: > 0 } sets)
        {
            foreach (SkillSetEntity setRow in sets)
            {
                if (setRow.WireSkillHash > 0 &&
                    unchecked((uint)setRow.WireSkillHash) == baseHash &&
                    setRow.SlotAffinity.Equals("kDefenseAction", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private int ResolveCastCooldownFeatureId(
        WorldSessionState session,
        uint baseHash,
        uint skillHash,
        bool isBasicAttack,
        bool isDefenseAction)
    {
        if (isBasicAttack)
        {
            return 0;
        }

        if (isDefenseAction)
        {
            return 118;
        }

        // Hotbar cooldown features are bound to quick-slot positions, not skills: slots 1-4 (equipped slot 0,
        // kButton01..04) are 120/122/124/128 and slots 5-8 (equipped slot 1, kButton01..04) are 140/142/148/152.
        // Search both equipped slots so a cast from the inactive weapon in the tutorial bar still rings its own slot.
        WorldTemplateCatalog? catalog = gameDataRepository?.CachedCatalog;
        for (int weaponSlot = 0; weaponSlot <= 1; weaponSlot++)
        {
            string equipped = _equipmentHandler.ResolveEquippedWeaponCategory(session, weaponSlot);
            (_, List<uint> buttons, _) = _equipmentHandler.ResolveWeaponHotbarFromCatalog(equipped);
            int index = buttons.IndexOf(baseHash);
            if (index < 0 && skillHash != 0u && skillHash != baseHash)
            {
                index = buttons.IndexOf(skillHash);
            }

            if (index < 0 && skillHash != 0u)
            {
                if (TryGetVerifiedProfile(skillHash, out SkillCastProfile? verified) && verified is { } verifiedValue && verifiedValue.ParentSkillId > 0u)
                {
                    index = buttons.IndexOf(verifiedValue.ParentSkillId);
                }
                else if (SkillDefinitionRegistry.Default.TryGet(skillHash) is { ParentSkillId: > 0u } defined)
                {
                    index = buttons.IndexOf(defined.ParentSkillId);
                }
            }

            if (index < 0 && skillHash != 0u && catalog is not null)
            {
                for (int i = 0; i < buttons.Count; i++)
                {
                    if (SkillCatalogResolver.ResolveVariantWireHash(catalog, buttons[i]) == skillHash)
                    {
                        index = i;
                        break;
                    }
                }
            }

            if (index >= 0)
            {
                return EquipmentAndWeaponHandler.ResolveHotbarCooldownFeatureId(weaponSlot, index);
            }
        }

        // Catalog-less tutorial/test repositories have no SkillSets to rebuild the hotbar; their verified profiles
        // and registry definitions already carry the matching quick-slot FeatureId.
        if (TryGetVerifiedProfile(skillHash, out SkillCastProfile? fallbackVerified) && fallbackVerified is { CooldownFeatureId: > 0 } fallbackProfile)
        {
            return fallbackProfile.CooldownFeatureId;
        }

        if (SkillDefinitionRegistry.Default.TryGet(skillHash) is { CooldownFeatureId: > 0 } fallbackDefinition)
        {
            return fallbackDefinition.CooldownFeatureId;
        }

        // Non-hotbar skills have no quick-slot ring; do not emit a skill-bound FeatureId that rings another key.
        return 0;
    }

    private static bool IsKnownCatalogSkill(
        WorldTemplateCatalog? catalog,
        uint skillHash,
        uint parentSkillId,
        SkillTemplateEntity? template)
    {
        if (template is not null || SkillDefinitionRegistry.Default.TryGet(skillHash) is not null)
        {
            return true;
        }

        if (catalog is null)
        {
            return false;
        }

        return SkillCatalogResolver.TryResolveTemplate(catalog, skillHash, parentSkillId, out _) ||
               SkillCatalogResolver.TryResolveEffect(catalog, skillHash, parentSkillId, out _);
    }

    /// <summary>
    /// Builds a cast profile for any catalog skill from the hydrated <see cref="SkillDefinitionRegistry"/>,
    /// embedded <c>skills.json</c> and <c>skill_effects.json</c> (real resolved cooldown / MP / stamina /
    /// range / timings / formula potency / abnormal effects) instead of copying the Greatsword/Longbow
    /// tutorial profiles. Verified tutorial profiles remain the fallback when the catalog has no row.
    /// </summary>
    private SkillCastProfile BuildCatalogSkillProfile(
        uint skillHash,
        uint parentSkillId,
        int weaponSlot,
        int cooldownFeatureId,
        SkillCastProfile fallback)
    {
        SkillDefinition? def = SkillDefinitionRegistry.Default.TryGet(skillHash);
        WorldTemplateCatalog? catalog = gameDataRepository?.CachedCatalog;
        SkillTemplateEntity? tpl = null;
        SkillEffectEntity? eff = null;
        if (catalog is not null)
        {
            SkillCatalogResolver.TryResolveTemplate(catalog, skillHash, parentSkillId, out tpl);
            SkillCatalogResolver.TryResolveEffect(catalog, skillHash, parentSkillId, out eff);
        }

        if (def is null && tpl is null && eff is null)
        {
            return fallback with { SkillHash = skillHash, ParentSkillId = parentSkillId != 0u ? parentSkillId : skillHash, WeaponSlot = weaponSlot, CooldownFeatureId = cooldownFeatureId };
        }

        int timerA = def is { TimerA: > 0 } ? def.TimerA : (tpl is { TimerAMs: > 0 } ? tpl.TimerAMs : fallback.TimerA);
        int hitTimeMs = def is { HitTimeMs: > 0 } ? def.HitTimeMs : (tpl is { HitTimeMs: > 0 } ? tpl.HitTimeMs : fallback.HitTimeMs);
        int impactDelayMs = def is { ImpactDelayMs: > 0 } ? def.ImpactDelayMs : (tpl is { HitFrameMs: > 0 } ? tpl.HitFrameMs : fallback.ImpactDelayMs);
        int hitCount = def is { HitCount: > 0 } ? def.HitCount : Math.Max(1, fallback.HitCount);
        if (def is { Category: SkillCategory.DefenseBlock })
        {
            hitCount = 0;
        }
        int perHitDamage = def is { PerHitDamage: > 0 } ? def.PerHitDamage : fallback.PerHitDamage;
        int rangeCm = def is { RangeCm: > 0 } ? def.RangeCm : (tpl is { RangeCm: > 0 } ? tpl.RangeCm : fallback.RangeCm);
        int mpCost = def is { MpCost: > 0 } ? def.MpCost : (eff is { MpCost: > 0 } ? eff.MpCost : fallback.MpCost);
        int staminaCost = def is { StaminaCost: > 0 } ? def.StaminaCost : (eff is { StaminaCost: > 0 } ? eff.StaminaCost : fallback.StaminaCost);
        int cooldownMs = def is { CooldownMs: > 0 } ? def.CooldownMs : (eff is { CooldownMs: > 0 } ? eff.CooldownMs : fallback.CooldownMs);
        int animationLockMs = def is { AnimationLockMs: > 0 } ? def.AnimationLockMs : fallback.AnimationLockMs;
        uint effectId = def is { EffectId: > 0 } ? def.EffectId : skillHash;
        uint resolvedParent = parentSkillId != 0u ? parentSkillId : (def is { ParentSkillId: > 0 } ? def.ParentSkillId : skillHash);

        return fallback with
        {
            SkillHash = skillHash,
            EffectId = effectId,
            TimerA = timerA,
            TimerB = fallback.TimerB > 0 ? fallback.TimerB : 1350,
            HitCount = hitCount,
            PerHitDamage = perHitDamage,
            HitTimeMs = hitTimeMs,
            ReactionFlags = def is { ReactionFlags: > 0 } ? def.ReactionFlags : fallback.ReactionFlags,
            MpCost = mpCost,
            ImpactDelayMs = impactDelayMs,
            RangeCm = rangeCm,
            StaminaCost = staminaCost,
            CooldownMs = cooldownMs,
            WeaponSlot = weaponSlot,
            ParentSkillId = resolvedParent,
            CooldownFeatureId = cooldownFeatureId,
            IsDefenseBlock = def?.IsDefenseBlock ?? fallback.IsDefenseBlock,
            AnimationLockMs = animationLockMs
        };
    }

}
