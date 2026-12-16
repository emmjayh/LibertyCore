using System.Diagnostics;
using LibertyCore.Shared.Packets;
using LibertyCore.Shared.Persistence;

namespace LibertyCore.World.Networking;

/// <summary>
/// Per-connection mutable state tracked for an authenticated World TCP session (ports 11000 / 11003).
/// </summary>
public sealed class WorldSessionState(Guid sessionId, int listenPort)
{
    public Guid SessionId { get; } = sessionId;

    public int ListenPort { get; } = listenPort;

    public Stopwatch ConnectedTimer { get; } = Stopwatch.StartNew();

    public uint FrameLengthXorMask { get; set; } = GateOpcodes.FrameLengthXorMask;

    public bool KeyExchangeCompleted { get; set; }

    /// <summary>
    /// Optional stateful RX stream cipher for post-handshake <c>[C2S]</c> frames.
    /// Null until the live <c>TL.exe</c> <c>0x12347F78 -> 0x12347F6F</c> KDF is recovered.
    /// </summary>
    public IWorldStreamCipher? RxCipher { get; set; }
    public uint RxEncryptedPacketSequence { get; set; }

    public ulong EntityId { get; set; } = 26126126UL;

    public ulong CharacterId { get; set; } = 31805081UL;

    public string CharacterName { get; set; } = "Vaelor";

    public int WorldId { get; set; } = 10858;

    public int WorldCode { get; set; } = 84;

    public int BodyType { get; set; } = 2;

    public int Level { get; set; } = 1;

    public long Experience { get; set; }

    public byte[] AppearanceBlob { get; set; } = new byte[200];

    public uint ZoneId { get; set; } = 20202;

    public float X { get; set; } = -856133.625f;

    public float Y { get; set; } = 630478.1875f;

    public float Z { get; set; } = -51117.01171875f;

    public uint Heading { get; set; } = 37864;

    public int CurrentHp { get; set; } = 5562;

    public int MaxHp { get; set; } = 5562;

    public int CurrentMp { get; set; } = 450;

    public int MaxMp { get; set; } = 450;

    public int CurrentStamina { get; set; } = 200;

    public int MaxStamina { get; set; } = 200;

    public float MoveSpeed { get; set; } = 600.0f;

    public bool IsAlive => CurrentHp > 0;

    public bool MapEnterAcked { get; set; }

    public bool SetupEmitted { get; set; }

    public bool PendingMapLoadedAck { get; set; }

    public bool PostSpawnUnlocked { get; set; }

    public bool CutsceneCompleted { get; set; }

    public int TutorialStage { get; set; }

    public int TutorialPromptIndex { get; set; }

    public bool IsMorphed { get; set; }

    public bool GodMode { get; set; }

    public bool NoCooldown { get; set; }

    public bool InfiniteMp { get; set; }

    public bool FreezeAi { get; set; }

    public uint ActiveMorphId { get; set; } = 1000202u;

    public string ActiveCutsceneName { get; set; } = "SNR_FI_CS_01_Nightmare";

    public HashSet<int> DefeatedTutorialNpcTemplates { get; } = [];

    public Dictionary<ulong, NpcRuntimeState> DeferredTutorialNpcs { get; } = [];

    public bool Room2EncounterSpawned { get; set; }

    public bool Room4EncounterSpawned { get; set; }

    public DateTimeOffset? Room2CodexUnlockFallbackUtc { get; set; }

    public IReadOnlyList<CharacterEquipmentEntity> Equipment { get; set; } = [];

    public IReadOnlyList<CharacterInventoryEntity> Inventory { get; set; } = [];

    public IReadOnlyList<CharacterSkillEntity> Skills { get; set; } = [];

    public IReadOnlyDictionary<int, SkillTemplateEntity> SkillTemplates { get; set; } = new Dictionary<int, SkillTemplateEntity>();

    public object SyncRoot { get; } = new();

    public bool HasPlaintextPosition { get; set; }

    public float EncryptedMoveCreditCm { get; set; }

    public int EncryptedStepsWithoutCast { get; set; }

    public DateTimeOffset LastMovePacketUtc { get; set; } = DateTimeOffset.MinValue;

    public float AnchorX { get; set; } = -856133.625f;

    public float AnchorY { get; set; } = 630478.1875f;

    public float AnchorZ { get; set; } = -51117.01171875f;

    public bool InCombatStance { get; set; }

    public DateTimeOffset? PendingCastEndAtUtc { get; set; }

    public DateTimeOffset ActionLockUntilUtc { get; set; } = DateTimeOffset.MinValue;

    public DateTimeOffset LastSkillCastUtc { get; set; } = DateTimeOffset.MinValue;


    public DateTimeOffset LastAutoAttackUtc { get; set; } = DateTimeOffset.MinValue;

    public bool AutoAttackEngaged { get; set; }

    public DateTimeOffset AutoAttackEngagedUtc { get; set; } = DateTimeOffset.MinValue;

    /// <summary>While a non-basic skill cast is playing, client auto-attack triggers (0x12344457) are ignored until
    /// this time so a basic attack never replaces the requested skill mid-cast.</summary>
    public DateTimeOffset AutoAttackBlockedUntilUtc { get; set; } = DateTimeOffset.MinValue;

    /// <summary>True while a non-basic skill cast window is still active; basic attacks (both 0x12344457 triggers and
    /// 0x12344473 basic casts) must be ignored until the cast completes.</summary>
    public bool IsAutoAttackSuppressed(DateTimeOffset now) => now < AutoAttackBlockedUntilUtc;

    public DateTimeOffset DashGraceUntilUtc { get; set; } = DateTimeOffset.MinValue;

    public DateTimeOffset BlockActiveUntilUtc { get; set; } = DateTimeOffset.MinValue;

    public int ActiveWeaponSlot { get; set; }

    public int AutoAttackComboStep { get; set; }


    public DateTimeOffset GlobalCooldownUntilUtc { get; set; } = DateTimeOffset.MinValue;

    public Dictionary<uint, DateTimeOffset> SkillCooldownsUtc { get; } = [];

    public Dictionary<uint, DateTimeOffset> ActiveSkillChainsUtc { get; } = [];

    /// <summary>
    /// Tracks active hotbar radial cooldowns for [S2C] 0x12346F72 (FeatureId -> DurationMs, ExpiresAtUtc)
    /// so weapon swaps preserve remaining cooldown sweeps instead of wiping them.
    /// </summary>
    public Dictionary<int, (int DurationMs, DateTimeOffset ExpiresAtUtc)> ActiveFeatureCooldowns { get; } = [];

    public uint MoveSequence { get; set; }

    public uint NpcMoveSequence { get; set; } = 100;

    public int CastSequence { get; set; } = 46;

    public int ActionSlotSequence { get; set; } = 4;

    public int ActorStateSequence { get; set; } = 88;

    public int ActiveCastMontageSeq { get; set; }

    public uint ActiveCastMontageSlotType { get; set; }

    public uint ActiveCastSkillHash { get; set; }
    public HashSet<uint> ActiveCastSkillHashes { get; } = [];
    public uint PendingChargeSkillHash { get; set; }
    public int PendingChargeSequence { get; set; }
    public int PendingChargeActionSlot3 { get; set; }
    public DateTimeOffset PendingChargeStartedUtc { get; set; } = DateTimeOffset.MinValue;

    public uint ActiveCastParentSkillId { get; set; }

    public int MorphStateSeqA { get; set; }

    public int MorphStateSeqB { get; set; }

    public bool IsGlideMorphed { get; set; }

    public uint EquippedGlideMorphId { get; set; } = 1000402u;

    public int GlideStateSeqA { get; set; }

    public int GlideStateSeqB { get; set; }

    public int GlideStateSeqC { get; set; }

    // ESC -> Escape (0x12344434 -> 0x12347A6C -> C2S 0x12347A6D -> 0x12347A79) channel & warp state.
    public DateTimeOffset? PendingEscapeWarpAtUtc { get; set; }

    public int EscapeCastStateSeq { get; set; }

    public int EscapeWarpStateSeq { get; set; }

    public float PendingEscapeDestX { get; set; }

    public float PendingEscapeDestY { get; set; }

    public float PendingEscapeDestZ { get; set; }

    public uint PendingEscapeDestHeading { get; set; }

    // World Map ('M') Waypoint Fast-Travel state (0x12347A42/43 -> 0x12347A44/45 -> 0x12347A6D/79).
    public ulong PendingWaypointTeleportGuid { get; set; }

    public TeleportTemplateRecord? PendingWaypointTeleportTarget { get; set; }

    public DateTimeOffset LastDamageTakenUtc { get; set; } = DateTimeOffset.MinValue;

    public ulong CurrentTargetEntityId { get; set; }

    public ulong PrimaryCombatNpcEntityId { get; set; }

    public Dictionary<ulong, NpcRuntimeState> SpawnedNpcs { get; } = [];

    public HashSet<ulong> SpawnedKastletonProps { get; } = [];

    public HashSet<ulong> UnlockedKastletonWaypoints { get; } = [];
    public HashSet<int> DiscoveredFogUids { get; } = [];

    public ulong LastInteractedKastletonPropId { get; set; }

    public List<NpcRuntimeState> RespawningNpcs { get; } = [];

    public List<(ulong EntityId, DateTimeOffset DespawnAtUtc)> PendingCorpseDespawns { get; } = [];

    public List<PendingPlayerSkillImpact> PendingPlayerHits { get; } = [];

    /// <summary>True when a cast hit (not a damage-over-time tick) is still pending; DoT ticks must not block
    /// new casts, auto attacks or cast-end cleanup.</summary>
    public bool HasPendingDirectHits
    {
        get
        {
            for (int i = 0; i < PendingPlayerHits.Count; i++)
            {
                if (!PendingPlayerHits[i].IsDotTick)
                {
                    return true;
                }
            }

            return false;
        }
    }

    public HashSet<int> DirtyInventorySlots { get; } = [];

    public long Sollant { get; set; } = 10_000L;

    public Dictionary<int, ActiveQuestState> ActiveQuests { get; } = [];

    public Dictionary<int, AchievementProgressState> Achievements { get; } = [];

    public int LastSocialActionId { get; set; }

    public DateTimeOffset LastSocialActionUtc { get; set; } = DateTimeOffset.MinValue;

    public Dictionary<int, ActiveAbnormalState> ActiveAbnormals { get; } = [];

    public bool HasMoveDisableAbnormal => ActiveAbnormals.Values.Any(a => a.DisablesMove);

    public bool HasAttackDisableAbnormal => ActiveAbnormals.Values.Any(a => a.DisablesAttack);

    public bool HasDefenseDisableAbnormal => ActiveAbnormals.Values.Any(a => a.DisablesDefense);

    public CharacterInventoryEntity GrantInventoryItem(int itemTemplateId, int quantity)
    {
        int safeQty = Math.Max(1, quantity);
        List<CharacterInventoryEntity> list = Inventory as List<CharacterInventoryEntity> ?? [.. Inventory];
        CharacterInventoryEntity? existing = list.FirstOrDefault(i => i.ItemTemplateId == itemTemplateId);
        if (existing is not null)
        {
            existing.Quantity += safeQty;
            Inventory = list;
            DirtyInventorySlots.Add(existing.BagSlot);
            return existing;
        }

        var usedSlots = list.Select(i => i.BagSlot).ToHashSet();
        int bagSlot = 0;
        while (usedSlots.Contains(bagSlot))
        {
            bagSlot++;
        }

        long itemGuid = 2_892_951_727_577_600_000L + (Math.Abs(unchecked((long)CharacterId)) % 1_000_000L) + 200L + bagSlot;
        var created = new CharacterInventoryEntity
        {
            CharacterId = unchecked((long)CharacterId),
            BagSlot = bagSlot,
            ItemTemplateId = itemTemplateId,
            Quantity = safeQty,
            ItemGuid = itemGuid,
            AcquiredAt = DateTimeOffset.UtcNow
        };
        list.Add(created);
        Inventory = list;
        DirtyInventorySlots.Add(bagSlot);
        return created;
    }

    public ActiveAbnormalState ApplyAbnormal(AbnormalTemplateRecord template, int durationMs, DateTimeOffset now)
    {
        int cap = Math.Max(1, template.StackCap);
        DateTimeOffset expiresAt = now.AddMilliseconds(Math.Max(100, durationMs));
        if (ActiveAbnormals.TryGetValue(template.AbnormalId, out ActiveAbnormalState? existing))
        {
            existing.Stacks = Math.Min(cap, existing.Stacks + 1);
            if (expiresAt > existing.ExpiresAtUtc)
            {
                existing.ExpiresAtUtc = expiresAt;
            }

            return existing;
        }

        var state = new ActiveAbnormalState
        {
            AbnormalId = template.AbnormalId,
            NameKey = template.NameKey,
            IsDebuff = template.IsDebuff,
            Stacks = 1,
            StackCap = cap,
            DisablesMove = template.DisablesMove,
            DisablesAttack = template.DisablesAttack,
            DisablesDefense = template.DisablesDefense,
            ExpiresAtUtc = expiresAt
        };
        ActiveAbnormals[template.AbnormalId] = state;
        return state;
    }

    // Kastleton Fountain (PropEntityId = 60648, verified kastleton.pcapng [24947]/[30739..31253]) runtime state.
    public bool KastletonFountainSpawned { get; set; }
    public bool KastletonFountainActive { get; set; }
    public int KastletonFountainStateFlag { get; set; } = 46;
    public int KastletonFountainChannelSeq { get; set; } = 1830;
    public int KastletonFountainNextActionIndex { get; set; }
    public uint KastletonFountainPendingActionCode { get; set; }
    public int KastletonFountainPendingChannelSeq { get; set; }
    public DateTimeOffset? KastletonFountainChannelCompleteAtUtc { get; set; }
    public DateTimeOffset? KastletonFountainResetOffAtUtc { get; set; }
}

public sealed class ActiveQuestState
{
    public required int QuestId { get; init; }
    public required string NameKey { get; init; }
    public required string Chapter { get; init; }
    public int Progress { get; set; }
    public int Goal { get; init; } = 1;
    public bool Completed { get; set; }
    public required DateTimeOffset AcceptedAtUtc { get; init; }
}

public sealed class AchievementProgressState
{
    public required int AchievementId { get; init; }
    public required string RewardKey { get; init; }
    public int Progress { get; set; }
    public int GoalPoint { get; init; } = 1;
    public bool Completed { get; set; }
    public DateTimeOffset? CompletedAtUtc { get; set; }
}

public sealed class ActiveAbnormalState
{
    public required int AbnormalId { get; init; }
    public required string NameKey { get; init; }
    public required bool IsDebuff { get; init; }
    public int Stacks { get; set; } = 1;
    public required int StackCap { get; init; }
    public required bool DisablesMove { get; init; }
    public required bool DisablesAttack { get; init; }
    public required bool DisablesDefense { get; init; }
    public required DateTimeOffset ExpiresAtUtc { get; set; }
}

/// <summary>
/// Scheduled player skill impact or multi-hit tick dispatched by <see cref="LibertyCore.World.Simulation.WorldSimulationEngine"/>
/// after the cast animation wind-up completes.
/// </summary>
public sealed class PendingPlayerSkillImpact
{
    public required DateTimeOffset ExecSyncDueAtUtc { get; init; }
    public bool ExecSyncSent { get; set; }
    public required DateTimeOffset DueAtUtc { get; init; }
    public required ulong TargetEntityId { get; init; }
    public required int CastSequence { get; init; }
    public required int ActionSlot3 { get; init; }
    public required uint SkillHash { get; init; }
    public required uint EffectId { get; init; }
    public required int RawDamage { get; init; }
    public bool IsCritical { get; init; }
    public bool IsGlancing { get; init; }
    public bool IsHeavyAttack { get; init; }
    public bool IsEvaded { get; init; }
    public int HitCount { get; init; } = 1;
    public int Flag21 { get; init; } = 1;
    public required int HitTimeMs { get; init; }
    public required int ReactionFlags { get; init; }
    public required int CooldownFeatureId { get; init; }
    public required bool IsFinalHitOfCast { get; init; }

    /// <summary>Periodic damage-over-time tick scheduled from a landed skill's <c>Continuous_Damage</c> descriptor.
    /// Ticks skip ExecSync/cast effects and never block cast completion.</summary>
    public bool IsDotTick { get; init; }
}

/// <summary>
/// 5-state tutorial/world NPC AI lifecycle: Idle -> Aggro -> Chase -> Attack -> Evade.
/// </summary>
public enum NpcAiState
{
    Idle = 0,
    Aggro = 1,
    Chase = 2,
    Attack = 3,
    Evade = 4
}

/// <summary>
/// Runtime HP, transform, and tutorial AI combat state tracked per spawned NPC instance in a World session.
/// </summary>
public sealed class NpcRuntimeState
{
    public required ulong EntityId { get; init; }
    public required int NpcTemplateId { get; init; }
    public bool IsWireEncodedNpcId { get; init; }
    public required int MaxHp { get; set; }
    public int Level { get; init; } = 18;
    public float MoveSpeed { get; set; } = 400.0f;
    public float WalkSpeed { get; set; } = 220.0f;
    public float RunSpeed { get; set; } = 400.0f;
    public IReadOnlyList<NpcPatrolWaypoint> PatrolWaypoints { get; set; } = [];
    public int PatrolWaypointIndex { get; set; }
    public int PatrolDirection { get; set; } = 1;
    public DateTimeOffset PatrolPauseUntilUtc { get; set; } = DateTimeOffset.MinValue;
    public float AggroRangeCm { get; init; } = 1200.0f;
    public float CollisionRadiusCm { get; init; } = 50.0f;
    public bool IsHostile { get; init; }
    public NpcAiState AiState { get; set; } = NpcAiState.Idle;
    public float HomeX { get; init; }
    public float HomeY { get; init; }
    public float HomeZ { get; init; }
    public uint HomeHeading { get; init; }
    public int CurrentHp { get; set; }
    public float X { get; set; }
    public float Y { get; set; }
    public float Z { get; set; }
    public uint Heading { get; set; }
    public bool IsAggroed { get; set; }
    public bool HasDiedOnce { get; set; }
    public int NpcCastSequence { get; set; } = 6;
    public DateTimeOffset NextMoveUtc { get; set; } = DateTimeOffset.MinValue;
    public DateTimeOffset NextAttackUtc { get; set; } = DateTimeOffset.MinValue;
    public DateTimeOffset StunnedUntilUtc { get; set; } = DateTimeOffset.MinValue;
    public DateTimeOffset BoundUntilUtc { get; set; } = DateTimeOffset.MinValue;
    public DateTimeOffset? PendingHitAtUtc { get; set; }
    public uint PendingSkillHash { get; set; }
    public uint PendingEffectId { get; set; }
    public int PendingDamage { get; set; }
    public int PendingHitTimeMs { get; set; }
    public DateTimeOffset? RespawnAtUtc { get; set; }
}
