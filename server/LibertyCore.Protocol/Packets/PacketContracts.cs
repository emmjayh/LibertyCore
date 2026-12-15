using LibertyCore.Shared.Protocol;

namespace LibertyCore.Shared.Packets;

/// <summary>
/// Verified Gate TCP (port 10000) framing constants and raw wire opcodes from
/// captures/tcp_10000_20261205_182721.log and captures/tcp_10000.pcapng.
/// </summary>
public static class GateOpcodes
{
    /// <summary>
    /// Current verified client build (1.494.12.11121, captures/tcp_10000_20261212_234404.log) frame length XOR mask.
    /// </summary>
    public const uint FrameLengthXorMask = 0xB06C4DC2u;

    /// <summary>
    /// Previous client build (1.493.12.11086, captures/tcp_10000.pcapng) frame length XOR mask for backwards compatibility.
    /// </summary>
    public const uint LegacyFrameLengthXorMask = 0xB06C4A01u;

    public static readonly uint[] KnownFrameLengthXorMasks = [FrameLengthXorMask, LegacyFrameLengthXorMask];
    public const uint OpcodeXorMask = 0x12345678u;

    public static ushort ToInternalOpcode(uint wireOpcode) => unchecked((ushort)(wireOpcode ^ OpcodeXorMask));
    public static uint ToWireOpcode(ushort internalOpcode) => OpcodeXorMask ^ internalOpcode;

    public const uint WorldListRequestC2S = 0x1234F65Du;
    public const uint WorldListResponseS2C = 0x1234F65Eu;

    public const uint GateAuthRequestC2S = 0x1234F661u;
    public const uint GateAuthResponseS2C = 0x1234F658u;

    // TODO: Unverified wire field — exact semantic name of empty 0x1234F635->0x1234F636 exchange awaits later captures.
    public const uint PostAuthQuery1RequestC2S = 0x1234F635u;
    public const uint PostAuthQuery1ResponseS2C = 0x1234F636u;

    // TODO: Unverified wire field — exact semantic name of empty 0x1234F628->0x1234F629 exchange awaits later captures.
    public const uint PostAuthQuery2RequestC2S = 0x1234F628u;
    public const uint PostAuthQuery2ResponseS2C = 0x1234F629u;

    public const uint CharacterListRequestC2S = 0x1234F65Au;
    public const uint CharacterListResponseS2C = 0x1234F65Bu;

    public const uint ServerPingS2C = 0x1234F679u;
    public const uint ClientPongC2S = 0x1234F67Au;

    public const uint ClientPingC2S = 0x1234F615u;
    public const uint ServerPongS2C = 0x1234F616u;

    public const uint DisconnectNotifyC2S = 0x1234F67Fu;

    public const uint SelectWorldRequestC2S = 0x1234F653u;
    public const uint SelectWorldResponseS2C = 0x1234F654u;

    // Lobby / Character Creation & Name Check (captures/tcp_10000_20261205_193535.log & tcp_10000_live_20261205_225257.pcapng)
    public const uint LobbyStateNotifyC2S = 0x1234F601u;
    public const uint LobbySettingNotifyC2S = 0x1234F604u;
    public const uint CreateCharacterRequestC2S = 0x1234F612u;
    public const uint CreateCharacterResponseS2C = 0x1234F613u;
    public const uint CharacterNameCheckRequestC2S = 0x1234F650u;
    // TODO: Unverified wire field — response opcode follows verified +1 Gate pattern; payload mirrors verified ZoneNameCheckResponse (0x12347F77).
    public const uint CharacterNameCheckResponseS2C = 0x1234F651u;

    // Enter World & Zone Transfer Handoff (captures/tcp_10000_live_20261205_225257.pcapng)
    public const uint EnterWorldRequestC2S = 0x1234F622u;
    public const uint EnterWorldResponseS2C = 0x1234F623u;
    public const uint TransitionStateNotifyS2C = 0x1234F625u;
    public const uint UnknownNotifyS2C = TransitionStateNotifyS2C;
    public const uint WorldTransferInfoS2C = 0x1234F626u;
    public const uint WorldTransferReleaseS2C = 0x1234F62Fu;
}

/// <summary>
/// Verified Unified Zone Server TCP (port 11000) opcodes from captures/tcp_10000-11000-11003_live_20261205_231357.pcapng.
/// </summary>
public static class WorldOpcodes
{
    public const uint OpcodeXorMask = GateOpcodes.OpcodeXorMask;

    public static ushort ToInternalOpcode(uint wireOpcode) => GateOpcodes.ToInternalOpcode(wireOpcode);
    public static uint ToWireOpcode(ushort internalOpcode) => GateOpcodes.ToWireOpcode(internalOpcode);

    // Zone Login / Key Exchange
    public const uint ZoneEnterRequestC2S = 0x12347F78u;
    public const uint ZoneEnterKeyExchangeS2C = 0x12347F6Fu;
    public const uint Lz4BatchS2C = 0x12343987u;

    // Initial Zone Load, Player Spawn, Vitals & Map Transitions
    public const uint ZoneQuickslotBarPresetsNotifyS2C = 0x12341E6Bu;
    public const uint ZoneActiveQuickslotPresetNotifyS2C = 0x12341E79u;
    public const uint ZoneEntityIndexNotifyS2C = 0x12346870u;
    public const uint ZoneTickMarkerNotifyS2C = 0x12346FB1u;
    public const uint ZoneHudFlagsNotifyS2C = 0x12346FCEu;
    public const uint ZoneActorStateNotifyS2C = 0x12344A7Bu;
    public const uint ZoneActorStateRemoveNotifyS2C = 0x12344A7Cu;
    public const uint ZoneActorAttrTimerNotifyS2C = 0x12344A7Du;
    public const uint ZoneActorStateLinkNotifyS2C = 0x12344A7Au;
    public const uint ZoneInputControlNotifyS2C = 0x12346F66u;
    public const uint ZonePlayerLoadResponseS2C = 0x12347F79u;
    public const uint ZoneMorphUnlockListNotifyS2C = 0x12346F35u;
    public const uint ZoneServerTimeStringNotifyS2C = 0x12347F7Eu;
    public const uint ZoneGameplaySettingsNotifyS2C = 0x12346F5Eu;
    public const uint ZoneEquipmentLoadoutNotifyS2C = 0x1234683Au;
    public const uint ZoneActiveSkillGroupNotifyS2C = 0x1234687Bu;
    public const uint ZoneSkillListNotifyS2C = 0x1234687Au;
    public const uint ZoneSkillSummaryListNotifyS2C = 0x12346879u;
    public const uint ZoneActiveSkillBarNotifyS2C = 0x12346878u;
    public const uint ZoneMovementParamsNotifyS2C = 0x12346F76u;
    public const uint ZoneWeaponVisualSync1S2C = 0x1234165Cu;
    public const uint ZoneWeaponVisualSync2S2C = 0x1234165Bu;
    public const uint ZoneEquipmentPresetTimersS2C = 0x12341659u;
    public const uint ZonePlayerAppearanceNotifyS2C = 0x12346F78u;
    public const uint ZonePlayerStatsUpdateS2C = 0x12346E77u;
    public const uint ZoneFeatureUnlockNotifyS2C = 0x12346F72u;
    public const uint ZoneEntityCombatStateNotifyS2C = 0x12344474u;
    public const uint ZonePlayerUnlockPosNotifyS2C = 0x12347A3Bu;
    public const uint ZoneCutsceneStopNotifyS2C = 0x12346F73u;
    public const uint ZoneCutsceneStartNotifyS2C = 0x12346F9Eu;
    public const uint ZoneTutorialStepNotifyS2C = 0x12346478u;
    public const uint ZoneTutorialStepEndNotifyS2C = 0x12346479u;
    public const uint ZoneCutsceneFinishC2S = 0x12346F6Au;
    public const uint ZoneWorldTimeScheduleNotifyS2C = 0x12346D78u;
    public const uint ZoneNpcSpawnNotifyS2C = 0x12346F68u;
    public const uint ZoneTargetSelectC2S = 0x12346F23u;
    public const uint ZoneTargetSelectNotifyS2C = 0x12346F2Eu;
    public const uint ZoneTargetRelationNotifyS2C = 0x1234446Cu;
    public const uint ZoneNpcMoveToNotifyS2C = 0x12347A53u;
    public const uint ZoneCameraFocusNotifyS2C = 0x12347A58u;
    public const uint ZoneActionOrSkillCastC2S = 0x12344473u;
    public const uint ZoneSkillTriggerC2S = 0x12344457u;
    public const uint ZoneCombatStateToggleC2S = 0x12344448u;
    public const uint ZoneSkillExecSyncNotifyS2C = 0x1234446Eu;
    public const uint ZoneSkillHitEffectNotifyS2C = 0x12344A7Fu;
    public const uint ZoneSkillCooldownNotifyS2C = 0x12344479u;
    public const uint ZoneSkillInstanceEndNotifyS2C = 0x1234443Bu;
    public const uint ZoneSkillCastEndNotifyS2C = 0x1234444Au;
    public const uint ZoneNpcDeathStateNotifyS2C = 0x12346F6Du;
    public const uint ZoneEntityRemoveNotifyS2C = 0x12346F18u;
    public const uint ZoneNpcKillCreditNotifyS2C = 0x12346F55u;
    public const uint ZoneMapEnterNotifyS2C = 0x12347A7Du;
    public const uint ZoneMapEnterAckC2S = 0x12347A7Eu;
    public const uint ZoneMapLoadedAckC2S = 0x12347A7Fu;
    public const uint ZoneCurrentZoneNotifyS2C = 0x12347A70u;
    public const uint ZoneMapPreloadNotifyS2C = 0x12347A73u;

    // Heartbeats
    public const uint ZoneSyncPingC2S = 0x12344C78u;
    public const uint ZoneSyncPingS2C = 0x12344C79u;
    public const uint ZoneFileTimePingS2C = 0x12347F73u;
    public const uint ZoneFileTimePongC2S = 0x12347F74u;
    // TODO: Unverified wire field — graceful leave/logout & socket disconnect notices observed in tcp_11000_20261206_013049.log.
    public const uint ZoneLeaveRequestC2S = 0x12347F60u;
    public const uint ZoneDisconnectNotifyC2S = 0x12347F75u;

    // In-Tutorial Character Name Check & Confirmation
    public const uint ZoneNameCheckRequestC2S = 0x12347F76u;
    public const uint ZoneNameCheckResponseS2C = 0x12347F77u;
    public const uint ZoneNameConfirmRequestC2S = 0x12347F68u;
    public const uint ZoneNameConfirmResponseS2C = 0x12347F69u;

    // Movement Sync & Spline Broadcasts
    public const uint ZoneMoveSyncC2S = 0x12347A62u;
    public const uint ZoneMoveSyncS2C = 0x12347A78u;
    public const uint ZoneSplineMoveC2S = 0x12347A68u;
    public const uint ZoneSplineMoveS2C = 0x12347A69u;
    public const uint ZoneEntityStopC2S = 0x12347A7Au;
    public const uint ZoneEntityStopS2C = 0x12347A7Bu;

    // Verified Zone Load Readiness Queries & Acks
    public const uint ZoneReadyAckS2C = 0x12346F70u;
    public const uint ZoneReadyQuery1C2S = 0x1234441Cu;
    public const uint ZoneReadyAck1S2C = 0x1234441Du;
    public const uint ZoneReadyQuery2C2S = 0x12346FC6u;
    public const uint ZoneReadyAck2S2C = 0x12346FC5u;
    public const uint ZoneReadyQuery3C2S = 0x12341658u;
    public const uint ZoneReadyQuery4C2S = 0x123474B3u;
    public const uint ZoneReadyAck4S2C = 0x123474B4u;
    public const uint ZoneReadyQuery5C2S = 0x12340266u;
    public const uint ZoneReadyAck5S2C = 0x12340267u;
    public const uint ZoneReadyQuery6C2S = 0x12340232u;
    public const uint ZoneReadyAck6S2C = 0x12340233u;
    public const uint ZoneReadyQuery7C2S = 0x1234789Cu;
    public const uint ZoneReadyAck7S2C = 0x1234789Du;
    public const uint ZoneReadyQuery8C2S = 0x12344769u;
    public const uint ZoneReadyAck8S2C = 0x1234476Au;
    public const uint ZoneReadyQuery9C2S = 0x123478FEu;
    public const uint ZoneReadyAck9S2C = 0x123478FFu;
    public const uint ZoneReadyQuery10C2S = 0x12347569u;
    public const uint ZoneReadyAck10S2C = 0x1234756Au;
    public const uint ZoneReadyQuery11C2S = 0x12347576u;
    public const uint ZoneReadyAck11S2C = 0x12347577u;
    public const uint ZoneReadyQuery12C2S = 0x12344436u;
    public const uint ZoneReadyAck12S2C = 0x12344437u;
    public const uint ZoneWeaponSwapRequestC2S = 0x12344436u;
    public const uint ZoneWeaponSwapStatsS2C = 0x12344437u;
    public const uint ZoneReadyQuery13C2S = 0x12347A18u;
    public const uint ZoneReadyAck13S2C = 0x12347A19u;
    public const uint ZoneReadyQuery14C2S = 0x1234686Du;
    public const uint ZoneReadyAck14S2C = 0x1234686Eu;
    // Verified from captures/tcp_10000-11000-11003_live_20261213_121929.pcapng ([322..323]): Skills Menu ('K') sync query/response.
    public const uint ZoneSkillMenuSyncRequestC2S = 0x1234686Du;
    public const uint ZoneSkillMenuSyncResponseS2C = 0x1234686Eu;
    public const uint ZoneReadyQuery15C2S = 0x12347433u;
    public const uint ZoneReadyAck15S2C = 0x12347435u;
    public const uint ZoneReadyQuery16C2S = 0x1234440Fu;
    public const uint ZoneReadyAck16S2C = 0x12344400u;
    public const uint ZoneReadyQuery17C2S = 0x12344375u;
    public const uint ZoneReadyAck17S2C = 0x12344376u;
    public const uint ZoneReadyQuery18C2S = 0x12347829u;
    public const uint ZoneReadyAck18S2C = 0x1234782Au;
    public const uint ZoneReadyQuery19C2S = 0x12346829u;
    public const uint ZoneReadyAck19S2C = 0x1234682Au;
    public const uint ZoneReadyQuery20C2S = 0x12346F10u;
    public const uint ZoneReadyAck20S2C = 0x12346F80u;
    public const uint ZoneReadySubAck1S2C = 0x12346F0Eu;
    public const uint ZoneReadySubAck2S2C = 0x12347E4Fu;
    public const uint ZoneReadySubAck3S2C = 0x12344628u;
    public const uint ZoneReadySubAck4S2C = 0x12346928u;
    public const uint ZoneReadySubAck5S2C = 0x1234777Fu;
    public const uint ZoneReadySubAck6S2C = 0x12347078u;
    public const uint ZoneReadySubAck7S2C = 0x12341379u;
    public const uint ZoneReadySubAck8S2C = 0x12346FF1u;
    public const uint ZoneReadySubAck9S2C = 0x1234792Du;
    public const uint ZoneReadySubAck10S2C = 0x12346FEBu;
    public const uint ZoneReadySubAck11S2C = 0x12340079u;
    public const uint ZoneReadySubAck12S2C = 0x12347131u;
    public const uint ZoneReadySubAck13S2C = 0x12346F8Cu;
    public const uint ZoneReadySubAck14S2C = 0x12347EF2u;
    public const uint ZoneReadySubAck15S2C = 0x12344418u;
    public const uint ZoneReadySubAck16S2C = 0x12347901u;
    public const uint ZoneReadySubAck17S2C = 0x12346FA4u;
    public const uint ZoneReadySubAck18S2C = 0x12346F17u;
    public const uint ZoneReadySubAck19S2C = 0x12346F2Bu;
    public const uint ZoneReadySubAck20S2C = 0x12344974u;
    public const uint ZoneStatusFlagNotifyS2C = 0x12346660u;
    public const uint ZonePlayerEntityReadyNotifyS2C = 0x12346F21u;
    public const uint ZoneSecurityTelemetryC2S = 0x12344C68u;
    public const uint ZoneSecurityChallengeS2C = 0x12344C68u;
    public const uint ZoneClientSetupBlobC2S = 0x12346FD0u;
    public const uint ZoneClientReady1C2S = 0x12346FDAu;
    public const uint ZoneClientReady2C2S = 0x123444DFu;
    public const uint ZoneClientReady3C2S = 0x12346FD1u;
    // TODO: Unverified wire field — 4B client state packet observed during tutorial combat in logs/world.log.
    public const uint ZoneClientStateNotifyC2S = 0x12347D81u;
    // TODO: Unverified wire field — 118-119B encrypted client sync packet observed in 124341.log.
    public const uint ZoneClientRuntimeSyncC2S = 0x12347D85u;
    // Verified from captures/tcp_10000-11000-11003_live_20261213_121929.pcapng ([268..305]): ESC -> Escape cast, warp, and confirmation.
    public const uint ZoneEscapeRequestC2S = 0x12344434u;
    public const uint ZoneClientActionExtraC2S = 0x12344434u;
    public const uint ZoneEscapeAckS2C = 0x12344435u;
    public const uint ZoneEscapeWarpNotifyS2C = 0x12347A6Cu;
    public const uint ZoneEscapeTeleportTriggerS2C = 0x12344432u;
    public const uint ZoneEscapeWarpAckC2S = 0x12347A6Du;
    public const uint ZoneEscapePositionConfirmS2C = 0x12347A79u;
    // Verified from captures/tcp_10000-11000-11003_live_20261213_121929.pcapng ([332..348]): ESC -> Return to Character Selection.
    public const uint ZoneReturnToCharSelectRequestC2S = 0x12347F60u;
    public const uint ZoneReturnToCharSelectAckS2C = 0x12347F61u;
    public const uint ZoneReturnToCharSelectNotifyS2C = 0x12347F64u;
    public const uint ZoneClientPresetC2S = 0x12346578u;
    public const uint ZoneClientPresetS2C = 0x12346579u;
    public const uint ZoneClientPreset2C2S = 0x12346551u;
    public const uint ZoneClientPreset2S2C = 0x12346552u;
    public const uint ZoneClientPreset3C2S = 0x1234657Eu;
    public const uint ZoneClientPreset3S2C = 0x1234657Fu;

    // Tutorial progression, morph, prop interaction, and quest lifecycle opcodes verified from 231357.pcapng.
    public const uint ZoneClientMapMarkerC2S = 0x1234427Bu;
    public const uint ZoneMorphActivateC2S = 0x1234444Fu;
    public const uint ZoneMorphActivateAckS2C = 0x12344440u;
    public const uint ZoneMorphCancelC2S = 0x12344441u;
    public const uint ZoneMorphCancelAckS2C = 0x12344442u;
    public const uint ZoneMorphPhysicsNotifyS2C = 0x12346FD7u;
    public const uint ZoneGlidePhysicsNotifyS2C = 0x12346FD6u;
    public const uint ZoneMorphTransformNotifyS2C = 0x12346F36u;
    public const uint ZoneDashMorphEquipC2S = 0x12346FAAu;
    public const uint ZoneDashMorphEquipAckS2C = 0x12346FABu;
    public const uint ZoneGlideMorphEquipC2S = 0x12346FACu;
    public const uint ZoneGlideMorphEquipAckS2C = 0x12346FADu;
    // Verified from captures/talandre.pcapng ([9635..9690], [12640..12670], [32933..33270]): Flying/Glide Morph takeoff, flight sync & landing.
    public const uint ZoneGlideStartC2S = 0x12347A54u;
    public const uint ZoneGlideStartAckS2C = 0x12347A55u;
    public const uint ZoneGlideMoveSyncC2S = 0x12347A57u;
    public const uint ZoneGlideLandC2S = 0x12347A34u;
    public const uint ZoneGlideLandAckS2C = 0x12347A35u;
    public const uint ZoneGlideEndNotifyS2C = 0x12347A4Au;
    public const uint ZoneGrappleCastC2S = 0x12344443u;
    public const uint ZoneGrappleCastAckS2C = 0x12344444u;
    public const uint ZoneTutorialPromptOpenC2S = 0x12346F26u;
    public const uint ZoneTutorialPromptCloseC2S = 0x12346F27u;
    public const uint ZoneCutsceneSyncC2S = 0x12346F91u;
    public const uint ZoneCutsceneSyncAckS2C = 0x12346F92u;
    public const uint ZonePropInteract1C2S = 0x12347178u;
    public const uint ZonePropInteract1S2C = 0x12347179u;
    public const uint ZonePropInteract2C2S = 0x1234717Au;
    public const uint ZonePropInteract2S2C = 0x1234717Bu;
    public const uint ZonePropInteract3C2S = 0x1234717Cu;
    public const uint ZonePropInteract3S2C = 0x1234717Du;
    public const uint ZonePropInteract4C2S = 0x1234717Eu;
    public const uint ZonePropInteract4S2C = 0x1234717Fu;
    public const uint ZoneHookInteractC2S = 0x12347173u;
    public const uint ZonePropSpawnNotifyS2C = 0x12346F77u;
    public const uint ZonePropStateFlagsNotifyS2C = 0x12346F69u;
    public const uint ZoneContentsOpenSnapshotS2C = 0x12340168u;
    public const uint ZonePropChannelStartS2C = 0x12344462u;
    public const uint ZonePropChannelCompleteS2C = 0x12344463u;
    public const uint ZoneEntityWarpRequestC2S = 0x12347A30u;
    public const uint ZoneEntityWarpNotifyS2C = 0x12347A31u;
    // Verified from captures/chatnoticeboard.pcapng ([7386..7720]): World Map ('M') Waypoint fast-travel prepare & execute.
    public const uint ZoneWaypointTeleportPrepareC2S = 0x12347A42u;
    public const uint ZoneWaypointTeleportPrepareS2C = 0x12347A43u;
    public const uint ZoneWaypointTeleportExecuteC2S = 0x12347A44u;
    public const uint ZoneWaypointTeleportExecuteS2C = 0x12347A45u;
    // Verified from captures/chatnoticeboard.pcapng ([8169..8343]): Waypoint Stone RegionView fog unlock & completion.
    public const uint ZoneRegionViewStartNotifyS2C = 0x12346F02u;
    public const uint ZoneRegionViewCompleteC2S = 0x12346F03u;
    public const uint ZoneRegionViewCompleteAckS2C = 0x12346FFCu;
    // Verified from captures/chatnoticeboard.pcapng ([2368..2456], [3626..3629]): Solisium Noticeboard / Special Shop board query & close.
    public const uint ZoneNoticeboardQueryC2S = 0x1234677Au;
    public const uint ZoneNoticeboardResponseS2C = 0x1234677Bu;
    public const uint ZoneNoticeboardCloseC2S = 0x1234677Cu;
    public const uint ZoneNoticeboardCloseAckS2C = 0x1234677Du;
    public const uint ZoneUiBoardSyncC2S = 0x12347E52u;
    public const uint ZoneUiBoardSyncAckS2C = 0x12347E53u;
    // Verified from captures/chatnoticeboard.pcapng ([4557], [4578]): Friendly Town NPC dialogue start/end notify.
    public const uint ZoneNpcDialogStartNotifyS2C = 0x1234446Fu;
    public const uint ZoneNpcDialogEndNotifyS2C = 0x1234443Cu;
    public const uint ZonePropStateNotifyS2C = 0x12346F7Cu;
    public const uint ZonePropDespawnPrepareS2C = 0x12346F43u;
    public const uint ZonePropDespawnNotifyS2C = 0x12346F7Du;
    public const uint ZoneEntityDespawnNotifyS2C = 0x12346F7Bu;
    public const uint ZoneCodexDialogNotifyS2C = 0x12346EEDu;
    public const uint ZoneCodexPromptTriggerS2C = 0x12346F25u;
    public const uint ZoneCameraTriggerNotifyS2C = 0x12346F50u;
    // Verified from 231357.pcapng ([104]/[285]/[685]/[930]) & 110200.pcapng ([103]/[263]/[614]/[802]):
    // 0x12344453 starts UE4 LevelSequence / Niagara ground shimmer guidance trails (CS_FI_FD_NightmareGuide, etc.);
    // 0x12344454 stops the named LevelSequence.
    public const uint ZoneLevelSequenceStartNotifyS2C = 0x12344453u;
    public const uint ZoneLevelSequenceStopNotifyS2C = 0x12344454u;
    public const uint ZoneAudioCueNotifyS2C = 0x12344454u;
    public const uint ZoneDialogScriptNotifyS2C = 0x1234445Du;
    public const uint ZoneQuestAcceptNotifyS2C = 0x1234177Au;
    public const uint ZoneQuestCompleteNotifyS2C = 0x12341771u;
    public const uint ZoneQuestObjectiveProgressS2C = 0x1234177Fu;
    public const uint ZoneQuestObjectiveDoneS2C = 0x12341770u;
    public const uint ZoneQuestStageClearS2C = 0x1234177Du;
    public const uint ZoneQuestStageStartS2C = 0x1234177Cu;
    public const uint ZoneQuestObjectiveStartS2C = 0x1234177Eu;
    public const uint ZoneQuestTimerDoneS2C = 0x1234462Du;
    public const uint ZoneQuestTimerStartS2C = 0x12344629u;
}

/// <summary>
/// Represents a framed raw packet after Gate 8-byte header decoding
/// ([uint32 totalLength ^ 0xB06C4A01][uint32 wireOpcode][payload] little-endian).
/// </summary>
public readonly record struct RawPacketFrame(uint Opcode, ReadOnlyMemory<byte> Payload);

/// <summary>
/// Verified [C2S] Gate world/region list request (0x1234F65D, 0-byte payload).
/// </summary>
public sealed record GateWorldListRequestPacket();

/// <summary>
/// Verified [C2S] Gate authentication request (0x1234F661, proto3 GateAuthRequest payload).
/// </summary>
public sealed record GateAuthRequestPacket(GateAuthRequest Payload);

/// <summary>
/// Verified [C2S] post-auth empty query #1 (0x1234F635, 0-byte payload).
/// </summary>
public sealed record GatePostAuthQuery1RequestPacket();

/// <summary>
/// Verified [C2S] post-auth empty query #2 (0x1234F628, 0-byte payload).
/// </summary>
public sealed record GatePostAuthQuery2RequestPacket();

/// <summary>
/// Verified [C2S] Gate character list request (0x1234F65A, 0-byte payload).
/// </summary>
public sealed record GateCharacterListRequestPacket();

/// <summary>
/// Verified [C2S] client echo of [S2C] ServerPing (0x1234F67A, proto3 GateServerPing payload).
/// </summary>
public sealed record GateClientPongPacket(GateServerPing Payload);

/// <summary>
/// Verified [C2S] client timestamp keep-alive ping (0x1234F615, proto3 GateClientPing payload).
/// </summary>
public sealed record GateClientPingPacket(GateClientPing Payload);

/// <summary>
/// Verified [C2S] client disconnect notification (0x1234F67F, proto3 GateDisconnectNotify payload).
/// </summary>
public sealed record GateDisconnectNotifyPacket(GateDisconnectNotify Payload);

/// <summary>
/// Verified [C2S] world selection request (0x1234F653, proto3 GateSelectWorldRequest payload).
/// </summary>
public sealed record GateSelectWorldRequestPacket(GateSelectWorldRequest Payload);

/// <summary>
/// Verified [C2S] lobby UI state/exit notification (0x1234F601, proto3 GateLobbyStateNotify payload).
/// </summary>
public sealed record GateLobbyStateNotifyPacket(GateLobbyStateNotify Payload);

/// <summary>
/// Verified [C2S] lobby telemetry/settings notification (0x1234F604, proto3 GateLobbySettingNotify payload).
/// </summary>
public sealed record GateLobbySettingNotifyPacket(GateLobbySettingNotify Payload);

/// <summary>
/// Verified [C2S] character name availability check request (0x1234F650, proto3 GateCharacterNameCheckRequest payload).
/// </summary>
public sealed record GateCharacterNameCheckRequestPacket(GateCharacterNameCheckRequest Payload);

/// <summary>
/// Verified [C2S] character creation request (0x1234F612, proto3 GateCreateCharacterRequest payload).
/// </summary>
public sealed record GateCreateCharacterRequestPacket(GateCreateCharacterRequest Payload);

/// <summary>
/// Verified [C2S] enter world request (0x1234F622, proto3 GateEnterWorldRequest payload).
/// </summary>
public sealed record GateEnterWorldRequestPacket(GateEnterWorldRequest Payload);

/// <summary>
/// Represents an incoming packet whose opcode has no registered handler yet.
/// </summary>
public sealed record UnknownPacket(uint Opcode, ReadOnlyMemory<byte> Payload);

/// <summary>
/// Represents an incoming packet that failed framing or decoding validation.
/// </summary>
public sealed record MalformedPacket(string Reason, ReadOnlyMemory<byte> RawBytes);

/// <summary>
/// Closed C# 15 union for decoded packet envelopes so router switches are exhaustive.
/// </summary>
public union PacketEnvelope(
    GateWorldListRequestPacket,
    GateAuthRequestPacket,
    GatePostAuthQuery1RequestPacket,
    GatePostAuthQuery2RequestPacket,
    GateCharacterListRequestPacket,
    GateClientPongPacket,
    GateClientPingPacket,
    GateDisconnectNotifyPacket,
    GateSelectWorldRequestPacket,
    GateLobbyStateNotifyPacket,
    GateLobbySettingNotifyPacket,
    GateCharacterNameCheckRequestPacket,
    GateCreateCharacterRequestPacket,
    GateEnterWorldRequestPacket,
    UnknownPacket,
    MalformedPacket);

/// <summary>
/// Indicates a packet was successfully handled.
/// </summary>
public sealed record PacketHandled();

/// <summary>
/// Indicates an incoming packet had an unknown opcode and should be logged for analysis.
/// </summary>
public sealed record UnknownOpcodeResult(uint Opcode, ReadOnlyMemory<byte> Payload);

/// <summary>
/// Indicates a protocol or framing error that requires closing the client connection.
/// </summary>
public sealed record ProtocolErrorResult(string Reason);

/// <summary>
/// Closed C# 15 union for packet handler outcomes.
/// </summary>
public union PacketHandlerResult(PacketHandled, UnknownOpcodeResult, ProtocolErrorResult);
