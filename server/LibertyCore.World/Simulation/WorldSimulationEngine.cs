using System.Threading.Channels;
using Google.Protobuf;
using LibertyCore.Shared.Ipc;
using LibertyCore.Shared.Packets;
using LibertyCore.Shared.Persistence;
using LibertyCore.Shared.Protocol;
using LibertyCore.Shared.World;
using LibertyCore.World.Combat;
using LibertyCore.World.Configuration;
using LibertyCore.World.Handlers;
using LibertyCore.World.Networking;
using LibertyCore.World.Spatial;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace LibertyCore.World.Simulation;

/// <summary>
/// Stateful fixed-timestep (20Hz) world/zone simulation orchestrator shared by World and modular-monolith Gateway hosts.
/// Delegates combat impact scheduling, 5-state NPC AI &amp; floor Z-clamping, and tutorial progression to
/// <see cref="CombatAndSkillEngine"/>, <see cref="NpcAiAndPhysicsEngine"/>, and <see cref="TutorialDirector"/>.
/// </summary>
public sealed class WorldSimulationEngine(
    ILogger<WorldSimulationEngine> logger,
    IOptions<WorldOptions> options,
    WorldCommandChannel commandChannel,
    AoiGrid aoiGrid,
    WorldSessionRegistry? sessionRegistry = null,
    IGameDataRepository? gameDataRepository = null,
    CombatAndSkillEngine? combatAndSkillEngine = null,
    NpcAiAndPhysicsEngine? npcAiAndPhysicsEngine = null,
    TutorialDirector? tutorialDirector = null)
{
    private readonly WorldOptions _options = options.Value;
    private readonly HashSet<Guid> _activeSessions = new();
    private readonly TutorialDirector _tutorialDirector = tutorialDirector ?? new TutorialDirector(NullLogger<TutorialDirector>.Instance, gameDataRepository);
    private readonly CombatAndSkillEngine _combatAndSkillEngine = combatAndSkillEngine ??
        new CombatAndSkillEngine(NullLogger<CombatAndSkillEngine>.Instance, tutorialDirector ?? new TutorialDirector(NullLogger<TutorialDirector>.Instance, gameDataRepository), gameDataRepository);
    private readonly NpcAiAndPhysicsEngine _npcAiAndPhysicsEngine = npcAiAndPhysicsEngine ?? new NpcAiAndPhysicsEngine(gameDataRepository);
    private FloorElevationGrid _floorGrid = new();
    private ZoneLifecycleState _state = new ZoneIdleState();
    private long _tickCount;

    public async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        int tickRateHz = _options.TickRateHz > 0 ? _options.TickRateHz : 20;
        double fixedDeltaTime = 1.0 / tickRateHz;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(fixedDeltaTime));

        _state = new ZoneRunningState(0);
        _floorGrid = FloorElevationGrid.LoadFromCatalogOrDisk(gameDataRepository);
        logger.LogInformation(
            "Loaded walkable floor elevation grid (nav_zone_20212.json): {CellCount} floor cells.",
            _floorGrid.TotalCellCount);
        if (gameDataRepository is not null)
        {
            WorldTemplateCatalog catalog = await gameDataRepository.LoadWorldCatalogAsync(stoppingToken).ConfigureAwait(false);
            (int hydratedSkills, int hydratedBindings, int hydratedCombos) = SkillDefinitionRegistry.Default.HydrateFromCatalog(catalog);
            logger.LogInformation(
                "SkillDefinitionRegistry hydrated from client probe catalog: TotalSkills={TotalSkills} (+{HydratedSkills} catalog), WeaponBindings={Bindings}, ComboLinks={Combos}.",
                SkillDefinitionRegistry.Default.Count,
                hydratedSkills,
                hydratedBindings,
                hydratedCombos);
            logger.LogInformation(
                "World catalog ready (Source={Source}): skills={SkillCount}, skill_effects={EffectCount}, skill_sets={SetCount}, skillset_combos={ComboCount}, items={ItemCount}, npcs={NpcCount}, quests={QuestCount}, shops={ShopCount}, loot={LootCount}, morphs={MorphCount}, zones={ZoneCount}, world_objects={WorldObjectCount}, static_npc_spawns={SpawnCount}, zone_safe_points={SafePointCount}.",
                catalog.LoadedFromPostgres ? "PostgreSQL:libertycore" : "EmbeddedJson",
                catalog.Skills.Count,
                catalog.SkillEffects?.Count ?? 0,
                catalog.SkillSets?.Count ?? 0,
                catalog.SkillSetCombos?.Count ?? 0,
                catalog.Items.Count,
                catalog.Npcs.Count,
                catalog.Quests.Count,
                catalog.Shops?.Count ?? 0,
                catalog.Loot?.Count ?? 0,
                catalog.Morphs?.Count ?? 0,
                catalog.Zones?.Count ?? 0,
                catalog.WorldObjects?.Count ?? 0,
                catalog.StaticNpcSpawns.Count,
                catalog.SafePoints.Count);
        }

        logger.LogInformation(
            "LibertyCore.World started at {TickRateHz}Hz ({State}).",
            tickRateHz,
            DescribeState(_state));

        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                try
                {
                    StepTick(fixedDeltaTime);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
                {
                    logger.LogError(ex, "Unhandled exception on world tick {TickNumber}.", _tickCount);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Clean shutdown.
        }
        finally
        {
            _state = new ZoneStoppingState(_tickCount);
            logger.LogInformation("LibertyCore.World stopped ({State}).", DescribeState(_state));
        }
    }

    private void StepTick(double deltaTimeSeconds)
    {
        DrainInboundCommands();

        _tickCount++;
        _state = new ZoneRunningState(_tickCount);
        _ = deltaTimeSeconds;

        if (sessionRegistry is null)
        {
            return;
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        bool regenTick = (_tickCount % 20) == 0;

        foreach (WorldSessionRegistry.ActiveWorldSession active in sessionRegistry.GetActiveSessions())
        {
            StepActiveSession(active.Session, active.OutboundWriter, now, regenTick);
        }
    }

    /// <summary>
    /// Open-World (20212) sessions only simulate (hub streaming, NPC AI, hits, regen) after the client
    /// confirmed map load (<see cref="WorldSessionState.PostSpawnUnlocked"/>); spawns sent during the
    /// loading screen are dropped by TL.exe and would leave invisible, aggressive NPCs.
    /// </summary>
    public static bool IsSessionReadyForSimulation(WorldSessionState session) =>
        session.KeyExchangeCompleted &&
        session.CutsceneCompleted &&
        (session.ZoneId != WorldPacketRouter.OpenWorldZoneId || session.PostSpawnUnlocked);

    private void StepActiveSession(
        WorldSessionState session,
        ChannelWriter<RawPacketFrame> outboundWriter,
        DateTimeOffset now,
        bool regenTick)
    {
        if (!IsSessionReadyForSimulation(session))
        {
            return;
        }

        lock (session.SyncRoot)
        {
            StepPendingEscapeWarp(session, outboundWriter, now);
            StepSessionAbnormals(session, now);
            StepPendingPlayerHits(session, outboundWriter, now);
            StepSessionRespawns(session, outboundWriter, now);
            _tutorialDirector.StepEncounterTriggers(session, now, outboundWriter);

            if (regenTick)
            {
                StepSessionVitalsRegen(session, outboundWriter, now);
                if (session.ZoneId == WorldPacketRouter.OpenWorldZoneId)
                {
                    List<RawPacketFrame> hubBatch = [];
                    if (WorldPacketRouter.TryStreamNearbyOpenWorldHubsLocked(session, gameDataRepository, hubBatch) > 0)
                    {
                        outboundWriter.TryWrite(new RawPacketFrame(
                            WorldOpcodes.Lz4BatchS2C,
                            Lz4BlockCodec.EncodeBatchedFrames([.. hubBatch])));
                    }
                }
            }

            StepTutorialNpcAi(session, outboundWriter, now);
            StepNpcStateRefresh(session, outboundWriter, now);
        }
    }

    /// <summary>
    /// Retail repeats the per-NPC 0x12346F69 body about once per second for NPCs near the player
    /// (capture 2026-12-14, Kastleton zone 20000). The body is the captured bytes from <c>state_hex</c>.
    /// </summary>
    public void StepNpcStateRefresh(
        WorldSessionState session,
        ChannelWriter<RawPacketFrame> outboundWriter,
        DateTimeOffset now)
    {
        List<RawPacketFrame> frames = [];
        lock (session.SyncRoot)
        {
            foreach (NpcRuntimeState npc in session.SpawnedNpcs.Values)
            {
                if (string.IsNullOrEmpty(npc.StateHex) || now < npc.NextStateRefreshUtc)
                {
                    continue;
                }

                float dx = npc.X - session.X;
                float dy = npc.Y - session.Y;
                if ((dx * dx) + (dy * dy) > 3500f * 3500f)
                {
                    continue;
                }

                npc.NextStateRefreshUtc = now.AddSeconds(1);
                frames.Add(new RawPacketFrame(
                    WorldOpcodes.ZoneNpcSpawnStateNotifyS2C,
                    Convert.FromHexString(npc.StateHex)));
            }
        }

        if (frames.Count > 0)
        {
            outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.Lz4BatchS2C, Lz4BlockCodec.EncodeBatchedFrames(frames.ToArray())));
        }
    }

    internal void StepPendingPlayerHits(
        WorldSessionState session,
        ChannelWriter<RawPacketFrame> outboundWriter,
        DateTimeOffset now) =>
        _combatAndSkillEngine.StepPendingPlayerHits(session, outboundWriter, now);

    /// <summary>
    /// Completes a pending ESC -> Escape 10.5s channel by warping the player to the zone safe point
    /// and emitting [S2C] 0x12344A7B + 0x12347A6C + 0x12344432 + 0x12344A7C (verified 121929.pcapng [287..290]).
    /// </summary>
    public void StepPendingEscapeWarp(
        WorldSessionState session,
        ChannelWriter<RawPacketFrame> outboundWriter,
        DateTimeOffset now)
    {
        if (session.PendingEscapeWarpAtUtc is not DateTimeOffset dueAt || now < dueAt)
        {
            return;
        }

        session.PendingEscapeWarpAtUtc = null;
        float destX = session.PendingEscapeDestX;
        float destY = session.PendingEscapeDestY;
        float destZ = session.PendingEscapeDestZ;
        uint destHeading = session.PendingEscapeDestHeading;

        session.X = destX;
        session.Y = destY;
        session.Z = destZ;
        session.AnchorX = destX;
        session.AnchorY = destY;
        session.AnchorZ = destZ;
        session.Heading = destHeading;
        session.HasPlaintextPosition = true;
        session.InCombatStance = false;
        List<RawPacketFrame> escapeMorphCleanup = [];
        WorldPacketRouter.AppendMorphCleanupFramesLocked(session, escapeMorphCleanup);
        session.IsMorphed = false;
        session.MoveSpeed = 600.0f;
        session.CurrentTargetEntityId = 0;
        session.PrimaryCombatNpcEntityId = 0;
        session.PendingPlayerHits.Clear();

        foreach (NpcRuntimeState npc in session.SpawnedNpcs.Values)
        {
            npc.IsAggroed = false;
            npc.AiState = NpcAiState.Idle;
            npc.PendingHitAtUtc = null;
        }

        int warpSeq = session.ActorStateSequence += 2;
        session.EscapeWarpStateSeq = warpSeq;
        int castSeq = session.EscapeCastStateSeq > 0 ? session.EscapeCastStateSeq : 50;

        var warpState = new ZoneActorStateNotify
        {
            StateHash = 1804019852u,
            EntityId = session.EntityId,
            SlotType = 52u,
            TargetEntityId = session.EntityId,
            StateFlagA = 1,
            StateFlagB = 1,
            LifeMode = 2,
            Transform = new WorldTransform
            {
                Position = new WorldVector3 { X = destX, Y = destY, Z = destZ },
                Heading = destHeading
            },
            Sequence = warpSeq,
            ActorFlags = 2
        };

        var warpNotify = new ZoneEscapeWarpNotify
        {
            Destination = new WorldVector3 { X = destX, Y = destY, Z = destZ },
            ZoneGuid = 242411974899286249UL,
            SubZoneGuid = 242411974899286249UL,
            Reason = 13u,
            Flag7 = 1u
        };

        var clearCastState = new ZoneActorStateRemoveNotify
        {
            StateHash = 1892989188u,
            EntityId = session.EntityId,
            SlotType = 50u,
            TargetEntityId = session.EntityId,
            Sequence = castSeq,
            Flag6 = 1
        };

        foreach (RawPacketFrame mf in escapeMorphCleanup)
        {
            outboundWriter.TryWrite(mf);
        }
        outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.ZoneActorStateNotifyS2C, warpState.ToByteArray()));
        outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.ZoneEscapeWarpNotifyS2C, warpNotify.ToByteArray()));
        outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.ZoneEscapeTeleportTriggerS2C, ReadOnlyMemory<byte>.Empty));
        outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.ZoneActorStateRemoveNotifyS2C, clearCastState.ToByteArray()));

        logger.LogInformation(
            "World [Escape] Completed Escape channel -> [S2C] 0x{Warp:X8} Dest=({X:F1}, {Y:F1}, {Z:F1}) on session {SessionId}.",
            WorldOpcodes.ZoneEscapeWarpNotifyS2C,
            destX,
            destY,
            destZ,
            session.SessionId);
    }

    internal void StepTutorialNpcAi(
        WorldSessionState session,
        ChannelWriter<RawPacketFrame> outboundWriter,
        DateTimeOffset now) =>
        _npcAiAndPhysicsEngine.StepTutorialNpcAi(session, _floorGrid, outboundWriter, now);

    private void StepSessionRespawns(
        WorldSessionState session,
        ChannelWriter<RawPacketFrame> outboundWriter,
        DateTimeOffset now)
    {
        if (session.RespawningNpcs.Count == 0)
        {
            return;
        }

        for (int i = session.RespawningNpcs.Count - 1; i >= 0; i--)
        {
            NpcRuntimeState npc = session.RespawningNpcs[i];
            if (npc.RespawnAtUtc is not { } respawnAt || now < respawnAt)
            {
                continue;
            }

            npc.RespawnAtUtc = null;
            if (gameDataRepository?.CachedCatalog is { } catalog &&
                catalog.Npcs.TryGetValue(npc.NpcTemplateId, out NpcTemplateEntity? tmpl))
            {
                if (tmpl.MaxHp > 0)
                {
                    npc.MaxHp = tmpl.MaxHp;
                }

                if (tmpl.MoveSpeed > 0)
                {
                    npc.MoveSpeed = tmpl.MoveSpeed;
                }
            }

            npc.HasDiedOnce = false;
            npc.AiState = NpcAiState.Idle;
            npc.CurrentHp = npc.MaxHp;
            npc.X = npc.HomeX;
            npc.Y = npc.HomeY;
            npc.Z = npc.HomeZ;
            npc.Heading = npc.HomeHeading;
            npc.IsAggroed = false;
            npc.PendingHitAtUtc = null;
            npc.NextMoveUtc = now.AddMilliseconds(500);
            npc.NextAttackUtc = now.AddSeconds(2);

            session.RespawningNpcs.RemoveAt(i);
            session.SpawnedNpcs[npc.EntityId] = npc;

            outboundWriter.TryWrite(new RawPacketFrame(
                WorldOpcodes.ZoneNpcSpawnNotifyS2C,
                WorldPacketRouter.BuildNpcSpawnNotify(npc).ToByteArray()));

            logger.LogDebug(
                "Tutorial NPC {EntityId} (Template={TemplateId}) respawned at home ({X}, {Y}, {Z}) on session {SessionId}.",
                npc.EntityId,
                npc.NpcTemplateId,
                npc.X,
                npc.Y,
                npc.Z,
                session.SessionId);
        }
    }

    private static void StepSessionVitalsRegen(
        WorldSessionState session,
        ChannelWriter<RawPacketFrame> outboundWriter,
        DateTimeOffset now)
    {
        if (!session.IsAlive)
        {
            return;
        }

        bool outOfCombat = (now - session.LastDamageTakenUtc) >= TimeSpan.FromSeconds(4);
        bool activelyBlocking = now <= session.BlockActiveUntilUtc;

        int hpGain = outOfCombat && session.CurrentHp < session.MaxHp
            ? Math.Min(180, session.MaxHp - session.CurrentHp)
            : 0;
        int mpStep = session.MaxMp <= 500 ? (outOfCombat ? 25 : 12) : (outOfCombat ? 120 : 45);
        int mpGain = session.CurrentMp < session.MaxMp
            ? Math.Min(mpStep, session.MaxMp - session.CurrentMp)
            : 0;
        int staminaDelta = session.IsMorphed
            ? -Math.Min(10, session.CurrentStamina)
            : (!activelyBlocking && session.CurrentStamina < session.MaxStamina
                ? Math.Min(20, session.MaxStamina - session.CurrentStamina)
                : 0);

        if (hpGain <= 0 && mpGain <= 0 && staminaDelta == 0)
        {
            return;
        }

        session.CurrentHp += hpGain;
        session.CurrentMp += mpGain;
        session.CurrentStamina = Math.Clamp(session.CurrentStamina + staminaDelta, 0, session.MaxStamina);

        if (session.IsMorphed && session.CurrentStamina <= 0)
        {
            List<RawPacketFrame> morphCleanup = [];
            WorldPacketRouter.AppendMorphCleanupFramesLocked(session, morphCleanup);
            foreach (RawPacketFrame mf in morphCleanup)
            {
                outboundWriter.TryWrite(mf);
            }
        }

        var delta = new ZonePlayerStatsDelta
        {
            HpStateOrCurrent = new ZoneStatIntValue { Value = session.CurrentHp & ~1 },
            CurrentHp = new ZoneStatIntValue { Value = session.CurrentHp & ~1 },
            CurrentMp = new ZoneStatIntValue { Value = session.CurrentMp },
            LevelSummary = new ZonePlayerLevelSummary
            {
                Summary = new ZonePlayerLevelValue { Id = 12, Value = session.ActiveWeaponSlot == 1 ? 804 : 3344 },
                Tier = session.ActiveWeaponSlot == 1 ? 3 : 5
            },
            Entries =
            {
                new ZoneStatEntry { StatId = 28, BaseValue = session.MaxMp, TotalValue = session.MaxMp }
            }
        };
        if (staminaDelta != 0 || session.CurrentStamina < session.MaxStamina)
        {
            delta.CurrentStamina = new ZoneStatIntValue { Value = session.CurrentStamina };
        }

        var regenDelta = new ZonePlayerStatsUpdate
        {
            Delta = delta,
            UnknownField2 = ByteString.Empty
        };
        outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.ZonePlayerStatsUpdateS2C, regenDelta.ToByteArray()));
    }

    private void DrainInboundCommands()
    {
        while (commandChannel.Reader.TryRead(out WorldCommand command))
        {
            HandleCommand(command);
        }
    }

    private void HandleCommand(WorldCommand command)
    {
        switch (command)
        {
            case ClientConnectedCommand connected:
                _activeSessions.Add(connected.SessionId);
                logger.LogDebug("Session {SessionId} registered in world.", connected.SessionId);
                break;

            case ClientDisconnectedCommand disconnected:
                _activeSessions.Remove(disconnected.SessionId);
                aoiGrid.RemoveEntity(disconnected.SessionId);
                logger.LogDebug("Session {SessionId} removed from world.", disconnected.SessionId);
                break;

            case InboundPacketCommand inbound:
                HandleInboundPacket(inbound.SessionId, inbound.Envelope);
                break;

            case ReviveCharacterCommand revive:
                logger.LogInformation(
                    "Queued safe-place revive for CharacterId={CharacterId} on session {SessionId}.",
                    revive.CharacterId,
                    revive.SessionId);
                break;
        }
    }

    private void HandleInboundPacket(Guid sessionId, PacketEnvelope envelope)
    {
        switch (envelope)
        {
            case GateEnterWorldRequestPacket enterWorld:
                aoiGrid.UpdateEntity(sessionId, -856133.625f, 630478.1875f);
                logger.LogInformation(
                    "World placed CharacterId={CharacterId} for session {SessionId} into tutorial zone 20202 AoI grid.",
                    enterWorld.Payload.CharacterId,
                    sessionId);
                break;

            case GateCreateCharacterRequestPacket createChar:
                logger.LogInformation(
                    "World registered created character '{Name}' (WorldCode={WorldCode}) for session {SessionId}.",
                    createChar.Payload.Character?.CharacterName ?? "<unknown>",
                    createChar.Payload.WorldCode,
                    sessionId);
                break;

            case UnknownPacket unknown:
                logger.LogDebug(
                    "World received unverified opcode 0x{Opcode:X8} from session {SessionId} ({Length} bytes).",
                    unknown.Opcode,
                    sessionId,
                    unknown.Payload.Length);
                break;

            case MalformedPacket malformed:
                logger.LogDebug(
                    "World ignored malformed packet notice from session {SessionId}: {Reason}",
                    sessionId,
                    malformed.Reason);
                break;

            default:
                logger.LogDebug("World observed {EnvelopeType} for session {SessionId}.", envelope.GetType().Name, sessionId);
                break;
        }
    }

    public static int StepSessionAbnormals(WorldSessionState session, DateTimeOffset now)
    {
        if (session.ActiveAbnormals.Count == 0)
        {
            return 0;
        }

        List<int>? expiredIds = null;
        foreach ((int abnormalId, ActiveAbnormalState state) in session.ActiveAbnormals)
        {
            if (now >= state.ExpiresAtUtc)
            {
                expiredIds ??= [];
                expiredIds.Add(abnormalId);
            }
        }

        if (expiredIds is null)
        {
            return 0;
        }

        foreach (int id in expiredIds)
        {
            session.ActiveAbnormals.Remove(id);
        }

        return expiredIds.Count;
    }

    private static string DescribeState(ZoneLifecycleState state) => state switch
    {
        ZoneIdleState => "Idle",
        ZoneRunningState running => $"Running@Tick:{running.TickNumber}",
        ZoneStoppingState stopping => $"Stopping@Tick:{stopping.FinalTickNumber}"
    };
}
