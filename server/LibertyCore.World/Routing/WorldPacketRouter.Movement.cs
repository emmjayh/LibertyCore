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
using LibertyCore.World.Handlers;
using LibertyCore.World.Simulation;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LibertyCore.World.Networking;


public sealed partial class WorldPacketRouter
{
    private bool HandleMorphActivate(
        WorldSessionState session,
        ChannelWriter<RawPacketFrame> outboundWriter)
    {
        uint morphId;
        float morphMoveSpeed = 1000.0f;
        float morphSpeedScale = 1.35f;
        int seqA;
        int seqB;
        lock (session.SyncRoot)
        {
            if (session.ZoneId != TutorialZoneId && (!session.IsAlive || session.HasMoveDisableAbnormal))
            {
                outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.ZoneMorphCancelAckS2C, new ZoneMorphAckNotify { MorphId = 0u }.ToByteArray()));
                outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.ZoneInputControlNotifyS2C, new ZoneInputControlNotify { UnknownField2 = 1 }.ToByteArray()));
                logger.LogDebug(
                    "World [C2S] DashMorphActivate (0x{Opcode:X8}) blocked in Open World (Alive={Alive}, MoveDisabled={MoveDisabled}) on session {SessionId}.",
                    WorldOpcodes.ZoneMorphActivateC2S,
                    session.IsAlive,
                    session.HasMoveDisableAbnormal,
                    session.SessionId);
                return true;
            }

            morphId = session.ActiveMorphId != 0 ? session.ActiveMorphId : 1000202u;
            if (gameDataRepository is not null &&
                gameDataRepository.Morphs.TryGetValue((int)morphId, out MorphTemplateRecord? morphRecord) &&
                morphRecord.MoveSpeed > 0f)
            {
                morphMoveSpeed = morphRecord.MoveSpeed;
                morphSpeedScale = Math.Clamp(morphRecord.MoveSpeed / 600.0f, 1.0f, 2.5f);
            }

            session.IsMorphed = true;
            session.MoveSpeed = morphMoveSpeed;
            session.DashGraceUntilUtc = DateTimeOffset.UtcNow.AddSeconds(5);
            seqA = session.ActorStateSequence += 2;
            seqB = session.ActorStateSequence += 2;
            session.MorphStateSeqA = seqA;
            session.MorphStateSeqB = seqB;
        }

        // Verified byte-for-byte from 231357.pcapng [1619..1628]:
        // C2S 0x1234444F -> S2C 0x12344440 (0B) + 0x12346FD7 (speed scale) + 0x12344A7B (1926950088)
        // + 0x12346F36 (morph_id=1000202 low-profile wolf capsule) + 0x12344A7B (1900079508) + 0x12346E77.
        var physics = new ZoneMorphPhysicsBlock
        {
            SpeedScale = new ZoneMorphFloatVal { Value = morphSpeedScale },
            HeightScale = new ZoneMorphFloatVal { Value = 1.0f }
        };

        RawPacketFrame[] batch =
        [
            new RawPacketFrame(WorldOpcodes.ZoneMorphActivateAckS2C, ReadOnlyMemory<byte>.Empty),
            new RawPacketFrame(WorldOpcodes.ZoneMorphPhysicsNotifyS2C, new ZoneMorphPhysicsNotify { Physics = physics }.ToByteArray()),
            new RawPacketFrame(
                WorldOpcodes.ZoneActorStateNotifyS2C,
                BuildActorControllerState(session, 1926950088u, slotType: 286u, targetEntityId: session.EntityId, lifeMode: 2, sequence: seqA, includeTransform: false).ToByteArray()),
            new RawPacketFrame(
                WorldOpcodes.ZoneMorphTransformNotifyS2C,
                new ZoneMorphTransformNotify
                {
                    EntityId = session.EntityId,
                    MorphId = morphId,
                    Flag6 = 1,
                    Physics = physics
                }.ToByteArray()),
            new RawPacketFrame(
                WorldOpcodes.ZoneActorStateNotifyS2C,
                BuildActorControllerState(session, 1900079508u, slotType: 284u, targetEntityId: session.EntityId, lifeMode: 2, sequence: seqB, includeTransform: false).ToByteArray()),
            new RawPacketFrame(WorldOpcodes.ZonePlayerStatsUpdateS2C, BuildStatsDeltaVitalsB(session).ToByteArray())
        ];
        outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.Lz4BatchS2C, Lz4BlockCodec.EncodeBatchedFrames(batch)));
        logger.LogInformation(
            "World [C2S] DashMorphActivate (0x{Opcode:X8}) -> [S2C] 0x{Ack:X8} + 0x{Xform:X8} (MorphId={MorphId}, Speed={Speed}) on session {SessionId}.",
            WorldOpcodes.ZoneMorphActivateC2S,
            WorldOpcodes.ZoneMorphActivateAckS2C,
            WorldOpcodes.ZoneMorphTransformNotifyS2C,
            morphId,
            session.MoveSpeed,
            session.SessionId);
        return true;
    }

    private bool HandleMorphCancel(
        WorldSessionState session,
        ChannelWriter<RawPacketFrame> outboundWriter)
    {
        bool wasGlideMorphed;
        lock (session.SyncRoot)
        {
            wasGlideMorphed = session.IsGlideMorphed;
        }

        if (wasGlideMorphed)
        {
            return HandleGlideLand(session, outboundWriter, emitMorphCancelAck: true);
        }

        uint morphId;
        int seqA;
        int seqB;
        lock (session.SyncRoot)
        {
            session.IsMorphed = false;
            session.MoveSpeed = 600.0f;
            morphId = session.ActiveMorphId != 0 ? session.ActiveMorphId : 1000202u;
            seqA = session.MorphStateSeqA > 0 ? session.MorphStateSeqA : 228;
            seqB = session.MorphStateSeqB > 0 ? session.MorphStateSeqB : 240;
            session.MorphStateSeqA = 0;
            session.MorphStateSeqB = 0;
        }

        // Verified byte-for-byte from 231357.pcapng [1513..1524]:
        // C2S 0x12344441 -> S2C 0x12344442 (#2=1000202) + 0x12346F72 (6010 @ 2000ms) + 0x12344A7C (1926950088)
        // + 0x12346FD7 (0B) + 0x12346F36 (morph_id=2 human) + 0x12344A7C (1900079508) + 0x12346E77.
        var morphCooldown = new ZoneTutorialFeatureUnlockNotify
        {
            Entries = { new ZoneFeatureUnlockEntry { FeatureId = 6010, DurationMs = 2000, RemainingMs = 2000 } }
        };

        RawPacketFrame[] batch =
        [
            new RawPacketFrame(WorldOpcodes.ZoneMorphCancelAckS2C, new ZoneMorphAckNotify { MorphId = morphId }.ToByteArray()),
            new RawPacketFrame(WorldOpcodes.ZoneFeatureUnlockNotifyS2C, morphCooldown.ToByteArray()),
            new RawPacketFrame(
                WorldOpcodes.ZoneActorStateRemoveNotifyS2C,
                new ZoneActorStateRemoveNotify
                {
                    StateHash = 1926950088u,
                    EntityId = session.EntityId,
                    SlotType = 286u,
                    TargetEntityId = session.EntityId,
                    Sequence = seqA,
                    Flag6 = 1
                }.ToByteArray()),
            new RawPacketFrame(WorldOpcodes.ZoneMorphPhysicsNotifyS2C, ReadOnlyMemory<byte>.Empty),
            new RawPacketFrame(
                WorldOpcodes.ZoneMorphTransformNotifyS2C,
                new ZoneMorphTransformNotify
                {
                    EntityId = session.EntityId,
                    MorphId = 2u,
                    Flag6 = 1
                }.ToByteArray()),
            new RawPacketFrame(
                WorldOpcodes.ZoneActorStateRemoveNotifyS2C,
                new ZoneActorStateRemoveNotify
                {
                    StateHash = 1900079508u,
                    EntityId = session.EntityId,
                    SlotType = 284u,
                    TargetEntityId = session.EntityId,
                    Sequence = seqB,
                    Flag6 = 1
                }.ToByteArray()),
            new RawPacketFrame(WorldOpcodes.ZonePlayerStatsUpdateS2C, BuildStatsDeltaVitalsB(session).ToByteArray())
        ];
        outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.Lz4BatchS2C, Lz4BlockCodec.EncodeBatchedFrames(batch)));
        logger.LogInformation(
            "World [C2S] DashMorphCancel (0x{Opcode:X8}) -> [S2C] 0x{Ack:X8} + 0x{Xform:X8} (Human=2, Speed=600) on session {SessionId}.",
            WorldOpcodes.ZoneMorphCancelC2S,
            WorldOpcodes.ZoneMorphCancelAckS2C,
            WorldOpcodes.ZoneMorphTransformNotifyS2C,
            session.SessionId);
        return true;
    }

    public static bool AppendMorphCleanupFramesLocked(WorldSessionState session, List<RawPacketFrame> batch)
    {
        if (!session.IsMorphed && !session.IsGlideMorphed)
        {
            return false;
        }

        bool wasGlide = session.IsGlideMorphed;
        session.IsMorphed = false;
        session.IsGlideMorphed = false;
        session.MoveSpeed = 600.0f;
        int seqA = session.MorphStateSeqA > 0 ? session.MorphStateSeqA : 228;
        int seqB = session.MorphStateSeqB > 0 ? session.MorphStateSeqB : 240;
        int gSeqA = session.GlideStateSeqA > 0 ? session.GlideStateSeqA : seqA;
        int gSeqB = session.GlideStateSeqB > 0 ? session.GlideStateSeqB : 242;
        int gSeqC = session.GlideStateSeqC > 0 ? session.GlideStateSeqC : 244;
        session.MorphStateSeqA = 0;
        session.MorphStateSeqB = 0;
        session.GlideStateSeqA = 0;
        session.GlideStateSeqB = 0;
        session.GlideStateSeqC = 0;

        if (wasGlide)
        {
            batch.Add(new RawPacketFrame(WorldOpcodes.ZoneGlideEndNotifyS2C, BuildGlideEndPayload(session.EntityId)));
            batch.Add(new RawPacketFrame(
                WorldOpcodes.ZoneActorStateRemoveNotifyS2C,
                new ZoneActorStateRemoveNotify
                {
                    StateHash = 1890038162u,
                    EntityId = session.EntityId,
                    SlotType = 226u,
                    TargetEntityId = session.EntityId,
                    Sequence = gSeqC,
                    Flag6 = 1
                }.ToByteArray()));
            batch.Add(new RawPacketFrame(
                WorldOpcodes.ZoneActorStateRemoveNotifyS2C,
                new ZoneActorStateRemoveNotify
                {
                    StateHash = 1927613774u,
                    EntityId = session.EntityId,
                    SlotType = 222u,
                    TargetEntityId = session.EntityId,
                    Sequence = gSeqB,
                    Flag6 = 1
                }.ToByteArray()));
            batch.Add(new RawPacketFrame(WorldOpcodes.ZoneGlidePhysicsNotifyS2C, ReadOnlyMemory<byte>.Empty));
        }

        batch.Add(new RawPacketFrame(
            WorldOpcodes.ZoneActorStateRemoveNotifyS2C,
            new ZoneActorStateRemoveNotify
            {
                StateHash = 1926950088u,
                EntityId = session.EntityId,
                SlotType = 286u,
                TargetEntityId = session.EntityId,
                Sequence = wasGlide ? gSeqA : seqA,
                Flag6 = 1
            }.ToByteArray()));
        batch.Add(new RawPacketFrame(WorldOpcodes.ZoneMorphPhysicsNotifyS2C, ReadOnlyMemory<byte>.Empty));
        batch.Add(new RawPacketFrame(
            WorldOpcodes.ZoneMorphTransformNotifyS2C,
            new ZoneMorphTransformNotify
            {
                EntityId = session.EntityId,
                MorphId = 2u,
                Flag6 = 1
            }.ToByteArray()));
        batch.Add(new RawPacketFrame(
            WorldOpcodes.ZoneActorStateRemoveNotifyS2C,
            new ZoneActorStateRemoveNotify
            {
                StateHash = 1900079508u,
                EntityId = session.EntityId,
                SlotType = 284u,
                TargetEntityId = session.EntityId,
                Sequence = seqB,
                Flag6 = 1
            }.ToByteArray()));
        return true;
    }

    // Verified retail 36B glide physics block (captures/talandre.pcapng [9673]/[9678]/[9680], [32956]/[32961]/[32963]):
    // #1=650.0f speed, #2={1.5f, 0.537f}, #3={1.1f, 0.537f}, #4={#2=3.85f}
    private static readonly byte[] RetailGlidePhysicsBlock = Convert.FromHexString(
        "0D00802244120A0D0000C03F15D578093F1A0A0DCDCC8C3F15D578093F22051566667640");

    private bool HandleGlideStart(
        WorldSessionState session,
        ChannelWriter<RawPacketFrame> outboundWriter)
    {
        uint glideMorphId;
        bool wasDashMorphed;
        int prevDashSeqA;
        int prevDashSeqB;
        int gSeqA;
        int gSeqB;
        int gSeqC;
        float px, py, pz;
        uint heading;

        lock (session.SyncRoot)
        {
            if (session.ZoneId != TutorialZoneId && (!session.IsAlive || session.HasMoveDisableAbnormal))
            {
                outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.ZoneGlideEndNotifyS2C, BuildGlideEndPayload(session.EntityId)));
                outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.ZoneInputControlNotifyS2C, new ZoneInputControlNotify { UnknownField2 = 1 }.ToByteArray()));
                return true;
            }

            wasDashMorphed = session.IsMorphed && !session.IsGlideMorphed;
            prevDashSeqA = session.MorphStateSeqA;
            prevDashSeqB = session.MorphStateSeqB;
            session.MorphStateSeqA = 0;
            session.MorphStateSeqB = 0;

            glideMorphId = session.EquippedGlideMorphId != 0 ? session.EquippedGlideMorphId : 1000402u;
            session.IsGlideMorphed = true;
            session.IsMorphed = true;
            session.MoveSpeed = 650.0f;
            session.DashGraceUntilUtc = DateTimeOffset.UtcNow.AddSeconds(8);
            gSeqA = session.ActorStateSequence += 2;
            gSeqB = session.ActorStateSequence += 2;
            gSeqC = session.ActorStateSequence += 2;
            session.GlideStateSeqA = gSeqA;
            session.GlideStateSeqB = gSeqB;
            session.GlideStateSeqC = gSeqC;

            px = session.HasPlaintextPosition ? session.X : session.AnchorX;
            py = session.HasPlaintextPosition ? session.Y : session.AnchorY;
            pz = session.HasPlaintextPosition ? session.Z : session.AnchorZ;
            heading = session.Heading;
        }

        // Verified from captures/talandre.pcapng [9670..9690] & [32953..32975]:
        // Clear any prior Dash Morph physics (0x12346FD7 0B), then emit 0x12346FD6 (38B glide physics),
        // 0x12344A7B (1926950088u, 1927613774u, 1890038162u), 0x12346F36 (MorphId + #7 GlidePhysics),
        // 0x12347A55 (ZoneGlideStartAckS2C), and 0x12346E77 vitals.
        List<RawPacketFrame> batch = [];
        if (wasDashMorphed)
        {
            batch.Add(new RawPacketFrame(
                WorldOpcodes.ZoneActorStateRemoveNotifyS2C,
                new ZoneActorStateRemoveNotify
                {
                    StateHash = 1926950088u,
                    EntityId = session.EntityId,
                    SlotType = 286u,
                    TargetEntityId = session.EntityId,
                    Sequence = prevDashSeqA > 0 ? prevDashSeqA : 228,
                    Flag6 = 1
                }.ToByteArray()));
            batch.Add(new RawPacketFrame(
                WorldOpcodes.ZoneActorStateRemoveNotifyS2C,
                new ZoneActorStateRemoveNotify
                {
                    StateHash = 1900079508u,
                    EntityId = session.EntityId,
                    SlotType = 284u,
                    TargetEntityId = session.EntityId,
                    Sequence = prevDashSeqB > 0 ? prevDashSeqB : 240,
                    Flag6 = 1
                }.ToByteArray()));
        }

        batch.Add(new RawPacketFrame(WorldOpcodes.ZoneMorphPhysicsNotifyS2C, ReadOnlyMemory<byte>.Empty));
        batch.Add(new RawPacketFrame(WorldOpcodes.ZoneGlidePhysicsNotifyS2C, BuildGlidePhysicsNotifyPayload()));
        batch.Add(new RawPacketFrame(
            WorldOpcodes.ZoneActorStateNotifyS2C,
            BuildActorControllerState(session, 1926950088u, slotType: 222u, targetEntityId: session.EntityId, lifeMode: 2, sequence: gSeqA, includeTransform: false).ToByteArray()));
        batch.Add(new RawPacketFrame(
            WorldOpcodes.ZoneActorStateNotifyS2C,
            BuildActorControllerState(session, 1927613774u, slotType: 222u, targetEntityId: session.EntityId, lifeMode: 2, sequence: gSeqB, includeTransform: false).ToByteArray()));
        batch.Add(new RawPacketFrame(
            WorldOpcodes.ZoneMorphTransformNotifyS2C,
            BuildGlideMorphTransformPayload(session.EntityId, glideMorphId)));
        batch.Add(new RawPacketFrame(
            WorldOpcodes.ZoneGlideStartAckS2C,
            BuildGlideStartAckPayload(px, py, pz, heading, glideMorphId)));
        batch.Add(new RawPacketFrame(
            WorldOpcodes.ZoneActorStateNotifyS2C,
            BuildActorControllerState(session, 1890038162u, slotType: 226u, targetEntityId: session.EntityId, lifeMode: 2, sequence: gSeqC, includeTransform: false).ToByteArray()));
        batch.Add(new RawPacketFrame(WorldOpcodes.ZonePlayerStatsUpdateS2C, BuildStatsDeltaVitalsB(session).ToByteArray()));

        outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.Lz4BatchS2C, Lz4BlockCodec.EncodeBatchedFrames(batch.ToArray())));
        logger.LogInformation(
            "World [C2S] GlideMorphStart (0x{Opcode:X8}) -> [S2C] 0x{Phys:X8} + 0x{Xform:X8} + 0x{Ack:X8} (MorphId={MorphId}) on session {SessionId}.",
            WorldOpcodes.ZoneGlideStartC2S,
            WorldOpcodes.ZoneGlidePhysicsNotifyS2C,
            WorldOpcodes.ZoneMorphTransformNotifyS2C,
            WorldOpcodes.ZoneGlideStartAckS2C,
            glideMorphId,
            session.SessionId);
        return true;
    }

    private bool HandleGlideMoveSync(
        WorldSessionState session,
        ReadOnlyMemory<byte> payload)
    {
        lock (session.SyncRoot)
        {
            session.DashGraceUntilUtc = DateTimeOffset.UtcNow.AddSeconds(5);
            if (!payload.IsEmpty && TryParsePlaintextMovePos(payload.Span, out float x, out float y, out float z, out uint heading))
            {
                session.X = x;
                session.Y = y;
                session.Z = z;
                session.AnchorX = x;
                session.AnchorY = y;
                session.AnchorZ = z;
                session.Heading = heading;
                session.HasPlaintextPosition = true;
            }
        }

        return true;
    }

    private bool HandleGlideLand(
        WorldSessionState session,
        ChannelWriter<RawPacketFrame> outboundWriter,
        bool emitMorphCancelAck = false)
    {
        uint glideMorphId;
        int gSeqA;
        int gSeqB;
        int gSeqC;
        lock (session.SyncRoot)
        {
            glideMorphId = session.EquippedGlideMorphId != 0 ? session.EquippedGlideMorphId : 1000402u;
            session.IsGlideMorphed = false;
            session.IsMorphed = false;
            session.MoveSpeed = 600.0f;
            gSeqA = session.GlideStateSeqA > 0 ? session.GlideStateSeqA : 228;
            gSeqB = session.GlideStateSeqB > 0 ? session.GlideStateSeqB : 242;
            gSeqC = session.GlideStateSeqC > 0 ? session.GlideStateSeqC : 244;
            session.GlideStateSeqA = 0;
            session.GlideStateSeqB = 0;
            session.GlideStateSeqC = 0;
        }

        // Verified from captures/talandre.pcapng [12646..12669]:
        // C2S 0x12347A34 -> S2C 0x12347A4A (EntityId) + 0x12344A7C (1890038162, 1926950088, 1927613774)
        // + 0x12346F72 (FeatureId=6008 @ 1254ms) + 0x12346FD6 (0B) + 0x12346F36 (Human=2) + 0x12346E77.
        var glideCooldown = new ZoneTutorialFeatureUnlockNotify
        {
            Entries = { new ZoneFeatureUnlockEntry { FeatureId = 6008, DurationMs = 1254, RemainingMs = 1254 } }
        };

        List<RawPacketFrame> batch = [];
        if (emitMorphCancelAck)
        {
            batch.Add(new RawPacketFrame(WorldOpcodes.ZoneMorphCancelAckS2C, new ZoneMorphAckNotify { MorphId = glideMorphId }.ToByteArray()));
        }

        batch.Add(new RawPacketFrame(WorldOpcodes.ZoneGlideEndNotifyS2C, BuildGlideEndPayload(session.EntityId)));
        batch.Add(new RawPacketFrame(
            WorldOpcodes.ZoneActorStateRemoveNotifyS2C,
            new ZoneActorStateRemoveNotify
            {
                StateHash = 1890038162u,
                EntityId = session.EntityId,
                SlotType = 226u,
                TargetEntityId = session.EntityId,
                Sequence = gSeqC,
                Flag6 = 1
            }.ToByteArray()));
        batch.Add(new RawPacketFrame(WorldOpcodes.ZoneFeatureUnlockNotifyS2C, glideCooldown.ToByteArray()));
        batch.Add(new RawPacketFrame(
            WorldOpcodes.ZoneActorStateRemoveNotifyS2C,
            new ZoneActorStateRemoveNotify
            {
                StateHash = 1926950088u,
                EntityId = session.EntityId,
                SlotType = 222u,
                TargetEntityId = session.EntityId,
                Sequence = gSeqA,
                Flag6 = 1
            }.ToByteArray()));
        batch.Add(new RawPacketFrame(
            WorldOpcodes.ZoneActorStateRemoveNotifyS2C,
            new ZoneActorStateRemoveNotify
            {
                StateHash = 1927613774u,
                EntityId = session.EntityId,
                SlotType = 222u,
                TargetEntityId = session.EntityId,
                Sequence = gSeqB,
                Flag6 = 1
            }.ToByteArray()));
        batch.Add(new RawPacketFrame(WorldOpcodes.ZoneGlidePhysicsNotifyS2C, ReadOnlyMemory<byte>.Empty));
        batch.Add(new RawPacketFrame(
            WorldOpcodes.ZoneMorphTransformNotifyS2C,
            new ZoneMorphTransformNotify
            {
                EntityId = session.EntityId,
                MorphId = 2u,
                Flag6 = 1
            }.ToByteArray()));
        batch.Add(new RawPacketFrame(WorldOpcodes.ZonePlayerStatsUpdateS2C, BuildStatsDeltaVitalsB(session).ToByteArray()));

        outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.Lz4BatchS2C, Lz4BlockCodec.EncodeBatchedFrames(batch.ToArray())));
        logger.LogInformation(
            "World [C2S] GlideMorphLand (0x{Opcode:X8}) -> [S2C] 0x{End:X8} + 0x{Phys:X8} (0B) + 0x{Xform:X8} (Human=2) on session {SessionId}.",
            emitMorphCancelAck ? WorldOpcodes.ZoneMorphCancelC2S : WorldOpcodes.ZoneGlideLandC2S,
            WorldOpcodes.ZoneGlideEndNotifyS2C,
            WorldOpcodes.ZoneGlidePhysicsNotifyS2C,
            WorldOpcodes.ZoneMorphTransformNotifyS2C,
            session.SessionId);
        return true;
    }

    private static byte[] BuildGlidePhysicsNotifyPayload()
    {
        using var ms = new MemoryStream(40);
        using (var cos = new CodedOutputStream(ms, leaveOpen: true))
        {
            cos.WriteTag(1, WireFormat.WireType.LengthDelimited);
            cos.WriteBytes(ByteString.CopyFrom(RetailGlidePhysicsBlock));
        }
        return ms.ToArray();
    }

    private static byte[] BuildGlideMorphTransformPayload(ulong entityId, uint morphId)
    {
        using var ms = new MemoryStream(64);
        using (var cos = new CodedOutputStream(ms, leaveOpen: true))
        {
            cos.WriteTag(1, WireFormat.WireType.Varint);
            cos.WriteUInt64(entityId);
            cos.WriteTag(2, WireFormat.WireType.Varint);
            cos.WriteUInt32(morphId);
            cos.WriteTag(6, WireFormat.WireType.Varint);
            cos.WriteInt32(1);
            cos.WriteTag(7, WireFormat.WireType.LengthDelimited);
            cos.WriteBytes(ByteString.CopyFrom(RetailGlidePhysicsBlock));
        }
        return ms.ToArray();
    }

    private static byte[] BuildGlideStartAckPayload(float x, float y, float z, uint heading, uint morphId)
    {
        // Verified [9680]/[32963]/[39920]: #2=1, #4 Velocity(vx, vy, -349.05f), #5 Transform(x,y,z,heading), #6 MorphId, #8 GlidePhysics(36B)
        float yawRad = (heading % 65536u) * (MathF.PI * 2.0f / 65536.0f);
        byte[] velBytes = new WorldVector3
        {
            X = MathF.Cos(yawRad) * 650.0f,
            Y = MathF.Sin(yawRad) * 650.0f,
            Z = -349.05f
        }.ToByteArray();
        byte[] transformBytes = new WorldTransform
        {
            Position = new WorldVector3 { X = x, Y = y, Z = z },
            Heading = heading
        }.ToByteArray();

        using var ms = new MemoryStream(96);
        using (var cos = new CodedOutputStream(ms, leaveOpen: true))
        {
            cos.WriteTag(2, WireFormat.WireType.Varint);
            cos.WriteInt32(1);
            cos.WriteTag(4, WireFormat.WireType.LengthDelimited);
            cos.WriteBytes(ByteString.CopyFrom(velBytes));
            cos.WriteTag(5, WireFormat.WireType.LengthDelimited);
            cos.WriteBytes(ByteString.CopyFrom(transformBytes));
            cos.WriteTag(6, WireFormat.WireType.Varint);
            cos.WriteUInt32(morphId);
            cos.WriteTag(8, WireFormat.WireType.LengthDelimited);
            cos.WriteBytes(ByteString.CopyFrom(RetailGlidePhysicsBlock));
        }
        return ms.ToArray();
    }

    private static byte[] BuildGlideEndPayload(ulong entityId)
    {
        using var ms = new MemoryStream(12);
        using (var cos = new CodedOutputStream(ms, leaveOpen: true))
        {
            cos.WriteTag(1, WireFormat.WireType.Varint);
            cos.WriteUInt64(entityId);
        }
        return ms.ToArray();
    }

    private static bool TryParsePlaintextMovePos(ReadOnlySpan<byte> payload, out float x, out float y, out float z, out uint heading)
    {
        x = y = z = 0.0f;
        heading = 0u;
        try
        {
            var cis = new CodedInputStream(payload.ToArray());
            uint tag;
            while ((tag = cis.ReadTag()) != 0)
            {
                int fn = WireFormat.GetTagFieldNumber(tag);
                if (fn is 1 or 2 or 5 && WireFormat.GetTagWireType(tag) == WireFormat.WireType.LengthDelimited)
                {
                    WorldTransform tf = WorldTransform.Parser.ParseFrom(cis.ReadBytes());
                    if (tf.Position is not null &&
                        float.IsFinite(tf.Position.X) && float.IsFinite(tf.Position.Y) && float.IsFinite(tf.Position.Z) &&
                        (MathF.Abs(tf.Position.X) > 100.0f || MathF.Abs(tf.Position.Y) > 100.0f))
                    {
                        x = tf.Position.X;
                        y = tf.Position.Y;
                        z = tf.Position.Z;
                        heading = tf.Heading;
                        return true;
                    }
                }
                else
                {
                    cis.SkipLastField();
                }
            }
        }
        catch
        {
            // Encrypted C2S payload — ignore cleanly.
        }

        return false;
    }

    private bool HandlePropInteractComplete(
        WorldSessionState session,
        ChannelWriter<RawPacketFrame> outboundWriter)
    {
        if (session.ZoneId != TutorialZoneId)
        {
            ulong targetPropId = session.CurrentTargetEntityId > 1 ? session.CurrentTargetEntityId : 0UL;
            RawPacketFrame[] owBatch =
            [
                new RawPacketFrame(
                    WorldOpcodes.ZonePropInteract3S2C,
                    new ZonePropInteractReply
                    {
                        PropEntityId = targetPropId,
                        Detail5 = new ZonePropInteractDetail { ItemOrActionId = 18000008u }
                    }.ToByteArray()),
                new RawPacketFrame(
                    WorldOpcodes.ZoneActiveSkillBarNotifyS2C,
                    BuildActiveSkillBar(session, unlockAll: true).ToByteArray()),
                new RawPacketFrame(
                    WorldOpcodes.ZoneInputControlNotifyS2C,
                    new ZoneInputControlNotify { UnknownField2 = 1 }.ToByteArray())
            ];
            outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.Lz4BatchS2C, Lz4BlockCodec.EncodeBatchedFrames(owBatch)));
            logger.LogInformation(
                "World [C2S] Open-World PropInteract3 (0x{Opcode:X8}) -> ack Target={Target} + unlocked controls on session {SessionId}.",
                WorldOpcodes.ZonePropInteract3C2S,
                targetPropId,
                session.SessionId);
            return true;
        }

        const ulong ForgePropEntityId = 26279418UL;
        WorldObjectRecord? propRecord = gameDataRepository is not null &&
            gameDataRepository.WorldObjects.TryGetValue(ForgePropEntityId, out WorldObjectRecord? foundProp)
            ? foundProp
            : null;
        // Verified in 231357.pcapng [2767..2783]: acknowledge forge prop 26279418, emit CD_Tutorial_Map_001 prompt,
        // refresh active skill bar, unlock input control, and despawn the interacted prop cleanly.
        RawPacketFrame[] batch =
        [
            new RawPacketFrame(
                WorldOpcodes.ZonePropInteract3S2C,
                new ZonePropInteractReply
                {
                    PropEntityId = ForgePropEntityId,
                    Detail5 = new ZonePropInteractDetail { ItemOrActionId = 18000008u }
                }.ToByteArray()),
            new RawPacketFrame(
                WorldOpcodes.ZoneCodexPromptTriggerS2C,
                new ZoneCodexDialogNotify { CodexId = "CD_Tutorial_Map_001" }.ToByteArray()),
            new RawPacketFrame(
                WorldOpcodes.ZoneActiveSkillBarNotifyS2C,
                BuildActiveSkillBar(session, unlockAll: true).ToByteArray()),
            new RawPacketFrame(
                WorldOpcodes.ZoneInputControlNotifyS2C,
                new ZoneInputControlNotify { UnknownField2 = 1 }.ToByteArray()),
            new RawPacketFrame(
                WorldOpcodes.ZonePropDespawnPrepareS2C,
                new ZonePropDespawnPrepareNotify { PropEntityId = ForgePropEntityId }.ToByteArray()),
            new RawPacketFrame(
                WorldOpcodes.ZonePropDespawnNotifyS2C,
                new ZonePropDespawnNotify { PropEntityId = ForgePropEntityId, Reason = 1 }.ToByteArray())
        ];
        outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.Lz4BatchS2C, Lz4BlockCodec.EncodeBatchedFrames(batch)));
        logger.LogInformation(
            "World [C2S] PropInteract3 (0x{Opcode:X8}) -> despawned prop {PropId} (CatalogCategory={Category}) + unlocked controls on session {SessionId}.",
            WorldOpcodes.ZonePropInteract3C2S,
            ForgePropEntityId,
            propRecord?.Category ?? "fallback",
            session.SessionId);
        return true;
    }

    private bool HandleGrappleCast(
        WorldSessionState session,
        ChannelWriter<RawPacketFrame> outboundWriter)
    {
        float x;
        float y;
        float z;
        uint heading;
        int castSeq;
        int actionSlot;
        ulong targetId;
        uint chargeSkillHash = 1929163952u;
        float chargeRangeCm = 2172.0f;
        lock (session.SyncRoot)
        {
            x = session.HasPlaintextPosition ? session.X : session.AnchorX;
            y = session.HasPlaintextPosition ? session.Y : session.AnchorY;
            z = session.HasPlaintextPosition ? session.Z : session.AnchorZ;
            if (x == 0f && y == 0f && z == 0f)
            {
                (x, y, z) = ResolveSafeSpawn(session.ZoneId);
            }

            heading = session.Heading;
            castSeq = session.CastSequence += 6;
            actionSlot = session.ActionSlotSequence += 2;
            targetId = session.CurrentTargetEntityId > 1 ? session.CurrentTargetEntityId : 1UL;
            session.DashGraceUntilUtc = DateTimeOffset.UtcNow.AddSeconds(3);

            if (session.ZoneId != TutorialZoneId)
            {
                string equipped = _equipmentHandler.ResolveEquippedWeaponCategory(session, session.ActiveWeaponSlot);
                if (!equipped.Equals("Longbow", StringComparison.OrdinalIgnoreCase))
                {
                    (_, List<uint> buttons, _) = _equipmentHandler.ResolveWeaponHotbarFromCatalog(equipped);
                    if (buttons.Count > 0)
                    {
                        chargeSkillHash = buttons[0];
                        DamageType dmgType = CombatDamageCalculator.InferDamageType(equipped, session.ActiveWeaponSlot);
                        chargeRangeCm = dmgType == DamageType.Melee ? 350.0f : 1450.0f;
                    }
                }
            }

            // Verified 231357.pcapng [1287..1292]: 0x12344443 -> 0x12344444 starts a charged skill cast;
            // save its exact SkillHash + CastSequence + ActionSlot3 so the release 0x12344473 emits matching 0x12344474.
            session.PendingChargeSkillHash = chargeSkillHash;
            session.PendingChargeSequence = castSeq;
            session.PendingChargeActionSlot3 = actionSlot;
            session.PendingChargeStartedUtc = DateTimeOffset.UtcNow;
        }

        // Verified 62B 0x12344444 payload from 231357.pcapng [1288].
        var ack = new ZoneSkillChargeAck
        {
            CasterEntityId = session.EntityId,
            SkillHash = chargeSkillHash,
            CastSequence = castSeq,
            ActionSlot3 = actionSlot,
            Heading = heading,
            TargetEntityId = targetId,
            RangeCm = chargeRangeCm,
            Transform = new WorldTransform
            {
                Position = new WorldVector3 { X = x, Y = y, Z = z },
                Heading = heading
            },
            TimerA = 4860,
            TimerB = 2430,
            TimerC = 1350
        };
        outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.ZoneGrappleCastAckS2C, ack.ToByteArray()));
        logger.LogDebug(
            "World [C2S] GrappleCast (0x{Opcode:X8}) -> [S2C] 0x{Ack:X8} (Seq={Seq}) on session {SessionId}.",
            WorldOpcodes.ZoneGrappleCastC2S,
            WorldOpcodes.ZoneGrappleCastAckS2C,
            castSeq,
            session.SessionId);
        return true;
    }

    private bool HandleEntityWarpRequest(
        WorldSessionState session,
        ReadOnlyMemory<byte> payload,
        ChannelWriter<RawPacketFrame> outboundWriter)
    {
        float x;
        float y;
        float z;
        uint heading;
        TeleportTemplateRecord? matchedWaypoint = null;

        // Decode optional target TeleportId or WorldVector3 from 0x12347A30 so World Map (M) Waypoint fast-travel
        // warps directly to the requested teleports.json Waypoint and streams the arrival hub immediately.
        if (session.ZoneId == OpenWorldZoneId && payload.Length > 0 && gameDataRepository is not null)
        {
            TryDecodeWaypointWarpRequest(payload.Span, gameDataRepository, out matchedWaypoint);
        }

        List<RawPacketFrame>? openWorldBatch = null;
        lock (session.SyncRoot)
        {
            // Verified in 231357.pcapng [2356]->[2359]: grapple/traversal warp in Tutorial Zone 20202 lands on the
            // Courtyard Boss arena (-861240.06, 652510.94, -51142.94) and updates authoritative position cleanly.
            if (session.ZoneId == TutorialZoneId && session.TutorialStage >= 3)
            {
                x = -861240.0625f;
                y = 652510.9375f;
                z = -51142.9375f;
                heading = 16558u;
            }
            else if (matchedWaypoint is not null)
            {
                x = matchedWaypoint.PosX;
                y = matchedWaypoint.PosY;
                z = matchedWaypoint.PosZ;
                heading = session.Heading;
                if (LibertyCore.World.OpenWorld.MapExplorationCatalog.Instance.TryFindRegionForTeleportKey(matchedWaypoint.NameKey, out var fogRegion) &&
                    fogRegion is not null)
                {
                    session.DiscoveredFogUids.Add(fogRegion.Uid);
                }

                session.CurrentTargetEntityId = 0;
                session.PendingPlayerHits.Clear();
                session.PendingCastEndAtUtc = null;
                session.ActionLockUntilUtc = DateTimeOffset.MinValue;
                session.InCombatStance = false;
                session.HasPlaintextPosition = true;
            }
            else
            {
                // ESC -> Escape / Unstuck warp: in Open World (20212), resolve nearest town/field waypoint
                // (e.g. LA_CastlerTown) before falling back to zones.json safe point.
                float curX = session.HasPlaintextPosition ? session.X : session.AnchorX;
                float curY = session.HasPlaintextPosition ? session.Y : session.AnchorY;
                (float fbX, float fbY, float fbZ) = ResolveSafeSpawn(session.ZoneId);
                if (session.ZoneId == OpenWorldZoneId &&
                    LibertyCore.World.OpenWorld.OpenWorldRpgService.TryResolveNearestSafeWaypoint(
                        gameDataRepository, curX, curY, fbX, fbY, fbZ, out TeleportTemplateRecord? nearestWp) &&
                    nearestWp is not null)
                {
                    x = nearestWp.PosX;
                    y = nearestWp.PosY;
                    z = nearestWp.PosZ;
                    heading = session.Heading;
                }
                else
                {
                    (x, y, z) = (fbX, fbY, fbZ);
                    heading = gameDataRepository is not null &&
                              gameDataRepository.Zones.TryGetValue((int)session.ZoneId, out ZoneTemplateRecord? safeZone)
                        ? unchecked((uint)Math.Max(0, safeZone.Yaw))
                        : session.Heading;
                }
                session.CurrentTargetEntityId = 0;
                session.PendingPlayerHits.Clear();
                session.PendingCastEndAtUtc = null;
                session.ActionLockUntilUtc = DateTimeOffset.MinValue;
                session.InCombatStance = false;
            }

            session.X = x;
            session.Y = y;
            session.Z = z;
            session.AnchorX = x;
            session.AnchorY = y;
            session.AnchorZ = z;
            session.Heading = heading;
            session.DashGraceUntilUtc = DateTimeOffset.UtcNow.AddSeconds(3);
            session.EncryptedMoveCreditCm = 0.0f;
            session.EncryptedStepsWithoutCast = 0;

            if (session.ZoneId == OpenWorldZoneId)
            {
                openWorldBatch =
                [
                    new RawPacketFrame(
                        WorldOpcodes.ZoneEntityWarpNotifyS2C,
                        new ZoneEntityWarpNotify
                        {
                            EntityId = session.EntityId,
                            Transform = new WorldTransform
                            {
                                Position = new WorldVector3 { X = x, Y = y, Z = z },
                                Heading = heading
                            }
                        }.ToByteArray()),
                    new RawPacketFrame(
                        WorldOpcodes.ZoneEscapeWarpNotifyS2C,
                        new ZoneEscapeWarpNotify
                        {
                            Destination = new WorldVector3 { X = x, Y = y, Z = z },
                            ZoneGuid = x > -350_000.0f ? 428258386839383689UL : 242411974899286249UL,
                            SubZoneGuid = x > -350_000.0f ? 428258386839383689UL : 242411974899286249UL,
                            Reason = x > -350_000.0f ? 11u : 13u,
                            Flag7 = 1u
                        }.ToByteArray()),
                    new RawPacketFrame(WorldOpcodes.ZoneEscapeTeleportTriggerS2C, ReadOnlyMemory<byte>.Empty)
                ];
                TryStreamNearbyOpenWorldHubsLocked(session, gameDataRepository, openWorldBatch);
            }
        }

        if (openWorldBatch is not null)
        {
            outboundWriter.TryWrite(new RawPacketFrame(
                WorldOpcodes.Lz4BatchS2C,
                Lz4BlockCodec.EncodeBatchedFrames(openWorldBatch.ToArray())));
            return true;
        }

        outboundWriter.TryWrite(new RawPacketFrame(
            WorldOpcodes.ZoneEntityWarpNotifyS2C,
            new ZoneEntityWarpNotify
            {
                EntityId = session.EntityId,
                Transform = new WorldTransform
                {
                    Position = new WorldVector3 { X = x, Y = y, Z = z },
                    Heading = heading
                }
            }.ToByteArray()));
        return true;
    }

    private static bool TryDecodeWaypointWarpRequest(
        ReadOnlySpan<byte> payload,
        IGameDataRepository gameDataRepository,
        out TeleportTemplateRecord? waypoint)
    {
        waypoint = null;
        if (payload.IsEmpty || gameDataRepository.Teleports.Count == 0)
        {
            return false;
        }

        try
        {
            var reader = new CodedInputStream(payload.ToArray());
            uint tag;
            while ((tag = reader.ReadTag()) != 0)
            {
                int field = WireFormat.GetTagFieldNumber(tag);
                WireFormat.WireType wire = WireFormat.GetTagWireType(tag);
                if (wire == WireFormat.WireType.Varint && field is 1 or 2 or 3)
                {
                    int candidateId = unchecked((int)reader.ReadUInt64());
                    if (gameDataRepository.Teleports.TryGetValue(candidateId, out TeleportTemplateRecord? direct) &&
                        direct.MapId == 10000 && (direct.PosX != 0f || direct.PosY != 0f))
                    {
                        waypoint = direct;
                        return true;
                    }

                    int unzigzag = candidateId >> 1;
                    if (gameDataRepository.Teleports.TryGetValue(unzigzag, out TeleportTemplateRecord? zig) &&
                        zig.MapId == 10000 && (zig.PosX != 0f || zig.PosY != 0f))
                    {
                        waypoint = zig;
                        return true;
                    }
                }
                else
                {
                    reader.SkipLastField();
                }
            }
        }
        catch
        {
            return false;
        }

        return false;
    }


    private bool HandleMoveSync(
        WorldSessionState session,
        ReadOnlyMemory<byte> payload,
        ChannelWriter<RawPacketFrame> outboundWriter)
    {
        _ = outboundWriter;

        // Do NOT echo authoritative ZoneMoveSyncS2C back to the owning client on normal movement updates
        // so UE4 CharacterMovementComponent local prediction remains smooth without rubber-banding.
        if (TryParseProto(payload.Span, ZoneMoveSyncBroadcast.Parser, out ZoneMoveSyncBroadcast? decoded) &&
            decoded.State?.Position is { } pos)
        {
            lock (session.SyncRoot)
            {
                session.HasPlaintextPosition = true;
                session.X = pos.X;
                session.Y = pos.Y;
                session.Z = pos.Z;
                session.AnchorX = pos.X;
                session.AnchorY = pos.Y;
                session.AnchorZ = pos.Z;
                session.Heading = decoded.State.Heading;
                session.LastMovePacketUtc = DateTimeOffset.UtcNow;
            }
        }
        else
        {
            lock (session.SyncRoot)
            {
                DateTimeOffset now = DateTimeOffset.UtcNow;
                double dtSec = session.LastMovePacketUtc == DateTimeOffset.MinValue
                    ? 0.5
                    : Math.Clamp((now - session.LastMovePacketUtc).TotalSeconds, 0.05, 1.2);
                float moveCreditStep = MathF.Max(280.0f, (float)(dtSec * (session.IsMorphed ? 1050.0 : 680.0)));
                session.EncryptedMoveCreditCm = MathF.Min(15000.0f, session.EncryptedMoveCreditCm + moveCreditStep);
                session.EncryptedStepsWithoutCast++;
                session.LastMovePacketUtc = now;

                bool hasNearbyThreat = session.SpawnedNpcs.Values.Any(n =>
                    n.IsHostile &&
                    n.CurrentHp > 0 &&
                    n.IsAggroed &&
                    (((n.X - session.AnchorX) * (n.X - session.AnchorX)) + ((n.Y - session.AnchorY) * (n.Y - session.AnchorY))) <= 1650.0f * 1650.0f);

                if (hasNearbyThreat)
                {
                    if (session.EncryptedStepsWithoutCast >= 1)
                    {
                        AdvanceAnchorAwayFromAggroedNpc(session, _floorGrid);
                    }
                }
                else
                {
                    AdvanceAnchorAlongExploration(session, _floorGrid);
                }

                // Encrypted move sync means the client is moving: stop treating the spawn/teleport snapshot
                // (session.X/Y/Z) as the live position or casts snap the player back there.
                session.HasPlaintextPosition = false;
                session.X = session.AnchorX;
                session.Y = session.AnchorY;
                session.Z = session.AnchorZ;
            }

            logger.LogDebug(
                "World [C2S] MoveSync (0x{Opcode:X8}, encrypted {Len}B) tracked silently on session {SessionId}.",
                WorldOpcodes.ZoneMoveSyncC2S,
                payload.Length,
                session.SessionId);
        }

        return true;
    }

    private bool HandleEntityStop(
        WorldSessionState session,
        ReadOnlyMemory<byte> payload,
        ChannelWriter<RawPacketFrame> outboundWriter)
    {
        _ = outboundWriter;

        if (TryParseProto(payload.Span, ZoneEntityStopBroadcast.Parser, out ZoneEntityStopBroadcast? decoded) &&
            decoded.Transform?.Position is { } pos)
        {
            lock (session.SyncRoot)
            {
                session.HasPlaintextPosition = true;
                session.X = pos.X;
                session.Y = pos.Y;
                session.Z = pos.Z;
                session.AnchorX = pos.X;
                session.AnchorY = pos.Y;
                session.AnchorZ = pos.Z;
                session.Heading = decoded.Transform.Heading;
                session.MoveSequence++;
            }
        }
        else
        {
            lock (session.SyncRoot)
            {
                session.HasPlaintextPosition = false;
                session.EncryptedMoveCreditCm = MathF.Min(15000.0f, session.EncryptedMoveCreditCm + 250.0f);
                session.LastMovePacketUtc = DateTimeOffset.UtcNow;
                if (session.TutorialStage >= 1)
                {
                    AdvanceAnchorAlongExploration(session, _floorGrid);
                }

                session.X = session.AnchorX;
                session.Y = session.AnchorY;
                session.Z = session.AnchorZ;
            }

            logger.LogDebug(
                "World [C2S] EntityStop (0x{Opcode:X8}, encrypted {Len}B) acknowledged silently on session {SessionId}.",
                WorldOpcodes.ZoneEntityStopC2S,
                payload.Length,
                session.SessionId);
        }

        return true;
    }

    private bool HandleSplineMove(
        WorldSessionState session,
        ReadOnlyMemory<byte> payload,
        ChannelWriter<RawPacketFrame> outboundWriter)
    {
        _ = outboundWriter;

        if (TryParseProto(payload.Span, ZoneSplineMoveBroadcast.Parser, out ZoneSplineMoveBroadcast? decoded) &&
            decoded.Samples.Count > 0)
        {
            ZoneSplineSample last = decoded.Samples[^1];
            if (last.Position is not null)
            {
                lock (session.SyncRoot)
                {
                    session.HasPlaintextPosition = true;
                    session.X = last.Position.X;
                    session.Y = last.Position.Y;
                    session.Z = last.Position.Z;
                    session.AnchorX = last.Position.X;
                    session.AnchorY = last.Position.Y;
                    session.AnchorZ = last.Position.Z;
                    session.Heading = last.Heading;
                }
            }
        }
        else
        {
            lock (session.SyncRoot)
            {
                session.HasPlaintextPosition = false;
                session.EncryptedMoveCreditCm = MathF.Min(15000.0f, session.EncryptedMoveCreditCm + 600.0f);
                session.EncryptedStepsWithoutCast++;
                session.LastMovePacketUtc = DateTimeOffset.UtcNow;
                AdvanceAnchorAlongExploration(session, _floorGrid);
                session.X = session.AnchorX;
                session.Y = session.AnchorY;
                session.Z = session.AnchorZ;
            }

            logger.LogDebug(
                "World [C2S] SplineMove (0x{Opcode:X8}, encrypted {Len}B) tracked silently on session {SessionId}.",
                WorldOpcodes.ZoneSplineMoveC2S,
                payload.Length,
                session.SessionId);
        }

        return true;
    }


    internal static void AdvanceCombatAnchorByMoveCredit(
        WorldSessionState session,
        NpcRuntimeState npc,
        int desiredRangeCm,
        FloorElevationGrid? floorGrid = null)
    {
        if (session.EncryptedMoveCreditCm <= 0.0f)
        {
            return;
        }

        float dx = npc.X - session.AnchorX;
        float dy = npc.Y - session.AnchorY;
        float dist = MathF.Sqrt((dx * dx) + (dy * dy));
        float targetStandOff = MathF.Max(180.0f, (desiredRangeCm > 0 ? desiredRangeCm : 320.0f) * 0.65f);
        if (dist <= targetStandOff)
        {
            return;
        }

        float needed = dist - targetStandOff;
        float move = MathF.Min(needed, session.EncryptedMoveCreditCm);
        if (move <= 1.0f || dist <= 1.0f)
        {
            return;
        }

        session.EncryptedMoveCreditCm -= move;
        if (floorGrid is not null &&
            floorGrid.TryStepAlongWalkableFloor(
                session.ZoneId,
                session.AnchorX,
                session.AnchorY,
                session.AnchorZ,
                npc.X,
                npc.Y,
                move,
                maxNodeDistCm: 320.0f,
                out float nx,
                out float ny,
                out float nz))
        {
            session.AnchorX = nx;
            session.AnchorY = ny;
            session.AnchorZ = nz;
        }
        else
        {
            float ratio = move / dist;
            session.AnchorX += dx * ratio;
            session.AnchorY += dy * ratio;
            session.AnchorZ = EstimateSafeAnchorZ(session, session.AnchorX, session.AnchorY, npc.HomeZ);
        }
    }

    internal static void AdvanceAnchorAlongExploration(WorldSessionState session, FloorElevationGrid? floorGrid = null)
    {
        if (session.EncryptedMoveCreditCm < 250.0f)
        {
            return;
        }

        NpcRuntimeState? nextEncounter = null;
        if (session.CurrentTargetEntityId > 0 &&
            session.SpawnedNpcs.TryGetValue(session.CurrentTargetEntityId, out NpcRuntimeState? selected) &&
            selected.IsHostile &&
            selected.CurrentHp > 0)
        {
            nextEncounter = selected;
        }
        else
        {
            nextEncounter = session.SpawnedNpcs.Values
                .Where(n => n.IsHostile && n.CurrentHp > 0 && !n.HasDiedOnce)
                .OrderBy(n => ((n.X - session.AnchorX) * (n.X - session.AnchorX)) + ((n.Y - session.AnchorY) * (n.Y - session.AnchorY)))
                .FirstOrDefault()
                ?? session.DeferredTutorialNpcs.Values
                    .Where(n => n.IsHostile && n.CurrentHp > 0 && !n.HasDiedOnce)
                    .OrderBy(n => ((n.X - session.AnchorX) * (n.X - session.AnchorX)) + ((n.Y - session.AnchorY) * (n.Y - session.AnchorY)))
                    .FirstOrDefault();
        }

        if (nextEncounter is null)
        {
            return;
        }

        float dx = nextEncounter.X - session.AnchorX;
        float dy = nextEncounter.Y - session.AnchorY;
        float dist2D = MathF.Sqrt((dx * dx) + (dy * dy));
        const float approachStopDist = 350.0f;
        const float maxOpenWorldPullDist = 10_000.0f;
        if (dist2D <= approachStopDist || (session.ZoneId != TutorialZoneId && dist2D > maxOpenWorldPullDist))
        {
            return;
        }

        float maxStep = session.IsMorphed ? 1150.0f : 900.0f;
        float step = MathF.Min(dist2D - approachStopDist, MathF.Min(session.EncryptedMoveCreditCm, maxStep));
        if (step <= 1.0f || dist2D <= 1.0f)
        {
            return;
        }

        session.EncryptedMoveCreditCm -= step;
        if (floorGrid is not null &&
            floorGrid.TryStepAlongWalkableFloor(
                session.ZoneId,
                session.AnchorX,
                session.AnchorY,
                session.AnchorZ,
                nextEncounter.X,
                nextEncounter.Y,
                step,
                maxNodeDistCm: 320.0f,
                out float nx,
                out float ny,
                out float nz))
        {
            session.AnchorX = nx;
            session.AnchorY = ny;
            session.AnchorZ = nz;
        }
        else
        {
            float ratio = step / dist2D;
            session.AnchorX += dx * ratio;
            session.AnchorY += dy * ratio;
            session.AnchorZ = EstimateSafeAnchorZ(session, session.AnchorX, session.AnchorY, nextEncounter.HomeZ);
        }
    }

    internal static void AdvanceAnchorAwayFromAggroedNpc(WorldSessionState session, FloorElevationGrid? floorGrid = null)
    {
        NpcRuntimeState? nearestThreat = session.SpawnedNpcs.Values
            .Where(n => n.IsHostile && n.CurrentHp > 0 && n.IsAggroed)
            .OrderBy(n => ((n.X - session.AnchorX) * (n.X - session.AnchorX)) + ((n.Y - session.AnchorY) * (n.Y - session.AnchorY)))
            .FirstOrDefault();
        if (nearestThreat is null)
        {
            return;
        }

        float dx = session.AnchorX - nearestThreat.X;
        float dy = session.AnchorY - nearestThreat.Y;
        float dist2D = MathF.Sqrt((dx * dx) + (dy * dy));
        if (dist2D > 1650.0f)
        {
            return;
        }

        float dirX;
        float dirY;
        if (dist2D > 5.0f)
        {
            dirX = dx / dist2D;
            dirY = dy / dist2D;
        }
        else
        {
            float homeDx = session.X - nearestThreat.X;
            float homeDy = session.Y - nearestThreat.Y;
            float homeLen = MathF.Sqrt((homeDx * homeDx) + (homeDy * homeDy));
            if (homeLen > 5.0f)
            {
                dirX = homeDx / homeLen;
                dirY = homeDy / homeLen;
            }
            else
            {
                dirX = 0.7071f;
                dirY = -0.7071f;
            }
        }

        float kiteStepCm = session.IsMorphed ? 380.0f : 260.0f;
        float rawNextX = session.AnchorX + (dirX * kiteStepCm);
        float rawNextY = session.AnchorY + (dirY * kiteStepCm);
        if (floorGrid is not null && floorGrid.HasCoverageNear(session.ZoneId, session.AnchorX, session.AnchorY))
        {
            if (floorGrid.TryClampDashPath(
                session.ZoneId,
                session.AnchorX,
                session.AnchorY,
                session.AnchorZ,
                rawNextX,
                rawNextY,
                150.0f,
                out float clampedX,
                out float clampedY,
                out float clampedZ))
            {
                session.AnchorX = clampedX;
                session.AnchorY = clampedY;
                session.AnchorZ = MathF.Max(clampedZ, MathF.Min(session.Z, nearestThreat.HomeZ) - 40.0f);
            }
            // If TryClampDashPath fails in a mapped zone, refuse to push session.Anchor off the cliff/navmesh
            // (previously pushed Anchor to (-855597, 629447) 12m behind Boss 1 spawn, causing Precision Dash to
            // teleport the player below the map).
        }
        else
        {
            session.AnchorX = rawNextX;
            session.AnchorY = rawNextY;
            session.AnchorZ = MathF.Max(
                EstimateSafeAnchorZ(session, session.AnchorX, session.AnchorY, nearestThreat.HomeZ),
                MathF.Min(session.Z, nearestThreat.HomeZ) - 40.0f);
        }

        float postDx = session.AnchorX - nearestThreat.X;
        float postDy = session.AnchorY - nearestThreat.Y;
        float postDist2D = MathF.Sqrt((postDx * postDx) + (postDy * postDy));
        if (postDist2D > 240.0f && nearestThreat.PendingHitAtUtc is not null)
        {
            nearestThreat.PendingHitAtUtc = null;
        }
    }

    private static float EstimateSafeAnchorZ(WorldSessionState session, float x, float y, float fallbackZ)
    {
        float bestDistSq = float.MaxValue;
        float bestZ = fallbackZ;
        foreach (NpcRuntimeState npc in session.SpawnedNpcs.Values)
        {
            float dx = npc.HomeX - x;
            float dy = npc.HomeY - y;
            float dSq = (dx * dx) + (dy * dy);
            if (dSq < bestDistSq)
            {
                bestDistSq = dSq;
                bestZ = npc.HomeZ;
            }
        }

        return bestZ;
    }

    internal static void AdvanceCombatAnchorTowardNpc(WorldSessionState session, NpcRuntimeState npc)
    {
        float dx = npc.X - session.AnchorX;
        float dy = npc.Y - session.AnchorY;
        float dist = MathF.Sqrt((dx * dx) + (dy * dy));
        if (dist <= 240.0f)
        {
            return;
        }

        if (dist > 1.0f)
        {
            float scale = (dist - 200.0f) / dist;
            session.AnchorX += dx * scale;
            session.AnchorY += dy * scale;
            session.AnchorZ = npc.Z;
        }
    }

    internal static uint ComputeWireHeading(float dx, float dy)
    {
        // Retail wire Heading (#2 in WorldTransform / #3 in ZoneMoveState) is a Protobuf sint32
        // (ZigZag-encoded uint16 angle in [0..65535] -> even wire values [0..131070]).
        // Odd wire values decode as negative angles in UE4, flipping NPCs 180 degrees backwards.
        double radians = Math.Atan2(dy, dx);
        double scaled16 = (radians * 32768.0) / Math.PI;
        int angle16 = ((int)Math.Round(scaled16) % 65536 + 65536) % 65536;
        return unchecked((uint)(angle16 << 1));
    }

    /// <summary>
    /// Handles [C2S] 0x12344434 (ESC -> Escape) by starting the 10.5s Escape cast/channel
    /// and scheduling the safe-point warp in <see cref="WorldSimulationEngine.StepPendingEscapeWarp"/>.
    /// Verified from captures/tcp_10000-11000-11003_live_20261213_121929.pcapng ([268..274]).
    /// </summary>
    private bool HandleEscapeRequest(
        WorldSessionState session,
        ChannelWriter<RawPacketFrame> outboundWriter)
    {
        (float destX, float destY, float destZ) = ResolveSafeSpawn(session.ZoneId);
        uint destHeading = 37864u;
        if (gameDataRepository is not null &&
            gameDataRepository.Zones.TryGetValue((int)session.ZoneId, out ZoneTemplateRecord? zoneRec) &&
            zoneRec.Yaw > 0)
        {
            destHeading = (uint)zoneRec.Yaw;
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        float casterX;
        float casterY;
        float casterZ;
        uint casterHeading;
        int castSeq;
        int stateSeq;
        lock (session.SyncRoot)
        {
            casterX = session.HasPlaintextPosition ? session.X : session.AnchorX;
            casterY = session.HasPlaintextPosition ? session.Y : session.AnchorY;
            casterZ = session.HasPlaintextPosition ? session.Z : session.AnchorZ;
            casterHeading = session.Heading;

            if (session.ZoneId == OpenWorldZoneId &&
                LibertyCore.World.OpenWorld.OpenWorldRpgService.TryResolveNearestSafeWaypoint(
                    gameDataRepository, casterX, casterY, destX, destY, destZ, out TeleportTemplateRecord? wp) &&
                wp is not null)
            {
                destX = wp.PosX;
                destY = wp.PosY;
                destZ = wp.PosZ;
            }

            castSeq = session.CastSequence += 2;
            stateSeq = session.ActorStateSequence += 2;

            session.PendingEscapeDestX = destX;
            session.PendingEscapeDestY = destY;
            session.PendingEscapeDestZ = destZ;
            session.PendingEscapeDestHeading = destHeading;
            session.EscapeCastStateSeq = stateSeq;
            session.PendingEscapeWarpAtUtc = now.AddMilliseconds(10500);
            session.PendingPlayerHits.Clear();
        }

        var timestamp = new GateTimestamp
        {
            Seconds = now.ToUnixTimeSeconds(),
            Nanos = (int)((now.Ticks % TimeSpan.TicksPerSecond) * 100)
        };

        var escapeCast = new ZoneEntityCombatStateNotify
        {
            EntityId = session.EntityId,
            Sequence = castSeq,
            StateHash = 1892850994u,
            TimerA = 21000,
            TimerB = 2000,
            Transform = new WorldTransform
            {
                Position = new WorldVector3 { X = casterX, Y = casterY, Z = casterZ },
                Heading = casterHeading
            },
            PositionOnly = new WorldTransform
            {
                Position = new WorldVector3 { X = casterX, Y = casterY, Z = casterZ }
            },
            OwnerOrFlag = 1UL,
            AliveFlag = 1,
            ServerTime = timestamp
        };

        var escapeCooldown = new ZoneTutorialFeatureUnlockNotify
        {
            Entries = { new ZoneFeatureUnlockEntry { FeatureId = 30, DurationMs = 1800000, RemainingMs = 1800000 } }
        };

        var castState = new ZoneActorStateNotify
        {
            StateHash = 1892989188u,
            EntityId = session.EntityId,
            SlotType = 50u,
            TargetEntityId = session.EntityId,
            StateFlagA = 1,
            StateFlagB = 1,
            LifeMode = 2,
            Transform = new WorldTransform
            {
                Position = new WorldVector3 { X = casterX, Y = casterY, Z = casterZ },
                Heading = casterHeading
            },
            Sequence = stateSeq,
            ActorFlags = 2
        };

        outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.ZoneEntityCombatStateNotifyS2C, escapeCast.ToByteArray()));
        outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.ZoneFeatureUnlockNotifyS2C, escapeCooldown.ToByteArray()));
        outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.ZoneEscapeAckS2C, ReadOnlyMemory<byte>.Empty));
        outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.ZoneActorStateNotifyS2C, castState.ToByteArray()));
        outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.ZoneInputControlNotifyS2C, ReadOnlyMemory<byte>.Empty));

        logger.LogInformation(
            "World [C2S] EscapeRequest (0x{Req:X8}) -> [S2C] 0x{Ack:X8} + 10.5s channel to SafePoint=({X:F1}, {Y:F1}, {Z:F1}) on session {SessionId}.",
            WorldOpcodes.ZoneEscapeRequestC2S,
            WorldOpcodes.ZoneEscapeAckS2C,
            destX,
            destY,
            destZ,
            session.SessionId);
        return true;
    }

    /// <summary>
    /// Handles [C2S] 0x12347A6D (Escape warp arrival ack) by confirming the safe-point position,
    /// unlocking player input, playing the arrival animation, and persisting the new position to PostgreSQL.
    /// Verified from captures/tcp_10000-11000-11003_live_20261213_121929.pcapng ([291..303]).
    /// </summary>
    private async ValueTask<bool> HandleEscapeWarpAckAsync(
        WorldSessionState session,
        ChannelWriter<RawPacketFrame> outboundWriter,
        CancellationToken cancellationToken)
    {
        float x;
        float y;
        float z;
        uint heading;
        int warpSeq;
        int castSeq;
        uint zoneId;
        ulong characterId;
        lock (session.SyncRoot)
        {
            x = session.X;
            y = session.Y;
            z = session.Z;
            heading = session.Heading;
            warpSeq = session.EscapeWarpStateSeq > 0 ? session.EscapeWarpStateSeq : 52;
            castSeq = session.CastSequence += 2;
            zoneId = session.ZoneId;
            characterId = session.CharacterId;
        }

        if (characterId > 0)
        {
            await characterRepository
                .UpdateCharacterPositionAsync(characterId, (int)zoneId, x, y, z, cancellationToken)
                .ConfigureAwait(false);
        }

        if (zoneId == OpenWorldZoneId)
        {
            await EnsureOpenWorldHubPopulatedAsync(session, outboundWriter, cancellationToken).ConfigureAwait(false);
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        var timestamp = new GateTimestamp
        {
            Seconds = now.ToUnixTimeSeconds(),
            Nanos = (int)((now.Ticks % TimeSpan.TicksPerSecond) * 100)
        };

        var posConfirm = new ZoneEscapePositionConfirm
        {
            PositionWrapper = new ZoneEscapePositionWrapper
            {
                Position = new WorldVector3 { X = x, Y = y, Z = z },
                Heading = heading
            }
        };

        var clearWarpState = new ZoneActorStateRemoveNotify
        {
            StateHash = 1804019852u,
            EntityId = session.EntityId,
            SlotType = 52u,
            TargetEntityId = session.EntityId,
            Sequence = warpSeq,
            Flag6 = 1
        };

        var arrivalAnim = new ZoneEntityCombatStateNotify
        {
            EntityId = session.EntityId,
            Sequence = castSeq,
            StateHash = 1893596776u,
            TimerA = 4000,
            TimerB = 2000,
            Transform = new WorldTransform
            {
                Position = new WorldVector3 { X = x, Y = y, Z = z },
                Heading = heading
            },
            PositionOnly = new WorldTransform
            {
                Position = new WorldVector3 { X = x, Y = y, Z = z }
            },
            OwnerOrFlag = 1UL,
            AliveFlag = 1,
            ServerTime = timestamp
        };

        RawPacketFrame[] batch =
        [
            new RawPacketFrame(WorldOpcodes.ZoneEscapePositionConfirmS2C, posConfirm.ToByteArray()),
            new RawPacketFrame(WorldOpcodes.ZoneActorStateRemoveNotifyS2C, clearWarpState.ToByteArray()),
            new RawPacketFrame(WorldOpcodes.ZoneInputControlNotifyS2C, new ZoneInputControlNotify { UnknownField2 = 1 }.ToByteArray()),
            new RawPacketFrame(WorldOpcodes.ZoneEntityCombatStateNotifyS2C, arrivalAnim.ToByteArray())
        ];
        outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.Lz4BatchS2C, Lz4BlockCodec.EncodeBatchedFrames(batch)));

        logger.LogInformation(
            "World [C2S] EscapeWarpAck (0x{Req:X8}) -> [S2C] 0x{Confirm:X8} + InputUnlock at ({X:F1}, {Y:F1}, {Z:F1}) on session {SessionId}.",
            WorldOpcodes.ZoneEscapeWarpAckC2S,
            WorldOpcodes.ZoneEscapePositionConfirmS2C,
            x,
            y,
            z,
            session.SessionId);
        return true;
    }

    /// <summary>
    /// Handles [C2S] 0x1234686D (Skills Menu 'K' query/sync) with [S2C] 0x1234686E.
    /// Verified from captures/tcp_10000-11000-11003_live_20261213_121929.pcapng ([322..323]).
    /// </summary>
    private bool HandleSkillMenuSync(
        WorldSessionState session,
        ReadOnlyMemory<byte> payload,
        ChannelWriter<RawPacketFrame> outboundWriter)
    {
        byte[] syncBytes = session.ZoneId == OpenWorldZoneId
            ? new byte[] { 0xA6, 0x01 }
            : new byte[] { 0xA2, 0x01 };

        var response = new ZoneSkillMenuSyncResponse
        {
            SyncState = ByteString.CopyFrom(syncBytes)
        };
        outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.ZoneSkillMenuSyncResponseS2C, response.ToByteArray()));

        logger.LogInformation(
            "World [C2S] SkillMenuSync (0x{Req:X8}, {Len}B) -> [S2C] 0x{Res:X8} ({StateHex}) on session {SessionId}.",
            WorldOpcodes.ZoneSkillMenuSyncRequestC2S,
            payload.Length,
            WorldOpcodes.ZoneSkillMenuSyncResponseS2C,
            Convert.ToHexString(syncBytes),
            session.SessionId);
        return true;
    }

    /// <summary>
    /// Handles [C2S] 0x12347F60 (ESC -> Return to Character Selection) by persisting character state,
    /// sending [S2C] 0x12347F61 ack + entity despawn cleanup + [S2C] 0x12347F64 reconnect ticket so the
    /// client seamlessly transitions back to Gate (:10000) Character Select.
    /// Verified from captures/tcp_10000-11000-11003_live_20261213_121929.pcapng ([332..360]).
    /// </summary>
    private async ValueTask<bool> HandleReturnToCharSelectAsync(
        WorldSessionState session,
        ChannelWriter<RawPacketFrame> outboundWriter,
        CancellationToken cancellationToken)
    {
        ulong characterId;
        uint zoneId;
        float x;
        float y;
        float z;
        int curHp;
        int maxHp;
        int curMp;
        int maxMp;
        int level;
        long experience;
        List<CharacterInventoryEntity> dirtyItems = [];
        List<ulong> spawnedEntityIds;
        lock (session.SyncRoot)
        {
            characterId = session.CharacterId;
            zoneId = session.ZoneId;
            x = session.HasPlaintextPosition ? session.X : session.AnchorX;
            y = session.HasPlaintextPosition ? session.Y : session.AnchorY;
            z = session.HasPlaintextPosition ? session.Z : session.AnchorZ;
            curHp = session.CurrentHp;
            maxHp = session.MaxHp;
            curMp = session.CurrentMp;
            maxMp = session.MaxMp;
            level = session.Level;
            experience = session.Experience;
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
            session.PendingEscapeWarpAtUtc = null;
            session.PendingPlayerHits.Clear();
            spawnedEntityIds = session.SpawnedNpcs.Keys.ToList();
        }

        if (characterId > 0)
        {
            await characterRepository
                .UpdateCharacterPositionAsync(characterId, (int)zoneId, x, y, z, cancellationToken)
                .ConfigureAwait(false);
            await characterRepository
                .UpdateCharacterVitalsAsync(characterId, curHp, maxHp, curMp, maxMp, cancellationToken)
                .ConfigureAwait(false);
            await characterRepository
                .UpdateCharacterProgressionAsync(characterId, level, experience, cancellationToken)
                .ConfigureAwait(false);
            foreach (CharacterInventoryEntity inv in dirtyItems)
            {
                await characterRepository
                    .UpsertInventoryItemAsync(characterId, inv.BagSlot, inv.ItemTemplateId, inv.Quantity, inv.ItemGuid, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        string reconnectTicket = Guid.NewGuid().ToString("D").ToUpperInvariant();
        if (characterId > 0)
        {
            await characterRepository
                .SetTransferTicketAsync(characterId, reconnectTicket, cancellationToken)
                .ConfigureAwait(false);
        }

        outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.ZoneReturnToCharSelectAckS2C, ReadOnlyMemory<byte>.Empty));

        if (spawnedEntityIds.Count > 0)
        {
            var cleanupBatch = new List<RawPacketFrame>(spawnedEntityIds.Count);
            foreach (ulong entityId in spawnedEntityIds)
            {
                cleanupBatch.Add(new RawPacketFrame(
                    WorldOpcodes.ZonePropDespawnNotifyS2C,
                    new ZonePropDespawnNotify { PropEntityId = entityId, Reason = 1 }.ToByteArray()));
            }

            outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.Lz4BatchS2C, Lz4BlockCodec.EncodeBatchedFrames(cleanupBatch.ToArray())));
        }

        var returnNotify = new ZoneReturnToCharSelectNotify
        {
            Ticket = new GateWorldTransferTicket
            {
                TransferTicket = reconnectTicket,
                UnknownField2 = 10936
            }
        };
        outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.ZoneReturnToCharSelectNotifyS2C, returnNotify.ToByteArray()));

        logger.LogInformation(
            "World [C2S] ReturnToCharSelect (0x{Req:X8}) -> [S2C] 0x{Ack:X8} + 0x{Notify:X8} (Ticket={Ticket}, CharId={CharId}) on session {SessionId}.",
            WorldOpcodes.ZoneReturnToCharSelectRequestC2S,
            WorldOpcodes.ZoneReturnToCharSelectAckS2C,
            WorldOpcodes.ZoneReturnToCharSelectNotifyS2C,
            reconnectTicket,
            characterId,
            session.SessionId);
        return true;
    }
}
