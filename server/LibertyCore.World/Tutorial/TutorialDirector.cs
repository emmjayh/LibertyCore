using System.Threading.Channels;
using Google.Protobuf;
using LibertyCore.Shared.Packets;
using LibertyCore.Shared.Persistence;
using LibertyCore.Shared.Protocol;
using LibertyCore.World.Networking;
using Microsoft.Extensions.Logging;

namespace LibertyCore.World.Handlers;

/// <summary>
/// Modular state machine for opening tutorial progression (Zone 20202 -> Open World 20212):
/// <c>TLTutorial.json</c> + <c>Content/TutorialCondition/*.json</c> milestones, barrier/fog-wall despawns,
/// Shift Dash Morph capsule/speed sync, and the final tutorial boss HP-threshold (24/2600 ~1%) interruption + closing cutscene.
/// </summary>
public sealed class TutorialDirector(
    ILogger<TutorialDirector> logger,
    IGameDataRepository? gameDataRepository = null)
{
    public const ulong TutorialQuestId = 7015825462339568901UL;
    public const uint BossNpcTemplatePrimary = 2020016u;
    public const uint BossNpcTemplateAlt = 20060016u;

    public const string NightmareGuideSequence = "CS_FI_FD_NightmareGuide";
    public const string NightmareWallLightSequence = "CS_FI_FD_NightmareBaseLight_Wall";
    public const string NightmareThunderSequence = "CS_FI_FD_NightmareThunder";
    public const string NightmareThunderLowSequence = "CS_FI_FD_NightmareThunder_Low";

    // Verified ServerAchievementGUIDs from TLContentsOpen.json + retail 110200.pcapng (0x1234462D / 0x12344629):
    public const ulong ContentFixedQuickSlotStart = 0x454B381A29124EB4UL;
    public const ulong ContentFixedQuickSlot = 0x454B381529124EB4UL;      // CO_FixedQuickSlot
    public const ulong ContentHubMenuStart = 0x45BE395329C1DDBDUL;
    public const ulong ContentHubMenu = 0x45BE395229C1DDBDUL;             // CO_HubMenu
    public const ulong ContentPadOperationStart = 0x45BE39102A42A54DUL;
    public const ulong ContentPadOperation = 0x45BE39132A42A54AUL;        // CO_PadOperation (HUD Key Guide)
    public const ulong ContentSkillTabStart = 0x454B38182910BC58UL;
    public const ulong ContentSkillTab = 0x454B381B2910BC58UL;            // CO_Skill (MainMenuSkill / Skills Tab 'K')
    public const ulong ContentWeaponSwapStart = 0x454B381729124EA3UL;
    public const ulong ContentWeaponSwap = 0x454B381629124EA3UL;          // CO_WeaponSwap ('Y' Weapon Swap)
    public const ulong ContentPolymorphMobilityStart = 0x454B385C2828CEB4UL;
    public const ulong ContentPolymorphMobility = 0x454B385F2828CEB4UL;   // CO_PolymorphMobility (Dash/Glide Morph)
    public const ulong ContentPolymorph = 0x454B38132880F999UL;           // CO_Polymorph
    public const ulong ContentWorldMap = 0x454B381628290010UL;            // CO_WorldMap
    public const ulong ContentMiniMap = 0x45BE395829C1E555UL;             // CO_MiniMap
    public const ulong ContentCodex = 0x454B38132881359CUL;               // CO_Codex
    public const ulong ContentInventory = 0x454B381F2910BCB4UL;           // CO_Inventory
    public const ulong ContentCharacter = 0x45BE390129C1DCF5UL;           // CO_Character

    public const ulong Boss1MilestoneStart = 0x455D381128EC1CEEUL;
    public const ulong Boss1MilestoneDone = 0x455D3849291BD26FUL;
    public const ulong Boss2MilestoneStart = 0x455D381428EC1D69UL;
    public const ulong Boss2MilestoneDone = 0x455D384E291BD281UL;
    public const ulong Mob3MilestoneStart = 0x455D381A28EC1D9FUL;
    public const ulong Mob3MilestoneDone = 0x455D384F291BD286UL;
    public const ulong WeaponSwapMilestoneStart = 0x455D38102AA85A52UL;
    public const ulong WeaponSwapMilestoneDone = 0x455D38132AA85A52UL;
    public const ulong Boss2DefenceObjectiveId = 7159940555926228772UL;

    public static RawPacketFrame BuildOpenWorldContentsOpenSnapshot()
    {
        // Verified from captures/kastleton.pcapng [45] (0x12340168, 2802B):
        // Complete 95-entry TLContentsOpen snapshot unlocking open-world NPC interaction, shops, storage,
        // crafting, contracts, waypoints, world map, teleporters, grappling, and morphs in UE4.
        ReadOnlySpan<ulong> guids =
        [
            0xFB5538DD2F7A0F8AUL, 0xFB5538A62F7A0E12UL, 0xFB5538DA2F7A0F8AUL, 0xFB5538DB2F7A0F8AUL, 0xFB5538D82F7A0F8AUL,
            0xFB5538D92F7A0F8AUL, 0xFB5538DE2F7A0F8AUL, 0xFB5538DF2F7A0F8AUL, 0xFB5538DC2F7A0F8AUL, 0xFB5538C22F7A0F8AUL,
            0xFB5538E92F7A2C98UL, 0xFB5538C32F7A0F8AUL, 0xFB5538E82F7A2C98UL, 0xFB5538C02F7A0F8AUL, 0xFB5538EB2F7A2C98UL,
            0xFB5538C12F7A0F8AUL, 0xFB5538EA2F7A2C98UL, 0xFB5538C62F7A0F8AUL, 0xFB5538CC2F7A101DUL, 0xFB5538ED2F7A2C98UL,
            0xFB5538C72F7A0F8AUL, 0xFB5538EC2F7A2C98UL, 0xFB5538C42F7A0F8AUL, 0xFB5538EF2F7A2C98UL, 0xFB5539332F7A349FUL,
            0xFB5538C52F7A0F8AUL, 0xFB5538CF2F7A101DUL, 0xFB5538EE2F7A2C98UL, 0xFB5538CA2F7A0F8AUL, 0xFB5538E12F7A2C98UL,
            0xFB5539092F7A349FUL, 0xFB5538CB2F7A0F8AUL, 0xFB5538E02F7A2C98UL, 0xFB5538C82F7A0F8AUL, 0xFB5538E32F7A2C98UL,
            0xFB5538E62F7A2C98UL, 0xFB5538E72F7A2C98UL, 0xFB55390B2F7A349FUL, 0xFB5538E42F7A2C98UL, 0xFB5538E52F7A2C98UL,
            0xFB55390D2F7A349FUL, 0xFB5539122F7A2C98UL, 0xFB5539012F7A349FUL, 0xFB5539132F7A2C98UL, 0xFB5539002F7A349FUL,
            0xFB5539062F7A349FUL, 0xFB5539072F7A349FUL, 0xFB5539042F7A349FUL, 0xFB5539052F7A349FUL, 0xFB55390A2F7A349FUL,
            0xFB5539082F7A349FUL, 0xFB55390E2F7A349FUL, 0xFB55390F2F7A349FUL, 0xFB55390C2F7A349FUL, 0xFB5539322F7A349FUL,
            0xFB5539232F7A44E3UL, 0xFB5539202F7A44E3UL, 0xFB5539212F7A44E3UL, 0xFB55392A2F7A44E4UL, 0xFB55395C2F7A4A57UL,
            0xFB5539262F7A44E3UL, 0xFB55395D2F7A4A57UL, 0xFB5539272F7A44E3UL, 0xFB5539242F7A44E3UL, 0xFB5539252F7A44E3UL,
            0xFB55392B2F7A44E4UL, 0xFB5539282F7A44E4UL, 0xFB5539292F7A44E4UL, 0xFB55392E2F7A44E4UL, 0xFB55392F2F7A44E4UL,
            0xFB5539752F7A4B0BUL, 0xFB55392C2F7A44E4UL, 0xFB55392D2F7A44E4UL, 0xFB5539422F7A4A57UL, 0xFB5539432F7A4A57UL,
            0xFB5539402F7A4A57UL, 0xFB5539412F7A4A57UL, 0xFB5539462F7A4A57UL, 0xFB5539472F7A4A57UL, 0xFB5539442F7A4A57UL,
            0xFB5539452F7A4A57UL, 0xFB55394A2F7A4A57UL, 0xFB55394B2F7A4A57UL, 0xFB5539482F7A4A57UL, 0xFB5539492F7A4A57UL,
            0xFB55397A2F7A4B0BUL, 0xFB55397B2F7A4B0BUL, 0xFB5539782F7A4B0BUL, 0xFB5539792F7A4B0BUL, 0xFB55397E2F7A4B0BUL,
            0xFB55397F2F7A4B0BUL, 0xFB55397C2F7A4B0BUL, 0xFB55397D2F7A4B0BUL, 0xFB5539622F7A4B0BUL, 0xFB5539632F7A4B0BUL
        ];
        byte[] tail = Convert.FromHexString("10011A0D120B0880DEBDCFD4FFFFFFFF01");
        using var ms = new MemoryStream(2850);
        using (var cos = new CodedOutputStream(ms, leaveOpen: true))
        {
            foreach (ulong guid in guids)
            {
                using var ems = new MemoryStream(32);
                using (var ecos = new CodedOutputStream(ems, leaveOpen: true))
                {
                    ecos.WriteTag(1, WireFormat.WireType.Varint);
                    ecos.WriteUInt64(guid);
                }
                ems.Write(tail);
                cos.WriteTag(1, WireFormat.WireType.LengthDelimited);
                cos.WriteBytes(ByteString.CopyFrom(ems.ToArray()));
            }
        }
        return new RawPacketFrame(WorldOpcodes.ZoneContentsOpenSnapshotS2C, ms.ToArray());
    }

    public static void AppendContentUnlock(
        List<RawPacketFrame> batch,
        ulong unlockGuid,
        DateTimeOffset now,
        ulong startGuid = 0UL)
    {
        var ts = new GateTimestamp
        {
            Seconds = now.ToUnixTimeSeconds(),
            Nanos = (int)((now.Ticks % TimeSpan.TicksPerSecond) * 100)
        };
        if (startGuid != 0UL)
        {
            batch.Add(new RawPacketFrame(
                WorldOpcodes.ZoneQuestTimerDoneS2C,
                new ZoneQuestTimestampNotify { EntryId = startGuid, ServerTime = ts }.ToByteArray()));
        }

        batch.Add(new RawPacketFrame(
            WorldOpcodes.ZoneQuestTimerStartS2C,
            new ZoneQuestTimestampNotify { EntryId = unlockGuid, ServerTime = ts }.ToByteArray()));
    }

    public static RawPacketFrame BuildTutorialMilestoneSyncFrame(params byte[] encodedBytes) =>
        new(
            WorldOpcodes.ZoneSkillMenuSyncResponseS2C,
            new ZoneSkillMenuSyncResponse { SyncState = ByteString.CopyFrom(encodedBytes) }.ToByteArray());

    public static void AppendSkillsTabUnlock(List<RawPacketFrame> batch, DateTimeOffset now)
    {
        // Retail 110200.pcapng [526..529]: CO_Skill (0x454B381B2910BC58 -> MainMenuSkill) + Defence objective completion.
        AppendContentUnlock(batch, ContentSkillTab, now, ContentSkillTabStart);
        batch.Add(new RawPacketFrame(
            WorldOpcodes.ZoneQuestObjectiveProgressS2C,
            new ZoneQuestStepProgressNotify { ObjectiveId = Boss2DefenceObjectiveId, Count = 1, QuestId = TutorialQuestId }.ToByteArray()));
        batch.Add(new RawPacketFrame(
            WorldOpcodes.ZoneQuestObjectiveDoneS2C,
            new ZoneQuestStepNotify { ObjectiveId = Boss2DefenceObjectiveId, QuestId = TutorialQuestId }.ToByteArray()));
    }

    public static RawPacketFrame BuildLevelSequenceStartFrame(string sequenceName, DateTimeOffset now, int elapsedMs = 0)
    {
        var msg = new ZoneLevelSequenceStartNotify
        {
            SequenceName = sequenceName,
            StartTime = new GateTimestamp
            {
                Seconds = now.ToUnixTimeSeconds(),
                Nanos = (int)((now.Ticks % TimeSpan.TicksPerSecond) * 100)
            }
        };
        if (elapsedMs > 0)
        {
            msg.ElapsedMs = elapsedMs;
        }

        return new RawPacketFrame(WorldOpcodes.ZoneLevelSequenceStartNotifyS2C, msg.ToByteArray());
    }

    public static RawPacketFrame BuildLevelSequenceStopFrame(string sequenceName) =>
        new(WorldOpcodes.ZoneLevelSequenceStopNotifyS2C, new ZoneAudioCueNotify { CueName = sequenceName }.ToByteArray());

    public WorldObjectRecord? ResolveWorldObject(ulong propEntityId)
    {
        if (gameDataRepository is not null &&
            gameDataRepository.WorldObjects.TryGetValue(propEntityId, out WorldObjectRecord? obj))
        {
            return obj;
        }

        return null;
    }

    public TutorialStepDefinition? ResolveTutorialStep(string stepName)
    {
        if (gameDataRepository?.CachedCatalog?.TutorialSteps is { Count: > 0 } steps &&
            steps.TryGetValue(stepName, out TutorialStepDefinition? def))
        {
            return def;
        }

        return null;
    }

    public ZoneTutorialStepNotify BuildTutorialStepNotify(string stepName)
    {
        TutorialStepDefinition? def = ResolveTutorialStep(stepName);
        if (def is not null && !string.IsNullOrWhiteSpace(def.ConditionBlueprintName))
        {
            logger.LogDebug(
                "TutorialDirector: Emitting tutorial step {Step} linked to {Blueprint} ({Events} BP hooks, Widget={Widget}).",
                def.RowName,
                def.ConditionBlueprintName,
                def.ConditionEventCount,
                def.WidgetKey);
            return new ZoneTutorialStepNotify { StepName = def.RowName };
        }

        return new ZoneTutorialStepNotify { StepName = stepName };
    }

    public static bool IsTutorialBoss(WorldSessionState session, NpcRuntimeState npc) =>
        session.ZoneId == WorldPacketRouter.TutorialZoneId &&
        (npc.NpcTemplateId == BossNpcTemplatePrimary || npc.NpcTemplateId == BossNpcTemplateAlt);

    /// <summary>
    /// Weapon swapping (Y) and secondary weapon (Longbow, slot 1) remain locked during Gate 1 &amp; Room 2
    /// until TutorialDirector unlocks Stage 2 (<c>45_Tutorial_FI_WeaponSwap_00</c>).
    /// </summary>
    public static bool IsWeaponSwapUnlocked(WorldSessionState session) =>
        session.ZoneId != WorldPacketRouter.TutorialZoneId || session.TutorialStage >= 2;

    /// <summary>
    /// Q Defense Block (Iron Point Parry, 1926432504 -> 1936926228) remains locked during Gate 1 (Boss 1)
    /// until Tutorial Boss 2 spawns in Room 2 (<c>CD_Tutorial_DefenceAction_001</c>), matching retail.
    /// </summary>
    public static bool IsDefenseBlockUnlocked(WorldSessionState session) =>
        session.ZoneId != WorldPacketRouter.TutorialZoneId ||
        session.Room2EncounterSpawned ||
        session.TutorialStage >= 2;

    public static int GetBossHpFloor(NpcRuntimeState npc) => Math.Max(24, npc.MaxHp / 100);

    /// <summary>
    /// Emits the verified 231357.pcapng [2276..2431] boss HP-threshold interruption:
    /// halts combat/aggro across all NPCs, locks input (0x12346F66 0B), fires Cam_Trigger_Codex0_008_A/B,
    /// and starts SNR_FI_CS_20_MeetYan (0x12346F9E).
    /// </summary>
    public void TriggerBossThresholdCutscene(
        WorldSessionState session,
        NpcRuntimeState bossNpc,
        DateTimeOffset now,
        ChannelWriter<RawPacketFrame> outboundWriter)
    {
        session.TutorialStage = 4;
        session.ActiveCutsceneName = "SNR_FI_CS_20_MeetYan";
        session.CurrentTargetEntityId = 0;
        session.PrimaryCombatNpcEntityId = 0;
        session.PendingPlayerHits.Clear();

        foreach (NpcRuntimeState spawned in session.SpawnedNpcs.Values)
        {
            spawned.IsAggroed = false;
            spawned.AiState = NpcAiState.Idle;
            spawned.PendingHitAtUtc = null;
        }

        var cutsceneTimestamp = new GateTimestamp
        {
            Seconds = now.ToUnixTimeSeconds(),
            Nanos = (int)((now.Ticks % TimeSpan.TicksPerSecond) * 100)
        };

        RawPacketFrame[] cutsceneBatch =
        [
            new RawPacketFrame(
                WorldOpcodes.ZoneEntityStopS2C,
                new ZoneEntityStopBroadcast
                {
                    EntityId = bossNpc.EntityId,
                    Sequence = 5,
                    Transform = new WorldTransform
                    {
                        Position = new WorldVector3 { X = bossNpc.X, Y = bossNpc.Y, Z = bossNpc.Z },
                        Heading = bossNpc.Heading
                    }
                }.ToByteArray()),
            new RawPacketFrame(
                WorldOpcodes.ZoneTargetSelectNotifyS2C,
                new ZoneTargetSelectNotify
                {
                    SourceEntityId = session.EntityId,
                    TargetEntityId = 1UL,
                    Mode3 = 2,
                    OwnerEntityId = 1UL
                }.ToByteArray()),
            new RawPacketFrame(
                WorldOpcodes.ZoneInputControlNotifyS2C,
                Array.Empty<byte>()),
            BuildLevelSequenceStopFrame(NightmareGuideSequence),
            new RawPacketFrame(
                WorldOpcodes.ZoneCameraTriggerNotifyS2C,
                new ZoneCameraTriggerNotify { TriggerName = "Cam_Trigger_Codex0_008_A" }.ToByteArray()),
            new RawPacketFrame(
                WorldOpcodes.ZoneCameraTriggerNotifyS2C,
                new ZoneCameraTriggerNotify { TriggerName = "Cam_Trigger_Codex0_008_B" }.ToByteArray()),
            new RawPacketFrame(
                WorldOpcodes.ZoneCutsceneStartNotifyS2C,
                new ZoneCutsceneStartNotify
                {
                    Body = new ZoneCutsceneStartBody
                    {
                        CutsceneName = "SNR_FI_CS_20_MeetYan",
                        Position = new WorldVector3 { X = -874814.56f, Y = 633016.0f, Z = -51079.0f },
                        Heading = 65538u,
                        ExtraTag = "None",
                        ServerTime = cutsceneTimestamp,
                        Flag6 = 1
                    }
                }.ToByteArray())
        ];

        outboundWriter.TryWrite(new RawPacketFrame(
            WorldOpcodes.Lz4BatchS2C,
            Lz4BlockCodec.EncodeBatchedFrames(cutsceneBatch)));

        logger.LogInformation(
            "TutorialDirector: Boss {Target} (Template={Template}) reached HP floor {Hp}/{MaxHp} -> started SNR_FI_CS_20_MeetYan on session {SessionId}.",
            bossNpc.EntityId,
            bossNpc.NpcTemplateId,
            bossNpc.CurrentHp,
            bossNpc.MaxHp,
            session.SessionId);
    }

    public void AdvanceOnNpcDefeated(
        WorldSessionState session,
        NpcRuntimeState defeatedNpc,
        DateTimeOffset now,
        ChannelWriter<RawPacketFrame> outboundWriter)
    {
        session.DefeatedTutorialNpcTemplates.Add(defeatedNpc.NpcTemplateId);
        var timestamp = new GateTimestamp
        {
            Seconds = now.ToUnixTimeSeconds(),
            Nanos = (int)((now.Ticks % TimeSpan.TicksPerSecond) * 100)
        };

        List<RawPacketFrame> batch = [];

        if (defeatedNpc.NpcTemplateId == 2020018 && session.TutorialStage < 1)
        {
            session.TutorialStage = 1;
            batch.Add(new RawPacketFrame(
                WorldOpcodes.ZoneQuestObjectiveProgressS2C,
                new ZoneQuestStepProgressNotify { ObjectiveId = 7159940654740033663UL, Count = 1, QuestId = TutorialQuestId }.ToByteArray()));
            batch.Add(new RawPacketFrame(
                WorldOpcodes.ZoneQuestObjectiveDoneS2C,
                new ZoneQuestStepNotify { ObjectiveId = 7159940654740033663UL, QuestId = TutorialQuestId }.ToByteArray()));
            batch.Add(new RawPacketFrame(
                WorldOpcodes.ZoneTutorialStepEndNotifyS2C,
                BuildTutorialStepNotify("1_Tutorial_FI_Combat_00").ToByteArray()));
            // Retail 231357.pcapng [285] & 110200.pcapng [263]:
            // 0x12344453 (START) spawns the UE4 ground shimmer guidance trail (CS_FI_FD_NightmareGuide) toward Boss 2/3.
            batch.Add(BuildLevelSequenceStartFrame(NightmareGuideSequence, now));
            batch.Add(new RawPacketFrame(
                WorldOpcodes.ZoneTutorialStepNotifyS2C,
                BuildTutorialStepNotify("2_Tutorial_FI_Move_00").ToByteArray()));
            batch.Add(new RawPacketFrame(
                WorldOpcodes.ZoneDialogScriptNotifyS2C,
                new ZoneDialogScriptNotify { ScriptName = "DS_L01N_Codex_001_C01_Yan_001" }.ToByteArray()));
            const ulong Gate1BarrierPropId = 26250714UL;
            WorldObjectRecord? gate1Barrier = ResolveWorldObject(Gate1BarrierPropId);
            batch.Add(new RawPacketFrame(
                WorldOpcodes.ZonePropDespawnPrepareS2C,
                new ZonePropDespawnPrepareNotify { PropEntityId = Gate1BarrierPropId }.ToByteArray()));
            batch.Add(new RawPacketFrame(
                WorldOpcodes.ZonePropDespawnNotifyS2C,
                new ZonePropDespawnNotify { PropEntityId = Gate1BarrierPropId, Reason = 1 }.ToByteArray()));
            _ = gate1Barrier;

            // Retail 231357.pcapng [354..360] post-kill locomotion & control unlock:
            // emit position unlock, input control #2=1, root-state removals, cooldown snapshot, and weapon stats.
            float px = session.HasPlaintextPosition ? session.X : session.AnchorX;
            float py = session.HasPlaintextPosition ? session.Y : session.AnchorY;
            float pz = session.HasPlaintextPosition ? session.Z : session.AnchorZ;
            batch.Add(new RawPacketFrame(
                WorldOpcodes.ZonePlayerUnlockPosNotifyS2C,
                new ZonePlayerUnlockPosNotify
                {
                    EntityId = session.EntityId,
                    Position = new WorldVector3 { X = px, Y = py, Z = pz },
                    Heading = session.Heading
                }.ToByteArray()));
            batch.Add(new RawPacketFrame(
                WorldOpcodes.ZoneInputControlNotifyS2C,
                new ZoneInputControlNotify { UnknownField2 = 1 }.ToByteArray()));
            batch.Add(new RawPacketFrame(
                WorldOpcodes.ZoneActorStateRemoveNotifyS2C,
                new ZoneActorStateRemoveNotify
                {
                    StateHash = 1891494238u,
                    EntityId = session.EntityId,
                    SlotType = 40u,
                    TargetEntityId = session.EntityId,
                    Sequence = 36,
                    Flag6 = 1
                }.ToByteArray()));
            batch.Add(new RawPacketFrame(
                WorldOpcodes.ZoneActorStateRemoveNotifyS2C,
                new ZoneActorStateRemoveNotify
                {
                    StateHash = 1901294888u,
                    EntityId = session.EntityId,
                    SlotType = 38u,
                    TargetEntityId = session.EntityId,
                    Sequence = 34,
                    Flag6 = 1
                }.ToByteArray()));
            batch.Add(new RawPacketFrame(
                WorldOpcodes.ZoneFeatureUnlockNotifyS2C,
                EquipmentAndWeaponHandler.BuildFeatureCooldownSnapshot(session, EquipmentAndWeaponHandler.HotbarCooldownFeatureIds, now).ToByteArray()));
            batch.Add(new RawPacketFrame(
                WorldOpcodes.ZoneWeaponSwapStatsS2C,
                EquipmentAndWeaponHandler.BuildWeaponSwapStatsReply(session, session.ActiveWeaponSlot).ToByteArray()));
            AppendContentUnlock(batch, Boss1MilestoneDone, now, Boss1MilestoneStart);
            // Always finish Stage 1 batch with explicit InputControl unlock (#2=1) and NEVER push unsolicited
            // 0x1234686E (12 01 02) here (it overwrites initial A2 01 UI state and locks WASD in 154837/160245.log).
            batch.Add(new RawPacketFrame(
                WorldOpcodes.ZoneInputControlNotifyS2C,
                new ZoneInputControlNotify { UnknownField2 = 1 }.ToByteArray()));

            logger.LogInformation("TutorialDirector: Stage 1 unlocked (2_Tutorial_FI_Move_00 + barrier 26250714 cleared + WASD unlock emitted) on session {SessionId}.", session.SessionId);
        }
        else if (defeatedNpc.NpcTemplateId == 2020020 && session.TutorialStage < 2)
        {
            // Retail 110200.pcapng [614..668] & 231357.pcapng [685..764]:
            // start NightmareThunder + NightmareThunder_Low (0x12344453) + PastPeople + unlock WASD locomotion cleanly.
            // Do NOT emit 45_Tutorial_FI_WeaponSwap_00 here (that modal tutorial step locks WASD until Y is pressed
            // and only belongs at Boss 3 / FogWall [797]); TutorialStage = 2 still allows 'Y' weapon swap immediately.
            session.TutorialStage = 2;
            session.Room2CodexUnlockFallbackUtc = null;
            float px2 = session.HasPlaintextPosition ? session.X : session.AnchorX;
            float py2 = session.HasPlaintextPosition ? session.Y : session.AnchorY;
            float pz2 = session.HasPlaintextPosition ? session.Z : session.AnchorZ;
            batch.Add(BuildLevelSequenceStartFrame(NightmareThunderSequence, now));
            batch.Add(BuildLevelSequenceStartFrame(NightmareThunderLowSequence, now));
            batch.Add(new RawPacketFrame(
                WorldOpcodes.ZoneDialogScriptNotifyS2C,
                new ZoneDialogScriptNotify { ScriptName = "DS_L01N_Codex_001_C01_PastPeople_001" }.ToByteArray()));
            batch.Add(new RawPacketFrame(
                WorldOpcodes.ZonePlayerUnlockPosNotifyS2C,
                new ZonePlayerUnlockPosNotify
                {
                    EntityId = session.EntityId,
                    Position = new WorldVector3 { X = px2, Y = py2, Z = pz2 },
                    Heading = session.Heading
                }.ToByteArray()));
            batch.Add(new RawPacketFrame(
                WorldOpcodes.ZoneInputControlNotifyS2C,
                new ZoneInputControlNotify { UnknownField2 = 1 }.ToByteArray()));
            batch.Add(new RawPacketFrame(
                WorldOpcodes.ZoneFeatureUnlockNotifyS2C,
                EquipmentAndWeaponHandler.BuildFeatureCooldownSnapshot(session, EquipmentAndWeaponHandler.HotbarCooldownFeatureIds, now).ToByteArray()));
            batch.Add(new RawPacketFrame(
                WorldOpcodes.ZoneWeaponSwapStatsS2C,
                EquipmentAndWeaponHandler.BuildWeaponSwapStatsReply(session, session.ActiveWeaponSlot).ToByteArray()));
            AppendContentUnlock(batch, Boss2MilestoneDone, now, Boss2MilestoneStart);
            batch.Add(new RawPacketFrame(
                WorldOpcodes.ZoneInputControlNotifyS2C,
                new ZoneInputControlNotify { UnknownField2 = 1 }.ToByteArray()));
            logger.LogInformation("TutorialDirector: Room 2 (2020020) cleared -> started NightmareThunder (0x12344453) + PastPeople + WASD unlock (Stage=2) on session {SessionId}.", session.SessionId);
        }
        else if ((defeatedNpc.NpcTemplateId == 20060008 || defeatedNpc.NpcTemplateId == 2020050) && !session.Room4EncounterSpawned)
        {
            session.TutorialStage = Math.Max(session.TutorialStage, 2);
            batch.Add(new RawPacketFrame(
                WorldOpcodes.ZoneQuestObjectiveProgressS2C,
                new ZoneQuestStepProgressNotify { ObjectiveId = 7159940646120550092UL, Count = 1, QuestId = TutorialQuestId }.ToByteArray()));
            batch.Add(new RawPacketFrame(
                WorldOpcodes.ZoneQuestObjectiveDoneS2C,
                new ZoneQuestStepNotify { ObjectiveId = 7159940646120550092UL, QuestId = TutorialQuestId }.ToByteArray()));
            const ulong FogWallPropId = 8247672UL;
            WorldObjectRecord? fogWallObj = ResolveWorldObject(FogWallPropId);
            batch.Add(new RawPacketFrame(
                WorldOpcodes.ZonePropStateNotifyS2C,
                new ZonePropStateNotify { PropEntityId = FogWallPropId, StateName = "FOS_OneState_FogWall_kLeave", StateFlag = 4 }.ToByteArray()));
            SpawnDeferredEncounterGroup(session, batch, _ => true);
            session.Room4EncounterSpawned = true;
            batch.Add(new RawPacketFrame(
                WorldOpcodes.ZonePropDespawnPrepareS2C,
                new ZonePropDespawnPrepareNotify { PropEntityId = FogWallPropId }.ToByteArray()));
            batch.Add(new RawPacketFrame(
                WorldOpcodes.ZonePropDespawnNotifyS2C,
                new ZonePropDespawnNotify { PropEntityId = FogWallPropId, Reason = 1 }.ToByteArray()));
            batch.Add(new RawPacketFrame(
                WorldOpcodes.ZoneTutorialStepNotifyS2C,
                BuildTutorialStepNotify("45_Tutorial_FI_WeaponSwap_00").ToByteArray()));
            // Retail 110200.pcapng [931..932] & [1016..1017]: unlock CO_WeaponSwap (0x454B381629124EA3) so 'Y' works in UE4 UI.
            AppendContentUnlock(batch, Mob3MilestoneDone, now, Mob3MilestoneStart);
            AppendContentUnlock(batch, ContentWeaponSwap, now, ContentWeaponSwapStart);
            // Retail 110200.pcapng [802] & 231357.pcapng [930]: stop FogWall light & thunder sequences once FogWall opens.
            batch.Add(BuildLevelSequenceStopFrame(NightmareWallLightSequence));
            batch.Add(BuildLevelSequenceStopFrame(NightmareThunderSequence));
            batch.Add(BuildLevelSequenceStopFrame(NightmareThunderLowSequence));
            batch.Add(new RawPacketFrame(
                WorldOpcodes.ZoneDialogScriptNotifyS2C,
                new ZoneDialogScriptNotify { ScriptName = "DS_L01N_Codex_001_C01_Yan_003" }.ToByteArray()));
            batch.Add(new RawPacketFrame(
                WorldOpcodes.ZoneInputControlNotifyS2C,
                new ZoneInputControlNotify { UnknownField2 = 1 }.ToByteArray()));
            logger.LogInformation(
                "TutorialDirector: Stage 2 FogWall {PropId} [{Category}] cleared + NightmareWallLight stopped + Room 4 bosses spawned on session {SessionId}.",
                FogWallPropId,
                fogWallObj?.Category ?? "fallback",
                session.SessionId);
        }
        else if ((defeatedNpc.NpcTemplateId is 20060004 or 2020046 or 2020048 ||
                  (session.Room4EncounterSpawned && defeatedNpc.NpcTemplateId == 2020050) ||
                  session.DefeatedTutorialNpcTemplates.Count >= 3) &&
                 session.TutorialStage < 3)
        {
            session.TutorialStage = 3;
            session.ActiveMorphId = 1000202u;
            // Ensure HandleTutorialPromptClose aligns to index 1 (CD_Tutorial_DashPolymorph_001).
            if (session.TutorialPromptIndex < 1)
            {
                session.TutorialPromptIndex = 1;
            }
            batch.Add(new RawPacketFrame(
                WorldOpcodes.ZoneQuestObjectiveProgressS2C,
                new ZoneQuestStepProgressNotify { ObjectiveId = 7159940646122900301UL, Count = 1, QuestId = TutorialQuestId }.ToByteArray()));
            batch.Add(new RawPacketFrame(
                WorldOpcodes.ZoneQuestObjectiveDoneS2C,
                new ZoneQuestStepNotify { ObjectiveId = 7159940646122900301UL, QuestId = TutorialQuestId }.ToByteArray()));
            batch.Add(new RawPacketFrame(
                WorldOpcodes.ZonePropStateNotifyS2C,
                new ZonePropStateNotify { PropEntityId = 26492560UL, StateName = "FOS_Toggle_HiveFo_kOn_NonInteraction", StateFlag = 4 }.ToByteArray()));
            batch.Add(new RawPacketFrame(
                WorldOpcodes.ZonePropDespawnPrepareS2C,
                new ZonePropDespawnPrepareNotify { PropEntityId = 26520776UL }.ToByteArray()));
            batch.Add(new RawPacketFrame(
                WorldOpcodes.ZonePropDespawnNotifyS2C,
                new ZonePropDespawnNotify { PropEntityId = 26520776UL, Reason = 1 }.ToByteArray()));
            // Retail 231357.pcapng [1421]: trigger CD_Tutorial_DashPolymorph_001 tutorial modal cutscene via 0x12346F25!
            batch.Add(new RawPacketFrame(
                WorldOpcodes.ZoneCodexPromptTriggerS2C,
                new ZoneCodexDialogNotify { CodexId = "CD_Tutorial_DashPolymorph_001" }.ToByteArray()));
            // Retail 231357.pcapng [1448..1449] & [1511..1512]: unlock CO_PolymorphMobility + morph list + equip Dash/Glide morphs.
            AppendContentUnlock(batch, ContentPolymorphMobility, now, ContentPolymorphMobilityStart);
            AppendContentUnlock(batch, ContentPolymorph, now);
            batch.Add(new RawPacketFrame(
                WorldOpcodes.ZoneMorphUnlockListNotifyS2C,
                new ZoneMorphUnlockListNotify
                {
                    Entries =
                    {
                        new ZoneMorphUnlockEntry { MorphOrAreaId = 1000202u },
                        new ZoneMorphUnlockEntry { MorphOrAreaId = 2u },
                        new ZoneMorphUnlockEntry { MorphOrAreaId = 1000402u },
                        new ZoneMorphUnlockEntry { MorphOrAreaId = 1000002u }
                    }
                }.ToByteArray()));
            batch.Add(new RawPacketFrame(
                WorldOpcodes.ZoneGlideMorphEquipAckS2C,
                new ZoneMorphAckNotify { MorphId = 1000402u }.ToByteArray()));
            batch.Add(new RawPacketFrame(
                WorldOpcodes.ZoneDashMorphEquipAckS2C,
                new ZoneMorphAckNotify { MorphId = 1000202u }.ToByteArray()));
            logger.LogInformation("TutorialDirector: Stage 3 unlocked (CD_Tutorial_DashPolymorph_001 cutscene + CO_PolymorphMobility + Dash/Glide Morphs) on session {SessionId}.", session.SessionId);
        }
        else if ((defeatedNpc.NpcTemplateId == BossNpcTemplatePrimary || defeatedNpc.NpcTemplateId == BossNpcTemplateAlt) && session.TutorialStage < 4)
        {
            session.TutorialStage = 4;
            session.ActiveCutsceneName = "SNR_FI_CS_20_MeetYan";
            batch.Add(new RawPacketFrame(
                WorldOpcodes.ZoneCameraTriggerNotifyS2C,
                new ZoneCameraTriggerNotify { TriggerName = "Cam_Trigger_Codex0_008_B" }.ToByteArray()));
            batch.Add(new RawPacketFrame(
                WorldOpcodes.ZoneCutsceneStartNotifyS2C,
                new ZoneCutsceneStartNotify
                {
                    Body = new ZoneCutsceneStartBody
                    {
                        CutsceneName = "SNR_FI_CS_20_MeetYan",
                        Position = new WorldVector3 { X = -874814.56f, Y = 633016.0f, Z = -51079.0f },
                        Heading = 65538u,
                        ExtraTag = "None",
                        ServerTime = timestamp,
                        Flag6 = 1
                    }
                }.ToByteArray()));
            logger.LogInformation("TutorialDirector: Stage 4 unlocked (SNR_FI_CS_20_MeetYan boss cutscene) on session {SessionId}.", session.SessionId);
        }

        if (batch.Count > 0)
        {
            outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.Lz4BatchS2C, Lz4BlockCodec.EncodeBatchedFrames([.. batch])));
        }
    }

    /// <summary>
    /// Approach-triggered tutorial boss spawning matching retail <c>110200.pcapng</c> (<c>[456..495]</c> &amp; <c>[933..1013]</c>):
    /// Room 2 (<c>2020020</c>) and Mob 3 (<c>20060008</c>) spawn with the <c>CD_Tutorial_DefenceAction_001</c> popup cutscene
    /// as the player approaches Room 2 rather than waiting on the map at initial zone entry.
    /// </summary>
    public void StepEncounterTriggers(
        WorldSessionState session,
        DateTimeOffset now,
        ChannelWriter<RawPacketFrame> outboundWriter)
    {
        if (session.ZoneId != WorldPacketRouter.TutorialZoneId)
        {
            return;
        }

        if (session.Room2CodexUnlockFallbackUtc is { } unlockAt && now >= unlockAt)
        {
            session.Room2CodexUnlockFallbackUtc = null;
            List<RawPacketFrame> unlockBatch =
            [
                new RawPacketFrame(
                    WorldOpcodes.ZoneInputControlNotifyS2C,
                    new ZoneInputControlNotify { UnknownField2 = 1 }.ToByteArray()),
                new RawPacketFrame(
                    WorldOpcodes.ZoneFeatureUnlockNotifyS2C,
                    EquipmentAndWeaponHandler.BuildFeatureCooldownSnapshot(session, EquipmentAndWeaponHandler.HotbarCooldownFeatureIds, now).ToByteArray()),
                new RawPacketFrame(
                    WorldOpcodes.ZoneCodexDialogNotifyS2C,
                    new ZoneCodexDialogNotify { CodexId = "CD_Tutorial_DefenceAction_001" }.ToByteArray())
            ];
            AppendSkillsTabUnlock(unlockBatch, now);
            outboundWriter.TryWrite(new RawPacketFrame(
                WorldOpcodes.Lz4BatchS2C,
                Lz4BlockCodec.EncodeBatchedFrames([.. unlockBatch])));
        }

        if (session.DeferredTutorialNpcs.Count == 0)
        {
            return;
        }

        float px = session.HasPlaintextPosition ? session.X : session.AnchorX;
        float py = session.HasPlaintextPosition ? session.Y : session.AnchorY;

        // Retail 110200.pcapng [456..495]: approaching Room 2 (-860516, 635220) after Boss 1 spawns Boss 2 (2020020)
        // & Mob 3 (20060008) with CD_Tutorial_DefenceAction_001 (0x12346F25) BEFORE the player reaches Boss 2's spawn point.
        if (session.TutorialStage >= 1 && !session.Room2EncounterSpawned)
        {
            float dx = px - (-860516.0f);
            float dy = py - 635220.0f;
            float distSq = (dx * dx) + (dy * dy);
            float triggerRadius = session.HasPlaintextPosition ? 1200.0f : 1350.0f;
            if (distSq <= triggerRadius * triggerRadius)
            {
                session.Room2EncounterSpawned = true;
                if (!session.HasPlaintextPosition)
                {
                    session.AnchorX = -860516.0f;
                    session.AnchorY = 635220.0f;
                    session.AnchorZ = -51054.0f;
                }
                List<RawPacketFrame> batch = [];
                int spawnedCount = SpawnDeferredEncounterGroup(
                    session,
                    batch,
                    npc => npc.NpcTemplateId == 2020020 || npc.NpcTemplateId == 20060008);
                if (spawnedCount > 0)
                {
                    NpcRuntimeState? boss2 = session.SpawnedNpcs.Values.FirstOrDefault(n => n.NpcTemplateId == 2020020 && n.CurrentHp > 0);
                    if (boss2 is not null)
                    {
                        session.PrimaryCombatNpcEntityId = boss2.EntityId;
                        if (!session.HasPlaintextPosition)
                        {
                            // Sync encrypted anchor to verified walkable Room 2 clearing cell (-861105.2, 635763.7, -51055.8)
                            // so Boss 2 engages inside the Room 2 arena instead of chasing a lagged anchor into the cliff.
                            session.AnchorX = -861105.2f;
                            session.AnchorY = 635763.7f;
                            session.AnchorZ = -51055.8f;
                        }
                        // Step Boss 2 forward onto the Room 2 floor facing the player so UE4 activates its
                        // movement/LOS capsule immediately (prevents "Target out of line of sight" on spawn).
                        float b2Dx = -860516.0f - boss2.X;
                        float b2Dy = 635220.0f - boss2.Y;
                        float b2Len = MathF.Sqrt((b2Dx * b2Dx) + (b2Dy * b2Dy));
                        if (b2Len > 100.0f)
                        {
                            boss2.X += (b2Dx / b2Len) * 80.0f;
                            boss2.Y += (b2Dy / b2Len) * 80.0f;
                        }
                        boss2.Heading = WorldPacketRouter.ComputeWireHeading(b2Dx, b2Dy);
                        batch.Add(new RawPacketFrame(
                            WorldOpcodes.ZoneNpcMoveToNotifyS2C,
                            new ZoneNpcMoveToNotify
                            {
                                EntityId = boss2.EntityId,
                                Transform = new WorldTransform
                                {
                                    Position = new WorldVector3 { X = boss2.X, Y = boss2.Y, Z = boss2.Z },
                                    Heading = boss2.Heading
                                }
                            }.ToByteArray()));
                    }
                    // Only emit 0x12347A58 (scripted auto-walk to Room 2 point) when we have verified plaintext
                    // coordinates already inside the Room 2 clearing (<= 600cm); otherwise UE4 force-walks
                    // the player in a straight line through the cave rocks before the bend.
                    if (session.HasPlaintextPosition && distSq <= 600.0f * 600.0f)
                    {
                        batch.Add(new RawPacketFrame(
                            WorldOpcodes.ZoneEntityStopS2C,
                            new ZoneEntityStopBroadcast
                            {
                                EntityId = session.EntityId,
                                Sequence = 2u,
                                Transform = new WorldTransform
                                {
                                    Position = new WorldVector3 { X = session.X, Y = session.Y, Z = session.Z },
                                    Heading = session.Heading
                                }
                            }.ToByteArray()));
                        uint boss2FaceHeading = WorldPacketRouter.ComputeWireHeading(-861383.2f - (-860516.0f), 635808.5f - 635220.0f);
                        batch.Add(new RawPacketFrame(
                            WorldOpcodes.ZoneCameraFocusNotifyS2C,
                            new ZoneNpcMoveToNotify
                            {
                                EntityId = 2UL,
                                Transform = new WorldTransform
                                {
                                    Position = new WorldVector3 { X = -860516.0f, Y = 635220.0f, Z = -51054.0f },
                                    Heading = boss2FaceHeading
                                }
                            }.ToByteArray()));
                    }
                    batch.Add(new RawPacketFrame(
                        WorldOpcodes.ZoneActiveSkillBarNotifyS2C,
                        new ZoneActiveSkillBarNotify
                        {
                            PresetId = 1,
                            Entries =
                            {
                                new ZoneActiveSkillEntry
                                {
                                    SkillId = EquipmentAndWeaponHandler.GreatswordDefenseBaseId,
                                    EquippedVariantOrFlag = EquipmentAndWeaponHandler.GreatswordDefenseVariantId,
                                    UnknownField6 = 0
                                }
                            }
                        }.ToByteArray()));
                    batch.Add(new RawPacketFrame(
                        WorldOpcodes.ZoneFeatureUnlockNotifyS2C,
                        new ZoneTutorialFeatureUnlockNotify
                        {
                            Entries = { new ZoneFeatureUnlockEntry { FeatureId = 118 } }
                        }.ToByteArray()));
                    batch.Add(new RawPacketFrame(
                        WorldOpcodes.ZoneCodexPromptTriggerS2C,
                        new ZoneCodexDialogNotify { CodexId = "CD_Tutorial_DefenceAction_001" }.ToByteArray()));
                    batch.Add(new RawPacketFrame(
                        WorldOpcodes.ZoneInputControlNotifyS2C,
                        new ZoneInputControlNotify().ToByteArray()));
                    session.Room2CodexUnlockFallbackUtc = now.AddSeconds(4);

                    outboundWriter.TryWrite(new RawPacketFrame(
                        WorldOpcodes.Lz4BatchS2C,
                        Lz4BlockCodec.EncodeBatchedFrames([.. batch])));
                    logger.LogInformation(
                        "TutorialDirector: Room 2 approach trigger -> spawned {Count} boss/encounter NPCs + CD_Tutorial_DefenceAction_001 cutscene prompt on session {SessionId}.",
                        spawnedCount,
                        session.SessionId);
                }
            }
        }

        // Retail 110200.pcapng [933..1028]: approaching the 3rd/4th boss room (-865177, 641903) unlocks Weapon Swap
        // (45_Tutorial_FI_WeaponSwap_00 + CS_FI_FD_NightmareBaseLight_Wall + DS_L01N_Codex_001_C01_Yan_003) and spawns the boss.
        if (session.Room2EncounterSpawned && !session.Room4EncounterSpawned)
        {
            float dx = px - (-865177.0f);
            float dy = py - 641903.0f;
            float distSq = (dx * dx) + (dy * dy);
            if (distSq <= 2400.0f * 2400.0f)
            {
                session.Room4EncounterSpawned = true;
                if (session.TutorialStage < 2)
                {
                    session.TutorialStage = 2;
                }

                List<RawPacketFrame> batch = [];
                const ulong FogWallPropId = 8247672UL;
                batch.Add(new RawPacketFrame(
                    WorldOpcodes.ZonePropStateNotifyS2C,
                    new ZonePropStateNotify { PropEntityId = FogWallPropId, StateName = "FOS_OneState_FogWall_kLeave", StateFlag = 4 }.ToByteArray()));
                int spawnedCount = SpawnDeferredEncounterGroup(session, batch, _ => true);
                batch.Add(new RawPacketFrame(
                    WorldOpcodes.ZonePropDespawnPrepareS2C,
                    new ZonePropDespawnPrepareNotify { PropEntityId = FogWallPropId }.ToByteArray()));
                batch.Add(new RawPacketFrame(
                    WorldOpcodes.ZonePropDespawnNotifyS2C,
                    new ZonePropDespawnNotify { PropEntityId = FogWallPropId, Reason = 1 }.ToByteArray()));
                batch.Add(new RawPacketFrame(
                    WorldOpcodes.ZoneTutorialStepNotifyS2C,
                    BuildTutorialStepNotify("45_Tutorial_FI_WeaponSwap_00").ToByteArray()));
                // Retail 110200.pcapng [1016..1017]: unlock CO_WeaponSwap (0x454B381629124EA3) so 'Y' works in UE4 UI.
                AppendContentUnlock(batch, ContentWeaponSwap, now, ContentWeaponSwapStart);
                batch.Add(new RawPacketFrame(
                    WorldOpcodes.ZoneAudioCueNotifyS2C,
                    new ZoneAudioCueNotify { CueName = "CS_FI_FD_NightmareBaseLight_Wall" }.ToByteArray()));
                batch.Add(new RawPacketFrame(
                    WorldOpcodes.ZoneDialogScriptNotifyS2C,
                    new ZoneDialogScriptNotify { ScriptName = "DS_L01N_Codex_001_C01_Yan_003" }.ToByteArray()));
                batch.Add(new RawPacketFrame(
                    WorldOpcodes.ZoneInputControlNotifyS2C,
                    new ZoneInputControlNotify { UnknownField2 = 1 }.ToByteArray()));

                outboundWriter.TryWrite(new RawPacketFrame(
                    WorldOpcodes.Lz4BatchS2C,
                    Lz4BlockCodec.EncodeBatchedFrames([.. batch])));
                logger.LogInformation(
                    "TutorialDirector: Room 4 / 3rd-boss Weapon Swap cutscene trigger -> spawned {Count} boss NPCs + unlocked Y swap (Stage={Stage}) on session {SessionId}.",
                    spawnedCount,
                    session.TutorialStage,
                    session.SessionId);
            }
        }

        // Retail 231357.pcapng [1420..1425]: Dash Morph cutscene (CD_Tutorial_DashPolymorph_001) triggers on
        // approaching (-864603.12, 642448.50, -50622.25) in the Room 4 clearing — no need to kill all mobs first!
        if (session.Room4EncounterSpawned && session.TutorialStage < 3)
        {
            float dx = px - (-864603.12f);
            float dy = py - 642448.50f;
            float distSq = (dx * dx) + (dy * dy);
            if (distSq <= 1200.0f * 1200.0f)
            {
                session.TutorialStage = 3;
                session.ActiveMorphId = 1000202u;
                if (session.TutorialPromptIndex < 1)
                {
                    session.TutorialPromptIndex = 1;
                }

                List<RawPacketFrame> batch = [];
                batch.Add(new RawPacketFrame(
                    WorldOpcodes.ZonePropStateNotifyS2C,
                    new ZonePropStateNotify { PropEntityId = 26492560UL, StateName = "FOS_Toggle_HiveFo_kOn_NonInteraction", StateFlag = 4 }.ToByteArray()));
                batch.Add(new RawPacketFrame(
                    WorldOpcodes.ZoneCodexPromptTriggerS2C,
                    new ZoneCodexDialogNotify { CodexId = "CD_Tutorial_DashPolymorph_001" }.ToByteArray()));
                AppendContentUnlock(batch, ContentPolymorphMobility, now, ContentPolymorphMobilityStart);
                AppendContentUnlock(batch, ContentPolymorph, now);
                batch.Add(new RawPacketFrame(
                    WorldOpcodes.ZoneMorphUnlockListNotifyS2C,
                    new ZoneMorphUnlockListNotify
                    {
                        Entries =
                        {
                            new ZoneMorphUnlockEntry { MorphOrAreaId = 1000202u },
                            new ZoneMorphUnlockEntry { MorphOrAreaId = 2u },
                            new ZoneMorphUnlockEntry { MorphOrAreaId = 1000402u },
                            new ZoneMorphUnlockEntry { MorphOrAreaId = 1000002u }
                        }
                    }.ToByteArray()));
                batch.Add(new RawPacketFrame(
                    WorldOpcodes.ZoneGlideMorphEquipAckS2C,
                    new ZoneMorphAckNotify { MorphId = 1000402u }.ToByteArray()));
                batch.Add(new RawPacketFrame(
                    WorldOpcodes.ZoneDashMorphEquipAckS2C,
                    new ZoneMorphAckNotify { MorphId = 1000202u }.ToByteArray()));
                outboundWriter.TryWrite(new RawPacketFrame(
                    WorldOpcodes.Lz4BatchS2C,
                    Lz4BlockCodec.EncodeBatchedFrames([.. batch])));
                logger.LogInformation(
                    "TutorialDirector: Dash Morph approach trigger (-864603, 642448) -> CD_Tutorial_DashPolymorph_001 + CO_PolymorphMobility unlocked on session {SessionId}.",
                    session.SessionId);
            }
        }
    }

    private static int SpawnDeferredEncounterGroup(
        WorldSessionState session,
        List<RawPacketFrame> batch,
        Func<NpcRuntimeState, bool> predicate)
    {
        List<ulong> toPromote = [];
        foreach ((ulong entityId, NpcRuntimeState npc) in session.DeferredTutorialNpcs)
        {
            if (predicate(npc))
            {
                toPromote.Add(entityId);
            }
        }

        foreach (ulong entityId in toPromote)
        {
            if (session.DeferredTutorialNpcs.Remove(entityId, out NpcRuntimeState? npc))
            {
                session.SpawnedNpcs[entityId] = npc;
                batch.Add(new RawPacketFrame(
                    WorldOpcodes.ZoneNpcSpawnNotifyS2C,
                    WorldPacketRouter.BuildNpcSpawnNotify(npc).ToByteArray()));
            }
        }

        return toPromote.Count;
    }
}
