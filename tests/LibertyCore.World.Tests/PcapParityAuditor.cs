using System.Threading.Channels;
using LibertyCore.Shared.Ipc;
using LibertyCore.Shared.Packets;
using LibertyCore.Shared.World;
using LibertyCore.World.Networking;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LibertyCore.World.Tests;

public sealed record PcapAuditSummary(
    int TotalCapturedFrames,
    int CapturedC2SCount,
    int UniqueC2SOpcodes,
    int CapturedS2CCount,
    int UniqueS2COpcodes,
    int EmittedS2CCount,
    int UniqueEmittedS2COpcodes,
    IReadOnlyList<uint> UnhandledC2SOpcodes,
    IReadOnlyList<string> MissingCriticalS2CMilestones);

/// <summary>
/// Replays every [C2S] frame from captures/tcp_10000-11000-11003_live_20261205_231357.pcapng
/// through WorldPacketRouter and cross-references emitted [S2C] packets against live retail behavior.
/// </summary>
public static class PcapParityAuditor
{
    private static readonly (string Name, uint Opcode)[] CriticalS2CMilestones =
    [
        ("KeyExchange (0x12347F6F)", WorldOpcodes.ZoneEnterKeyExchangeS2C),
        ("PlayerLogin (0x12347F79)", WorldOpcodes.ZonePlayerLoadResponseS2C),
        ("EquipmentLoadout (0x1234683A)", WorldOpcodes.ZoneEquipmentLoadoutNotifyS2C),
        ("SkillList (0x1234687A)", WorldOpcodes.ZoneSkillListNotifyS2C),
        ("ActiveSkillBar (0x12346878)", WorldOpcodes.ZoneActiveSkillBarNotifyS2C),
        ("MapEnter (0x12347A7D)", WorldOpcodes.ZoneMapEnterNotifyS2C),
        ("CutsceneStart (0x12346F9E)", WorldOpcodes.ZoneCutsceneStartNotifyS2C),
        ("CutsceneStop (0x12346F73)", WorldOpcodes.ZoneCutsceneStopNotifyS2C),
        // SkillCastStart is intentionally not required from this capture replay: after the SRP key exchange
        // the retail C2S cast payload (0x12344473) is RC4 stream-encrypted, so a router-only replay has no
        // session key and must not guess. Plaintext cast-start behavior is covered by protocol tests using
        // verified decoded payloads.
        ("WeaponSwapStats (0x12344437)", WorldOpcodes.ZoneWeaponSwapStatsS2C),
        ("GrappleChargeAck (0x12344444)", WorldOpcodes.ZoneGrappleCastAckS2C),
        ("DashMorphActivate (0x12344440)", WorldOpcodes.ZoneMorphActivateAckS2C),
        ("MorphVisualBroadcast (0x12346F36)", WorldOpcodes.ZoneMorphTransformNotifyS2C),
        ("CodexDialogPrompt (0x12346EED)", WorldOpcodes.ZoneCodexDialogNotifyS2C),
        ("PropInteractAck (0x12347179)", WorldOpcodes.ZonePropInteract1S2C),
        ("CharacterNameCheck (0x12347F77)", WorldOpcodes.ZoneNameCheckResponseS2C),
        ("CharacterNameConfirm (0x12347F69)", WorldOpcodes.ZoneNameConfirmResponseS2C)
    ];

    public static async Task<PcapAuditSummary> RunFullPcapReplayAsync(string pcapPath)
    {
        IReadOnlyList<CapturedWorldFrame> captured = PcapNgWorldStreamReader.ReadPort11000Frames(pcapPath);
        List<CapturedWorldFrame> c2sFrames = captured.Where(f => f.Direction == PacketDirection.C2S).ToList();
        List<CapturedWorldFrame> s2cFrames = captured.Where(f => f.Direction == PacketDirection.S2C).ToList();

        var charRepo = new InMemoryCharacterRepository();
        var gameData = new InMemoryGameDataRepository();
        var cmdChannel = new WorldCommandChannel();
        var unhandledLogger = new UnhandledOpcodeSpyLogger<WorldPacketRouter>();
        var router = new WorldPacketRouter(unhandledLogger, charRepo, cmdChannel, gameData);
        var session = new WorldSessionState(Guid.NewGuid(), 11000);
        var outbound = Channel.CreateUnbounded<RawPacketFrame>();

        var emittedRaw = new List<RawPacketFrame>(2048);

        foreach (CapturedWorldFrame frame in c2sFrames)
        {
            if (frame.Opcode == WorldOpcodes.ZoneWeaponSwapRequestC2S && session.TutorialStage < 2)
            {
                // Router-only replay does not run the 20Hz combat kill loop; mirror Stage 2 (45_Tutorial_FI_WeaponSwap_00)
                // unlock that precedes live [1247] C2S 0x12344436 in 231357.pcapng.
                session.TutorialStage = 2;
            }

            await router.HandleFrameAsync(
                session,
                new RawPacketFrame(frame.Opcode, frame.Payload),
                outbound.Writer,
                CancellationToken.None);

            while (outbound.Reader.TryRead(out RawPacketFrame outFrame))
            {
                emittedRaw.Add(outFrame);
            }
        }

        IReadOnlyList<RawPacketFrame> unpackedEmitted = PcapNgWorldStreamReader.UnpackOutboundFrames(emittedRaw);
        HashSet<uint> emittedOps = unpackedEmitted.Select(f => f.Opcode).ToHashSet();

        List<string> missingMilestones = CriticalS2CMilestones
            .Where(m => !emittedOps.Contains(m.Opcode))
            .Select(m => m.Name)
            .ToList();

        return new PcapAuditSummary(
            TotalCapturedFrames: captured.Count,
            CapturedC2SCount: c2sFrames.Count,
            UniqueC2SOpcodes: c2sFrames.Select(f => f.Opcode).Distinct().Count(),
            CapturedS2CCount: s2cFrames.Count,
            UniqueS2COpcodes: s2cFrames.Select(f => f.Opcode).Distinct().Count(),
            EmittedS2CCount: unpackedEmitted.Count,
            UniqueEmittedS2COpcodes: emittedOps.Count,
            UnhandledC2SOpcodes: unhandledLogger.UnhandledOpcodes.OrderBy(x => x).ToList(),
            MissingCriticalS2CMilestones: missingMilestones);
    }

    private sealed class UnhandledOpcodeSpyLogger<T> : ILogger<T>
    {
        public HashSet<uint> UnhandledOpcodes { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => NullLogger.Instance.BeginScope(state);
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            string msg = formatter(state, exception);
            if (msg.Contains("Unhandled [C2S]", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("Unknown World packet", StringComparison.OrdinalIgnoreCase))
            {
                int idx = msg.IndexOf("0x", StringComparison.OrdinalIgnoreCase);
                if (idx >= 0 && idx + 10 <= msg.Length &&
                    uint.TryParse(msg.AsSpan(idx + 2, 8), System.Globalization.NumberStyles.HexNumber, null, out uint op))
                {
                    UnhandledOpcodes.Add(op);
                }
            }
        }
    }
}
