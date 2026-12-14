using System.Threading.Channels;
using Google.Protobuf;
using LibertyCore.Shared.Packets;
using LibertyCore.Shared.Protocol;
using LibertyCore.Shared.World;
using Microsoft.Extensions.Logging;

namespace LibertyCore.World.Networking;

public sealed partial class WorldPacketRouter
{
    // Verified retail Kastleton Fountain prop & 2 interactive actions (captures/kastleton.pcapng [24947], [29845], [30739..31253]).
    public const ulong KastletonFountainEntityId = 60648UL;
    public static readonly (float X, float Y, float Z) KastletonFountainPos = (-454920.0f, 557000.0f, -47085.54f);

    public const uint FountainAction1ItemId = 1000027u;       // 0x0F425B (DB 84 3D) — 5.0s channel
    public const uint FountainAction1SkillHash = 1935621388u; // 8C D2 FD 9A 07
    public const uint FountainAction1Code = 2000054u;         // B6 89 7A
    public const int FountainAction1TimerA = 10000;
    public const int FountainAction1ChannelMs = 5000;

    public const uint FountainAction2ItemId = 1000028u;       // 0x0F425C (DC 84 3D) — 3.0s channel
    public const uint FountainAction2SkillHash = 1935293958u; // 86 DC ED 9A 07
    public const uint FountainAction2Code = 2000056u;         // B8 89 7A
    public const int FountainAction2TimerA = 6000;
    public const int FountainAction2ChannelMs = 3000;

    private static readonly byte[] KastletonFountainSpawnPayload = Convert.FromHexString(
        "088499BAD6B282CEB22610C1DDC69DE2838EA9201A180895A1C5910310BBF387B10418A3D79CD0022095EAFB940220E8D90328B0C4D606320408A09C013A0408A09C0142004A0208025A110A0F0D0021DEC81580FC07491D8AED37C76D0000AF437A1C464F535F546F67676C655F466F756E7461696E5F3030315F6B4F666680012E8A010408022001B00101C0010CD80101E80101F00101B80201");

    // Verified [29845]/[30940]: 0x12347179 advertising both Fountain interactive actions (1000028 + 1000027).
    private static readonly byte[] KastletonFountainPromptReadyPayload = Convert.FromHexString(
        "10E8D9032A0C08DC843D1086DCED9A071A002A0C08DB843D108CD2FD9A071A00");

    // Verified [30859]/[31156]: 0x12347179 while Fountain is active (kOn).
    private static readonly byte[] KastletonFountainPromptBusyPayload = Convert.FromHexString(
        "10E8D9031802");

    // Verified [30852]/[31149] & [30932]/[31253]: 0x12346F69 prop state flag updates for kOn and kOff.
    private static readonly byte[] KastletonFountainFlagsOnPayload = Convert.FromHexString(
        "08E8D903120A08022001280C38024002");
    private static readonly byte[] KastletonFountainFlagsOffPayload = Convert.FromHexString(
        "08E8D903120C080210012001280C38024002");

    // Verified [24956]/[27119]: 0x12346F69 emitted on Fountain spawn (marks prop interactable #2=1).
    private static readonly byte[] KastletonFountainSpawnFlagsPayload = Convert.FromHexString(
        "08E8D903120A080210012001280C3802");

    public static bool TryStreamKastletonFountainLocked(
        WorldSessionState session,
        List<RawPacketFrame> outboundBatch)
    {
        if (session.ZoneId != OpenWorldZoneId || session.KastletonFountainSpawned)
        {
            return false;
        }

        float px = session.HasPlaintextPosition ? session.X : session.AnchorX;
        float py = session.HasPlaintextPosition ? session.Y : session.AnchorY;
        float dx = px - KastletonFountainPos.X;
        float dy = py - KastletonFountainPos.Y;
        if (((dx * dx) + (dy * dy)) > 60_000.0f * 60_000.0f)
        {
            return false;
        }

        session.KastletonFountainSpawned = true;
        outboundBatch.Add(new RawPacketFrame(WorldOpcodes.ZonePropSpawnNotifyS2C, KastletonFountainSpawnPayload));
        outboundBatch.Add(new RawPacketFrame(WorldOpcodes.ZonePropStateFlagsNotifyS2C, KastletonFountainSpawnFlagsPayload));
        return true;
    }

    private static bool IsInteractingWithKastletonFountain(WorldSessionState session, bool allowEncryptedWalkFallback = false)
    {
        if (session.ZoneId != OpenWorldZoneId || !session.KastletonFountainSpawned)
        {
            return false;
        }

        if (session.CurrentTargetEntityId == KastletonFountainEntityId)
        {
            return true;
        }

        float px = session.HasPlaintextPosition ? session.X : session.AnchorX;
        float py = session.HasPlaintextPosition ? session.Y : session.AnchorY;
        float dx = px - KastletonFountainPos.X;
        float dy = py - KastletonFountainPos.Y;
        if (((dx * dx) + (dy * dy)) <= 2500.0f * 2500.0f)
        {
            return true;
        }

        return allowEncryptedWalkFallback && !session.HasPlaintextPosition && session.CurrentTargetEntityId == 0;
    }

    private bool HandleKastletonFountainInteract1(
        WorldSessionState session,
        ChannelWriter<RawPacketFrame> outboundWriter)
    {
        bool active;
        lock (session.SyncRoot)
        {
            active = session.KastletonFountainActive;
        }

        outboundWriter.TryWrite(new RawPacketFrame(
            WorldOpcodes.ZonePropInteract1S2C,
            active ? KastletonFountainPromptBusyPayload : KastletonFountainPromptReadyPayload));
        return true;
    }

    private bool HandleKastletonFountainInteract2(
        WorldSessionState session,
        ChannelWriter<RawPacketFrame> outboundWriter)
    {
        int seq;
        lock (session.SyncRoot)
        {
            seq = session.CastSequence += 2;
        }

        // Verified [30739]/[31002]: 0x1234717B (35B) carrying PropEntityId=60648, seq, and both actions (1000028 + 1000027) with explicit 1A 00 empty field #3.
        byte[] opt2 = Convert.FromHexString("08DC843D1086DCED9A071A00");
        byte[] opt1 = Convert.FromHexString("08DB843D108CD2FD9A071A00");
        using var ms = new MemoryStream(40);
        using (var cos = new CodedOutputStream(ms, leaveOpen: true))
        {
            cos.WriteTag(2, WireFormat.WireType.Varint);
            cos.WriteUInt64(KastletonFountainEntityId);
            cos.WriteTag(4, WireFormat.WireType.Varint);
            cos.WriteInt32(seq);
            cos.WriteTag(6, WireFormat.WireType.LengthDelimited);
            cos.WriteBytes(ByteString.CopyFrom(opt2));
            cos.WriteTag(6, WireFormat.WireType.LengthDelimited);
            cos.WriteBytes(ByteString.CopyFrom(opt1));
            cos.Flush();
        }

        outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.ZonePropInteract2S2C, ms.ToArray()));
        return true;
    }

    private bool HandleKastletonFountainInteract3(
        WorldSessionState session,
        ReadOnlyMemory<byte> payload,
        ChannelWriter<RawPacketFrame> outboundWriter)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        int actionIdx;
        int castSeq;
        int channelSeq;
        float px;
        float py;
        float pz;
        uint heading;

        lock (session.SyncRoot)
        {
            // Allow plaintext unit tests to specify action 1 or 2 via first byte (1 or 2);
            // during live encrypted C2S sessions alternate cleanly between the 2 Fountain actions.
            if (payload.Length == 1 && payload.Span[0] is 1 or 2)
            {
                actionIdx = payload.Span[0] - 1;
            }
            else
            {
                actionIdx = session.KastletonFountainNextActionIndex % 2;
                session.KastletonFountainNextActionIndex++;
            }

            castSeq = session.CastSequence += 2;
            channelSeq = session.KastletonFountainChannelSeq += 2;
            px = session.HasPlaintextPosition ? session.X : session.AnchorX;
            py = session.HasPlaintextPosition ? session.Y : session.AnchorY;
            pz = session.HasPlaintextPosition ? session.Z : session.AnchorZ;
            heading = ComputeWireHeading(KastletonFountainPos.X - px, KastletonFountainPos.Y - py);
            session.Heading = heading;
            session.CurrentTargetEntityId = KastletonFountainEntityId;

            bool isSecondAction = actionIdx == 1;
            session.KastletonFountainPendingActionCode = isSecondAction ? FountainAction2Code : FountainAction1Code;
            session.KastletonFountainPendingChannelSeq = channelSeq;
            session.KastletonFountainChannelCompleteAtUtc = now.AddMilliseconds(isSecondAction ? FountainAction2ChannelMs : FountainAction1ChannelMs);
        }

        bool useAction2 = actionIdx == 1;
        uint actionCode = useAction2 ? FountainAction2Code : FountainAction1Code;
        uint skillHash = useAction2 ? FountainAction2SkillHash : FountainAction1SkillHash;
        int timerA = useAction2 ? FountainAction2TimerA : FountainAction1TimerA;

        // 1. Verified [30769]/[31071]: 0x1234717D ack with ActionCode (2000054 or 2000056)
        byte[] ack717D = BuildFountainInteract3Ack(actionCode);

        // 2. Verified [30770]/[31072]: 0x12344474 player fountain interaction montage
        var castStart = new ZoneEntityCombatStateNotify
        {
            EntityId = session.EntityId,
            Sequence = castSeq,
            StateHash = skillHash,
            TimerA = timerA,
            TimerB = 2000,
            Transform = new WorldTransform
            {
                Position = new WorldVector3 { X = px, Y = py, Z = pz },
                Heading = heading
            },
            PositionOnly = new WorldTransform
            {
                Position = new WorldVector3 { X = KastletonFountainPos.X, Y = KastletonFountainPos.Y, Z = KastletonFountainPos.Z }
            },
            OwnerOrFlag = KastletonFountainEntityId
        };

        // 3. Verified [30771]/[31073]: 0x12344462 channel bar start
        byte[] channelStart = BuildFountainChannelStart(session.EntityId, timerA, channelSeq, actionCode);

        RawPacketFrame[] batch =
        [
            new RawPacketFrame(WorldOpcodes.ZonePropInteract3S2C, ack717D),
            new RawPacketFrame(WorldOpcodes.ZoneEntityCombatStateNotifyS2C, castStart.ToByteArray()),
            new RawPacketFrame(WorldOpcodes.ZonePropChannelStartS2C, channelStart)
        ];
        outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.Lz4BatchS2C, Lz4BlockCodec.EncodeBatchedFrames(batch)));

        logger.LogInformation(
            "World [Kastleton Fountain] Started Action {ActionNum} (ActionCode={ActionCode}, Skill=0x{Skill:X8}, TimerA={TimerA}ms) on session {SessionId}.",
            useAction2 ? 2 : 1,
            actionCode,
            skillHash,
            timerA,
            session.SessionId);
        return true;
    }

    public static void StepKastletonFountainLocked(
        WorldSessionState session,
        ChannelWriter<RawPacketFrame> outboundWriter,
        DateTimeOffset now)
    {
        if (session.ZoneId != OpenWorldZoneId || !session.KastletonFountainSpawned)
        {
            return;
        }

        if (session.KastletonFountainChannelCompleteAtUtc is { } completeAt && now >= completeAt)
        {
            session.KastletonFountainChannelCompleteAtUtc = null;
            session.KastletonFountainActive = true;
            session.KastletonFountainStateFlag += 2;
            session.KastletonFountainResetOffAtUtc = now.AddSeconds(3);

            uint actionCode = session.KastletonFountainPendingActionCode != 0u
                ? session.KastletonFountainPendingActionCode
                : FountainAction1Code;
            int channelSeq = session.KastletonFountainPendingChannelSeq > 0
                ? session.KastletonFountainPendingChannelSeq
                : session.KastletonFountainChannelSeq;

            // Verified [30847]/[30851]/[30852] & [31145]/[31146]/[31149]:
            // Emit 0x12344463 channel complete + 0x12346F7C (FOS_Toggle_Fountain_001_kOn) + 0x12346F69 flags.
            RawPacketFrame[] onBatch =
            [
                new RawPacketFrame(WorldOpcodes.ZonePropChannelCompleteS2C, BuildFountainChannelComplete(session.EntityId, channelSeq, actionCode)),
                new RawPacketFrame(
                    WorldOpcodes.ZonePropStateNotifyS2C,
                    new ZonePropStateNotify
                    {
                        PropEntityId = KastletonFountainEntityId,
                        StateName = "FOS_Toggle_Fountain_001_kOn",
                        StateFlag = session.KastletonFountainStateFlag
                    }.ToByteArray()),
                new RawPacketFrame(WorldOpcodes.ZonePropStateFlagsNotifyS2C, KastletonFountainFlagsOnPayload),
                new RawPacketFrame(WorldOpcodes.ZoneInputControlNotifyS2C, new ZoneInputControlNotify { UnknownField2 = 1 }.ToByteArray())
            ];
            outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.Lz4BatchS2C, Lz4BlockCodec.EncodeBatchedFrames(onBatch)));
        }

        if (session.KastletonFountainResetOffAtUtc is { } resetAt && now >= resetAt)
        {
            session.KastletonFountainResetOffAtUtc = null;
            session.KastletonFountainActive = false;
            session.KastletonFountainStateFlag += 2;

            // Verified [30931]/[30932] & [31252]/[31253]: reset Fountain to FOS_Toggle_Fountain_001_kOff.
            RawPacketFrame[] offBatch =
            [
                new RawPacketFrame(
                    WorldOpcodes.ZonePropStateNotifyS2C,
                    new ZonePropStateNotify
                    {
                        PropEntityId = KastletonFountainEntityId,
                        StateName = "FOS_Toggle_Fountain_001_kOff",
                        StateFlag = session.KastletonFountainStateFlag
                    }.ToByteArray()),
                new RawPacketFrame(WorldOpcodes.ZonePropStateFlagsNotifyS2C, KastletonFountainFlagsOffPayload)
            ];
            outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.Lz4BatchS2C, Lz4BlockCodec.EncodeBatchedFrames(offBatch)));
        }
    }

    private static byte[] BuildFountainInteract3Ack(uint actionCode)
    {
        using var ms = new MemoryStream(20);
        using (var cos = new CodedOutputStream(ms, leaveOpen: true))
        {
            cos.WriteTag(2, WireFormat.WireType.Varint);
            cos.WriteUInt64(KastletonFountainEntityId);
            byte[] detail = new ZonePropInteractDetail { ItemOrActionId = actionCode }.ToByteArray();
            cos.WriteTag(5, WireFormat.WireType.LengthDelimited);
            cos.WriteBytes(ByteString.CopyFrom(detail));
            cos.WriteTag(6, WireFormat.WireType.LengthDelimited);
            cos.WriteBytes(ByteString.Empty);
            cos.WriteTag(7, WireFormat.WireType.LengthDelimited);
            cos.WriteBytes(ByteString.Empty);
            cos.WriteTag(8, WireFormat.WireType.LengthDelimited);
            cos.WriteBytes(ByteString.Empty);
            cos.Flush();
        }

        return ms.ToArray();
    }

    private static byte[] BuildFountainChannelStart(ulong playerEntityId, int durationMs, int channelSeq, uint actionCode)
    {
        // Verified [30771]/[31073] 0x12344462 (36B):
        // #1 playerId, #2=1, #3=1, #4 durationMs, #5 durationMs, #6=1, #7 propId(60648), #8 channelSeq, #11 { #1 actionCode }, #12 varint(playerId)
        byte[] playerVarint = EncodeVarint(playerEntityId);
        byte[] actionMsg = new ZonePropInteractDetail { ItemOrActionId = actionCode }.ToByteArray();
        using var ms = new MemoryStream(48);
        using (var cos = new CodedOutputStream(ms, leaveOpen: true))
        {
            cos.WriteTag(1, WireFormat.WireType.Varint);
            cos.WriteUInt64(playerEntityId);
            cos.WriteTag(2, WireFormat.WireType.Varint);
            cos.WriteInt32(1);
            cos.WriteTag(3, WireFormat.WireType.Varint);
            cos.WriteInt32(1);
            cos.WriteTag(4, WireFormat.WireType.Varint);
            cos.WriteInt32(durationMs);
            cos.WriteTag(5, WireFormat.WireType.Varint);
            cos.WriteInt32(durationMs);
            cos.WriteTag(6, WireFormat.WireType.Varint);
            cos.WriteInt32(1);
            cos.WriteTag(7, WireFormat.WireType.Varint);
            cos.WriteUInt64(KastletonFountainEntityId);
            cos.WriteTag(8, WireFormat.WireType.Varint);
            cos.WriteInt32(channelSeq);
            cos.WriteTag(11, WireFormat.WireType.LengthDelimited);
            cos.WriteBytes(ByteString.CopyFrom(actionMsg));
            cos.WriteTag(12, WireFormat.WireType.LengthDelimited);
            cos.WriteBytes(ByteString.CopyFrom(playerVarint));
            cos.Flush();
        }

        return ms.ToArray();
    }

    private static byte[] BuildFountainChannelComplete(ulong playerEntityId, int channelSeq, uint actionCode)
    {
        // Verified [30847]/[31145] 0x12344463 (23B):
        // #1=1, #2=1, #4 propId(60648), #5 channelSeq, #10 { #1 actionCode }, #11 varint(playerId)
        byte[] playerVarint = EncodeVarint(playerEntityId);
        byte[] actionMsg = new ZonePropInteractDetail { ItemOrActionId = actionCode }.ToByteArray();
        using var ms = new MemoryStream(32);
        using (var cos = new CodedOutputStream(ms, leaveOpen: true))
        {
            cos.WriteTag(1, WireFormat.WireType.Varint);
            cos.WriteInt32(1);
            cos.WriteTag(2, WireFormat.WireType.Varint);
            cos.WriteInt32(1);
            cos.WriteTag(4, WireFormat.WireType.Varint);
            cos.WriteUInt64(KastletonFountainEntityId);
            cos.WriteTag(5, WireFormat.WireType.Varint);
            cos.WriteInt32(channelSeq);
            cos.WriteTag(10, WireFormat.WireType.LengthDelimited);
            cos.WriteBytes(ByteString.CopyFrom(actionMsg));
            cos.WriteTag(11, WireFormat.WireType.LengthDelimited);
            cos.WriteBytes(ByteString.CopyFrom(playerVarint));
            cos.Flush();
        }

        return ms.ToArray();
    }

    private static byte[] EncodeVarint(ulong value)
    {
        var buf = new List<byte>(10);
        while (value >= 0x80)
        {
            buf.Add((byte)((value & 0x7F) | 0x80));
            value >>= 7;
        }
        buf.Add((byte)value);
        return [.. buf];
    }
}
