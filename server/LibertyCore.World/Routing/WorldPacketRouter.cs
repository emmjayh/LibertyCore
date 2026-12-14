using System.Diagnostics.CodeAnalysis;
using System.Threading.Channels;
using Google.Protobuf;
using LibertyCore.Shared.Ipc;
using LibertyCore.Shared.Packets;
using LibertyCore.Shared.Persistence;
using LibertyCore.Shared.Protocol;
using LibertyCore.Shared.World;
using LibertyCore.World.Handlers;
using LibertyCore.World.Simulation;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LibertyCore.World.Networking;

/// <summary>
/// Handles framed World TCP packets on ports 11000 (Unified Tutorial/Open-World) and 11003.
/// All S2C packets match captures/tcp_10000-11000-11003_live_20261205_231357.pcapng (plaintext proto3 + 0x12343987 LZ4 blocks).
/// </summary>
public sealed partial class WorldPacketRouter(
    ILogger<WorldPacketRouter> logger,
    ICharacterRepository characterRepository,
    WorldCommandChannel worldCommandChannel,
    IGameDataRepository? gameDataRepository = null,
    EquipmentAndWeaponHandler? equipmentHandler = null,
    TutorialDirector? tutorialDirector = null)
{
    private readonly EquipmentAndWeaponHandler _equipmentHandler =
        equipmentHandler ?? new EquipmentAndWeaponHandler(NullLogger<EquipmentAndWeaponHandler>.Instance, gameDataRepository);
    private readonly TutorialDirector _tutorialDirector =
        tutorialDirector ?? new TutorialDirector(NullLogger<TutorialDirector>.Instance, gameDataRepository);
    private readonly FloorElevationGrid _floorGrid = FloorElevationGrid.LoadFromCatalogOrDisk(gameDataRepository);
    public const uint TutorialZoneId = 20202;
    public const uint OpenWorldZoneId = 20212;

    private static readonly (float X, float Y, float Z) TutorialSpawn = (-856133.625f, 630478.1875f, -51117.01171875f);
    private static readonly (float X, float Y, float Z) OpenWorldSpawn = (-881360.25f, 617221.8125f, -43119.6171875f);

    public async ValueTask<bool> HandleFrameAsync(
        WorldSessionState session,
        RawPacketFrame frame,
        ChannelWriter<RawPacketFrame> outboundWriter,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        switch (frame.Opcode)
        {
            case WorldOpcodes.ZoneEnterRequestC2S:
                return await HandleZoneEnterAsync(session, frame.Payload, outboundWriter, cancellationToken).ConfigureAwait(false);

            case WorldOpcodes.ZoneSyncPingC2S:
                return HandleSyncPing(session, outboundWriter);

            case WorldOpcodes.ZoneFileTimePongC2S:
                logger.LogDebug(
                    "World [C2S] FileTimePong (0x{Opcode:X8}, {Len}B) on session {SessionId}.",
                    frame.Opcode,
                    frame.Payload.Length,
                    session.SessionId);
                return true;

            case WorldOpcodes.ZoneReturnToCharSelectRequestC2S:
                return await HandleReturnToCharSelectAsync(session, outboundWriter, cancellationToken).ConfigureAwait(false);

            case WorldOpcodes.ZoneDisconnectNotifyC2S:
                if (session.CharacterId > 0)
                {
                    await characterRepository.UpdateCharacterPositionAsync(
                        session.CharacterId,
                        (int)session.ZoneId,
                        session.HasPlaintextPosition ? session.X : session.AnchorX,
                        session.HasPlaintextPosition ? session.Y : session.AnchorY,
                        session.HasPlaintextPosition ? session.Z : session.AnchorZ,
                        cancellationToken).ConfigureAwait(false);
                    await characterRepository.UpdateCharacterVitalsAsync(
                        session.CharacterId,
                        session.CurrentHp,
                        session.MaxHp,
                        session.CurrentMp,
                        session.MaxMp,
                        cancellationToken).ConfigureAwait(false);
                    await characterRepository.UpdateCharacterProgressionAsync(
                        session.CharacterId,
                        session.Level,
                        session.Experience,
                        cancellationToken).ConfigureAwait(false);

                    List<CharacterInventoryEntity> dirtyItems = [];
                    lock (session.SyncRoot)
                    {
                        if (session.DirtyInventorySlots.Count > 0)
                        {
                            foreach (CharacterInventoryEntity inv in session.Inventory)
                            {
                                if (session.DirtyInventorySlots.Contains(inv.BagSlot))
                                {
                                    dirtyItems.Add(inv);
                                }
                            }
                            session.DirtyInventorySlots.Clear();
                        }
                    }

                    foreach (CharacterInventoryEntity inv in dirtyItems)
                    {
                        await characterRepository.UpsertInventoryItemAsync(
                            session.CharacterId,
                            inv.BagSlot,
                            inv.ItemTemplateId,
                            inv.Quantity,
                            inv.ItemGuid,
                            cancellationToken).ConfigureAwait(false);
                    }
                }

                logger.LogInformation(
                    "World [C2S] DisconnectNotify (0x{Opcode:X8}, {Len}B) persisted Char={CharId} and closing session {SessionId}.",
                    frame.Opcode,
                    frame.Payload.Length,
                    session.CharacterId,
                    session.SessionId);
                return false;

            case WorldOpcodes.ZoneMapEnterAckC2S:
                return await HandleMapEnterAckAsync(session, outboundWriter, cancellationToken).ConfigureAwait(false);

            case WorldOpcodes.ZoneMapLoadedAckC2S:
                return await HandleMapLoadedAckAsync(session, outboundWriter, cancellationToken).ConfigureAwait(false);

            case WorldOpcodes.ZoneReadyQuery10C2S:
                outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.ZoneReadyAck10S2C, ReadOnlyMemory<byte>.Empty));
                return true;

            case WorldOpcodes.ZoneReadyQuery11C2S:
                outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.ZoneReadyAck11S2C, ReadOnlyMemory<byte>.Empty));
                return true;

            case WorldOpcodes.ZoneReadyQuery13C2S:
                outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.ZoneReadyAck13S2C, ReadOnlyMemory<byte>.Empty));
                return true;

            case WorldOpcodes.ZoneReadyQuery1C2S:
                outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.ZoneReadyAck1S2C, new ZoneReadyInt5Reply { Value = 30 }.ToByteArray()));
                return true;

            case WorldOpcodes.ZoneReadyQuery2C2S:
                outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.ZoneReadyAck2S2C, new byte[] { 0x0A, 0x00 }));
                return true;

            case WorldOpcodes.ZoneReadyQuery3C2S:
                outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.ZoneEquipmentPresetTimersS2C, BuildEquipmentPresetTimers(session).ToByteArray()));
                return true;

            case WorldOpcodes.ZoneReadyQuery4C2S:
                outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.ZoneReadyAck4S2C, BuildScheduleTimers().ToByteArray()));
                return true;

            case WorldOpcodes.ZoneReadyQuery5C2S:
                outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.ZoneReadyAck5S2C, ReadOnlyMemory<byte>.Empty));
                return true;

            case WorldOpcodes.ZoneReadyQuery6C2S:
                outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.ZoneReadyAck6S2C, ReadOnlyMemory<byte>.Empty));
                return true;

            case WorldOpcodes.ZoneReadyQuery7C2S:
                outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.ZoneReadyAck7S2C, ReadOnlyMemory<byte>.Empty));
                return true;

            case WorldOpcodes.ZoneReadyQuery8C2S:
                outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.ZoneReadyAck8S2C, ReadOnlyMemory<byte>.Empty));
                outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.ZoneReadySubAck20S2C, ReadOnlyMemory<byte>.Empty));
                outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.ZoneStatusFlagNotifyS2C, new ZoneStatusFlagNotify { Value = ByteString.CopyFrom(0x00) }.ToByteArray()));
                return true;

            case WorldOpcodes.ZoneReadyQuery9C2S:
                outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.ZoneReadyAck9S2C, new ZoneReadyInt1Reply { Value = 2 }.ToByteArray()));
                return true;

            case WorldOpcodes.ZoneWeaponSwapRequestC2S:
                return HandleWeaponSwap(session, outboundWriter, frame.Opcode);

            case WorldOpcodes.ZoneClientStateNotifyC2S:
                // TODO: Unverified wire field — C2S 0x12347D81 (3-4B encrypted) fires when pressing Y (WeaponSwap) in local builds (124341/131835 logs); 0x12344436 remains the live 231357 swap opcode.
                if (session.CutsceneCompleted)
                {
                    return HandleWeaponSwap(session, outboundWriter, frame.Opcode);
                }

                logger.LogDebug(
                    "World [C2S] Pre-unlock state notify 0x{Opcode:X8} ({Len}B) on session {SessionId}.",
                    frame.Opcode,
                    frame.Payload.Length,
                    session.SessionId);
                return true;

            case WorldOpcodes.ZoneSkillMenuSyncRequestC2S:
                return HandleSkillMenuSync(session, frame.Payload, outboundWriter);

            case WorldOpcodes.ZoneReadyQuery15C2S:
                outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.ZoneReadyAck15S2C, new ZoneGuildStubReply { Id1 = 100311u, Id2 = 50343939u }.ToByteArray()));
                return true;

            case WorldOpcodes.ZoneReadyQuery16C2S:
                outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.ZoneReadyAck16S2C, ReadOnlyMemory<byte>.Empty));
                return true;

            case WorldOpcodes.ZoneReadyQuery17C2S:
                outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.ZoneReadyAck17S2C, ReadOnlyMemory<byte>.Empty));
                return true;

            case WorldOpcodes.ZoneReadyQuery18C2S:
                outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.ZoneReadyAck18S2C, new byte[] { 0x22, 0x00 }));
                return true;

            case WorldOpcodes.ZoneReadyQuery19C2S:
                outboundWriter.TryWrite(new RawPacketFrame(
                    WorldOpcodes.ZoneReadyAck19S2C,
                    new ZoneAccountModeReply
                    {
                        WorldLabelNum = 992,
                        CharacterId = session.CharacterId,
                        Nested = new ZoneSlotTabEntry { TabId = 18 }
                    }.ToByteArray()));
                return true;

            case WorldOpcodes.ZoneReadyQuery20C2S:
                outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.ZoneReadyAck20S2C, ReadOnlyMemory<byte>.Empty));
                return true;

            case WorldOpcodes.ZoneCutsceneFinishC2S:
                return await HandleCutsceneFinishAsync(session, outboundWriter, cancellationToken).ConfigureAwait(false);

            case WorldOpcodes.ZoneTargetSelectC2S:
                return HandleTargetSelect(session, frame.Payload, outboundWriter);

            case WorldOpcodes.ZoneActionOrSkillCastC2S:
                return HandleSkillCast(session, frame.Payload, outboundWriter);

            case WorldOpcodes.ZoneSkillTriggerC2S:
                return HandleSkillTrigger(session, frame.Payload, outboundWriter);

            case WorldOpcodes.ZoneCombatStateToggleC2S:
                return HandleCombatStateToggle(session, outboundWriter);

            case WorldOpcodes.ZoneClientPresetC2S:
                outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.ZoneClientPresetS2C, new ZoneLeaderboardReply { PageSize = 20, MaxCount = 1000 }.ToByteArray()));
                return true;

            case WorldOpcodes.ZoneClientPreset2C2S:
                outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.ZoneClientPreset2S2C, new ZoneLeaderboardReply { PageSize = 20, MaxCount = 1000 }.ToByteArray()));
                return true;

            case WorldOpcodes.ZoneClientPreset3C2S:
                outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.ZoneClientPreset3S2C, new ZoneLeaderboardReply { PageSize = 20, MaxCount = 1000 }.ToByteArray()));
                return true;

            case WorldOpcodes.ZoneEscapeRequestC2S:
                return HandleEscapeRequest(session, outboundWriter);

            case WorldOpcodes.ZoneEscapeWarpAckC2S:
                return await HandleEscapeWarpAckAsync(session, outboundWriter, cancellationToken).ConfigureAwait(false);

            case WorldOpcodes.ZoneClientSetupBlobC2S:
            case WorldOpcodes.ZoneClientReady1C2S:
            case WorldOpcodes.ZoneClientReady2C2S:
            case WorldOpcodes.ZoneClientReady3C2S:
            case WorldOpcodes.ZoneClientRuntimeSyncC2S:
            case WorldOpcodes.ZoneSecurityTelemetryC2S:
            case WorldOpcodes.ZoneClientMapMarkerC2S:
            case WorldOpcodes.ZoneTutorialPromptOpenC2S:
                logger.LogDebug(
                    "World [C2S] Post-spawn/tutorial notify 0x{Opcode:X8} ({Len}B) on session {SessionId}.",
                    frame.Opcode,
                    frame.Payload.Length,
                    session.SessionId);
                return true;

            case WorldOpcodes.ZoneTutorialPromptCloseC2S:
                return HandleTutorialPromptClose(session, outboundWriter);

            case WorldOpcodes.ZoneCutsceneSyncC2S:
                outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.ZoneCutsceneSyncAckS2C, ReadOnlyMemory<byte>.Empty));
                return true;

            case WorldOpcodes.ZoneDashMorphEquipC2S:
                if (session.ActiveMorphId == 0)
                {
                    session.ActiveMorphId = 1000202u;
                }
                outboundWriter.TryWrite(new RawPacketFrame(
                    WorldOpcodes.ZoneDashMorphEquipAckS2C,
                    new ZoneMorphAckNotify { MorphId = session.ActiveMorphId }.ToByteArray()));
                return true;

            case WorldOpcodes.ZoneGlideMorphEquipC2S:
                outboundWriter.TryWrite(new RawPacketFrame(
                    WorldOpcodes.ZoneGlideMorphEquipAckS2C,
                    new ZoneMorphAckNotify { MorphId = 1000402u }.ToByteArray()));
                return true;

            case WorldOpcodes.ZoneMorphActivateC2S:
                return HandleMorphActivate(session, outboundWriter);

            case WorldOpcodes.ZoneMorphCancelC2S:
                return HandleMorphCancel(session, outboundWriter);

            case WorldOpcodes.ZoneGrappleCastC2S:
                return HandleGrappleCast(session, outboundWriter);

            case WorldOpcodes.ZoneEntityWarpRequestC2S:
                return HandleEntityWarpRequest(session, outboundWriter);

            case WorldOpcodes.ZonePropInteract1C2S:
                if (TryHandleNpcInteract(session, frame.Payload.Span, outboundWriter, logger))
                {
                    return true;
                }

                if (session.ZoneId != TutorialZoneId)
                {
                    ulong targetPropId = session.CurrentTargetEntityId > 1 ? session.CurrentTargetEntityId : 0UL;
                    outboundWriter.TryWrite(new RawPacketFrame(
                        WorldOpcodes.ZonePropInteract1S2C,
                        new ZonePropInteractReply
                        {
                            PropEntityId = targetPropId,
                            Detail5 = new ZonePropInteractDetail { ItemOrActionId = 18000008u }
                        }.ToByteArray()));
                    return true;
                }

                outboundWriter.TryWrite(new RawPacketFrame(
                    WorldOpcodes.ZonePropInteract1S2C,
                    new ZonePropInteractReply
                    {
                        PropEntityId = 26279418UL,
                        Detail5 = new ZonePropInteractDetail { ItemOrActionId = 9000004u, Param2 = 1751954361u, Empty3 = ByteString.Empty }
                    }.ToByteArray()));
                return true;

            case WorldOpcodes.ZonePropInteract2C2S:
                if (session.ZoneId != TutorialZoneId)
                {
                    ulong targetPropId = session.CurrentTargetEntityId > 1 ? session.CurrentTargetEntityId : 0UL;
                    outboundWriter.TryWrite(new RawPacketFrame(
                        WorldOpcodes.ZonePropInteract2S2C,
                        new ZonePropInteractReply
                        {
                            PropEntityId = targetPropId,
                            Detail6 = new ZonePropInteractDetail { ItemOrActionId = 18000008u }
                        }.ToByteArray()));
                    return true;
                }

                outboundWriter.TryWrite(new RawPacketFrame(
                    WorldOpcodes.ZonePropInteract2S2C,
                    new ZonePropInteractReply
                    {
                        PropEntityId = 26279418UL,
                        StatusCode = 414,
                        Detail6 = new ZonePropInteractDetail { ItemOrActionId = 9000004u, Param2 = 1751954361u, Empty3 = ByteString.Empty }
                    }.ToByteArray()));
                return true;

            case WorldOpcodes.ZonePropInteract3C2S:
                return HandlePropInteractComplete(session, outboundWriter);

            case WorldOpcodes.ZoneNameCheckRequestC2S:
                return await HandleZoneNameCheckAsync(session, frame.Payload, outboundWriter, cancellationToken).ConfigureAwait(false);

            case WorldOpcodes.ZoneNameConfirmRequestC2S:
                return await HandleZoneNameConfirmAsync(session, frame.Payload, outboundWriter, cancellationToken).ConfigureAwait(false);

            case WorldOpcodes.ZoneMoveSyncC2S:
                return HandleMoveSync(session, frame.Payload, outboundWriter);

            case WorldOpcodes.ZoneEntityStopC2S:
                return HandleEntityStop(session, frame.Payload, outboundWriter);

            case WorldOpcodes.ZoneSplineMoveC2S:
                return HandleSplineMove(session, frame.Payload, outboundWriter);

            case 0x12347A4Fu:
            case 0x12347A4Cu:
                // TODO: Unverified wire field — 0B client movement/action state notifies observed in local logs; acknowledge cleanly without spamming warnings.
                logger.LogDebug(
                    "World [C2S] Client action state notify 0x{Opcode:X8} ({Len}B) on session {SessionId}.",
                    frame.Opcode,
                    frame.Payload.Length,
                    session.SessionId);
                return true;

            default:
                string hexDump = frame.Payload.IsEmpty
                    ? "<empty>"
                    : Convert.ToHexString(frame.Payload.Span);
                logger.LogWarning(
                    "Unknown World packet on port {Port} session {SessionId}: Opcode=0x{Opcode:X8}, Length={Length}, Hex={HexDump}",
                    session.ListenPort,
                    session.SessionId,
                    frame.Opcode,
                    frame.Payload.Length,
                    hexDump);
                worldCommandChannel.Writer.TryWrite(
                    new InboundPacketCommand(session.SessionId, new UnknownPacket(frame.Opcode, frame.Payload)));
                return true;
        }
    }


    private bool HandleSyncPing(WorldSessionState session, ChannelWriter<RawPacketFrame> outboundWriter)
    {
        ulong tickUs = 168260000000000UL + (ulong)(session.ConnectedTimer.Elapsed.TotalMilliseconds * 1000.0);
        var reply = new ZoneServerSyncPing { ServerTickUs = tickUs };
        outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.ZoneSyncPingS2C, reply.ToByteArray()));
        return true;
    }


    private static bool TryParseProto<TMessage>(
        ReadOnlySpan<byte> payload,
        MessageParser<TMessage> parser,
        [NotNullWhen(true)] out TMessage? message)
        where TMessage : class, IMessage<TMessage>
    {
        try
        {
            message = parser.ParseFrom(payload);
            return true;
        }
        catch (InvalidProtocolBufferException)
        {
            message = null;
            return false;
        }
    }
}
