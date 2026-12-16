using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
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


public readonly record struct OpenWorldHubDefinition(
    string HubName,
    (float X, float Y, float Z) Center,
    bool IsHostile,
    ulong EntityIdBase,
    (int NpcId, float OffsetX, float OffsetY)[] Spawns);

public sealed partial class WorldPacketRouter
{
    // Verified [31] & [140] in captures/kastleton.pcapng: all 26 open-world feature unlock IDs
    // sent before 0x12347A7D (MapEnter) and after 0x12346F78 (Appearance) to enable F-key interaction,
    // Waypoints, shops, storage, crafting, and open-world HUD menus.
    private static readonly int[] OpenWorldRetailFeatureUnlocks =
    [
        166, 160, 162, 170, 246, 244, 248, 250, 252, 118, 240, 242, 254,
        258, 256, 442, 168, 174, 172, 42, 176, 52, 440, 164, 12, 10
    ];

    public static readonly (float X, float Y, float Z) KastletonTownHubCenter = (-466434.72f, 569385.0f, -50012.0f);
    public static readonly (int NpcId, float OffsetX, float OffsetY)[] KastletonTownHubSpawns =
    [
        (2010063, 350f, 150f),   // FD_CT_FI_GoodsMerchantA_0001_001
        (2010064, -350f, 150f),  // FD_CT_FI_StorageManagerA_0001_001
        (2010045, 350f, -200f),  // FD_CT_FI_Repairman_MaleA_0001_001
        (2010071, -350f, -200f)  // FD_CT_FI_Resistance_MaleA_0001_001
    ];

    public static readonly (float X, float Y, float Z) BlackhowlWolfCampCenter = (-460778.1f, 512259.3f, -48148.8f);
    public static readonly (int NpcId, float OffsetX, float OffsetY)[] BlackhowlWolfCampSpawns =
    [
        (1000022, 1550f, 350f),   // M_Wolf_Scout
        (1000023, -1550f, 350f),  // M_Wolf_Female
        (1000024, 1550f, -350f),  // M_Wolf_Leader
        (1000050, -1550f, -350f)  // M_Wolf_Normal
    ];

    public static readonly (float X, float Y, float Z) KastletonHarborHubCenter = (-474796.3f, 574211.9f, -50710.4f);
    public static readonly (int NpcId, float OffsetX, float OffsetY)[] KastletonHarborSpawns =
    [
        (2020704, 300f, 150f),   // FD_CT_GD_DockKeeper_OldMaleC_0001_001
        (2010139, -300f, 150f),  // FD_CT_WD_Sailor_MaleA_001
        (2020706, 0f, -250f)     // FD_CT_GD_Fisher_MiddleFemaleA_0001_001
    ];

    public static readonly (float X, float Y, float Z) GoldenRyeFarmHubCenter = (-416399.6f, 566288.8f, -46805.5f);
    public static readonly (int NpcId, float OffsetX, float OffsetY)[] GoldenRyeFarmSpawns =
    [
        (1000019, 1550f, 350f),   // M_Boar_Normal
        (1000020, -1550f, 350f),  // M_Boar_Elder
        (1000025, 0f, -1580f)     // M_Wolf_Longcoat
    ];

    public static readonly (float X, float Y, float Z) WindhillShoresHubCenter = (-431312.5f, 595456.4f, -51118.7f);
    public static readonly (int NpcId, float OffsetX, float OffsetY)[] WindhillShoresSpawns =
    [
        (1000005, 1550f, 350f),   // M_Crawfish_Shell
        (1000008, -1550f, 350f),  // M_Crab_Normal
        (1000441, 0f, -1580f)     // M_Crab_Shell
    ];

    public static readonly (float X, float Y, float Z) StarlightObservatoryHubCenter = (-341118.1f, 556824.6f, -40318.8f);
    public static readonly (int NpcId, float OffsetX, float OffsetY)[] StarlightObservatorySpawns =
    [
        (2010072, 320f, 140f),   // FD_CT_FI_Resistance_MaleB_0001_001
        (2010073, -320f, 140f),  // FD_CT_FI_Resistance_MaleC_0001_001
        (2010074, 0f, -240f)     // FD_CT_FI_Resistance_MaleD_0001_001
    ];

    public static readonly (float X, float Y, float Z) NestingGroundsHubCenter = (-332325.8f, 592353.7f, -46532.2f);
    public static readonly (int NpcId, float OffsetX, float OffsetY)[] NestingGroundsSpawns =
    [
        (1000419, 1550f, 350f),   // M_TerrorBird_Feather
        (1000420, -1550f, 350f),  // M_TerrorBird_Horned
        (1000421, 0f, -1580f)     // M_TerrorBird_Toucan
    ];

    public static readonly (float X, float Y, float Z) RuinsOfTurayneHubCenter = (-404420.9f, 444114.7f, -55070.1f);
    public static readonly (int NpcId, float OffsetX, float OffsetY)[] RuinsOfTurayneSpawns =
    [
        (1000034, 1550f, 350f),   // M_Zombie_Male
        (1000035, -1550f, 350f),  // M_Zombie_Female
        (1000026, 1550f, -350f),  // M_Skeleton_Footman
        (1000027, -1550f, -350f)  // M_Skeleton_Archer
    ];

    public static readonly (float X, float Y, float Z) CarmineForestHubCenter = (-327715.8f, 531443.7f, -48070.9f);
    public static readonly (int NpcId, float OffsetX, float OffsetY)[] CarmineForestSpawns =
    [
        (1000099, 1550f, 350f),   // M_Spider_Specter
        (1000101, -1550f, 350f),  // M_Skeleton_Warrior
        (1000037, 0f, -1580f)     // M_Zombie_Dog
    ];

    public static readonly (float X, float Y, float Z) FonosBasinHubCenter = (-439192.0f, 406199.5f, -43833.0f);
    public static readonly (int NpcId, float OffsetX, float OffsetY)[] FonosBasinSpawns =
    [
        (1000012, 1550f, 350f),   // M_Orc_LowFootman
        (1000013, -1550f, 350f),  // M_Orc_LowArcher
        (1000014, 1550f, -350f),  // M_Orc_LowWarrior
        (1000015, -1550f, -350f)  // M_Orc_LowShaman
    ];

    public static readonly OpenWorldHubDefinition[] OpenWorldLaslanHubs =
    [
        new("LA_CastlerTown", KastletonTownHubCenter, IsHostile: false, EntityIdBase: 26910000UL, KastletonTownHubSpawns),
        new("LA_BlackhowlPlains", BlackhowlWolfCampCenter, IsHostile: true, EntityIdBase: 26920000UL, BlackhowlWolfCampSpawns),
        new("LA_CastlerHarbor", KastletonHarborHubCenter, IsHostile: false, EntityIdBase: 26930000UL, KastletonHarborSpawns),
        new("LA_GoldenRyeFarm", GoldenRyeFarmHubCenter, IsHostile: true, EntityIdBase: 26940000UL, GoldenRyeFarmSpawns),
        new("LA_WindhillShores", WindhillShoresHubCenter, IsHostile: true, EntityIdBase: 26950000UL, WindhillShoresSpawns),
        new("LA_ChallengerShelter", StarlightObservatoryHubCenter, IsHostile: false, EntityIdBase: 26960000UL, StarlightObservatorySpawns),
        new("LA_NestLand", NestingGroundsHubCenter, IsHostile: true, EntityIdBase: 26970000UL, NestingGroundsSpawns),
        new("LA_RuinsofTurane", RuinsOfTurayneHubCenter, IsHostile: true, EntityIdBase: 26980000UL, RuinsOfTurayneSpawns),
        new("LA_DarkredForest", CarmineForestHubCenter, IsHostile: true, EntityIdBase: 26990000UL, CarmineForestSpawns),
        new("LA_PhonosSettlement", FonosBasinHubCenter, IsHostile: true, EntityIdBase: 27000000UL, FonosBasinSpawns)
    ];

    public static bool IsOpenWorldLaslanCoordinates(float x, float y)
    {
        if (x == 0.0f && y == 0.0f)
        {
            return false;
        }

        float whispDx = x - (-865000.0f);
        float whispDy = y - 635000.0f;
        float whispDistSq = (whispDx * whispDx) + (whispDy * whispDy);
        if (whispDistSq <= 100_000.0f * 100_000.0f)
        {
            return false;
        }

        float kastDx = x - KastletonTownHubCenter.X;
        float kastDy = y - KastletonTownHubCenter.Y;
        float kastDistSq = (kastDx * kastDx) + (kastDy * kastDy);
        return kastDistSq <= 750_000.0f * 750_000.0f;
    }

    public async ValueTask TriggerMapTransitionAsync(
        WorldSessionState session,
        uint targetZoneId,
        ChannelWriter<RawPacketFrame> outboundWriter,
        CancellationToken cancellationToken,
        float? overrideX = null,
        float? overrideY = null,
        float? overrideZ = null)
    {
        uint previousZone = session.ZoneId;
        ZoneTemplateRecord? zoneRecord = gameDataRepository is not null &&
            gameDataRepository.Zones.TryGetValue((int)targetZoneId, out ZoneTemplateRecord? zr) &&
            (zr.PosX != 0f || zr.PosY != 0f || zr.PosZ != 0f)
            ? zr
            : null;
        ZoneSafePointEntity? safePoint = gameDataRepository is not null
            ? await gameDataRepository.GetDefaultSafePointAsync((int)targetZoneId, cancellationToken).ConfigureAwait(false)
            : null;
        (float destX, float destY, float destZ) = overrideX.HasValue && overrideY.HasValue && overrideZ.HasValue
            ? (overrideX.Value, overrideY.Value, overrideZ.Value)
            : zoneRecord is not null
                ? (zoneRecord.PosX, zoneRecord.PosY, zoneRecord.PosZ)
                : safePoint is not null
                    ? (safePoint.PosX, safePoint.PosY, safePoint.PosZ)
                    : (targetZoneId == TutorialZoneId ? TutorialSpawn : OpenWorldSpawn);

        uint wireTargetMapId = ResolveWireMapId(targetZoneId, destX);
        uint wirePrevMapId = ResolveWireMapId(previousZone, session.X);
        var preload = new ZoneMapPreloadNotify
        {
            ZoneId = wireTargetMapId,
            UnknownField4 = 17.0f,
            UnknownField5 = 1,
            UnknownField6 = 7650000
        };

        uint destHeading = zoneRecord is { Yaw: > 0 }
            ? (uint)zoneRecord.Yaw
            : safePoint is { Yaw: > 0 }
                ? (uint)safePoint.Yaw
                : (targetZoneId == OpenWorldZoneId ? 109590u : session.Heading);

        var mapEnter = new ZoneMapEnterNotify
        {
            ZoneId = wireTargetMapId,
            Position = new WorldVector3 { X = destX, Y = destY, Z = destZ },
            InstanceGuid = 0x2826000000000000UL | wireTargetMapId,
            PreviousZoneId = wirePrevMapId,
            ExitPosition = new WorldVector3 { X = session.X, Y = session.Y, Z = session.Z },
            UnknownField8 = 1,
            UnknownField9 = 7650000,
            Heading = destHeading
        };

        session.ZoneId = targetZoneId;
        session.X = destX;
        session.Y = destY;
        session.Z = destZ;
        session.Heading = destHeading;
        session.AnchorX = destX;
        session.AnchorY = destY;
        session.AnchorZ = destZ;
        session.HasPlaintextPosition = true;
        session.MapEnterAcked = false;
        session.SetupEmitted = false;
        session.PendingMapLoadedAck = false;
        session.PostSpawnUnlocked = false;
        session.CutsceneCompleted = targetZoneId != TutorialZoneId;
        if (targetZoneId != TutorialZoneId)
        {
            session.ActiveCutsceneName = string.Empty;
        }
        session.CurrentTargetEntityId = 0;
        session.PrimaryCombatNpcEntityId = 0;
        session.SpawnedNpcs.Clear();

        await characterRepository
            .UpdateCharacterPositionAsync(session.CharacterId, (int)targetZoneId, destX, destY, destZ, cancellationToken)
            .ConfigureAwait(false);

        RawPacketFrame[] batch =
        [
            new RawPacketFrame(WorldOpcodes.ZoneMapPreloadNotifyS2C, preload.ToByteArray()),
            new RawPacketFrame(WorldOpcodes.ZoneMapEnterNotifyS2C, mapEnter.ToByteArray()),
            new RawPacketFrame(WorldOpcodes.ZonePlayerAppearanceNotifyS2C, BuildAppearanceNotify(session).ToByteArray()),
            new RawPacketFrame(WorldOpcodes.ZoneCurrentZoneNotifyS2C, new ZoneCurrentZoneNotify { ZoneId = wireTargetMapId }.ToByteArray())
        ];

        outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.Lz4BatchS2C, Lz4BlockCodec.EncodeBatchedFrames(batch)));

        logger.LogInformation(
            "World emitted map transition {PrevZone} -> {TargetZone} at ({X}, {Y}, {Z}) on session {SessionId}.",
            previousZone,
            targetZoneId,
            destX,
            destY,
            destZ,
            session.SessionId);
    }

    public const uint SolisiumWireMapId = 20000u; // TLMap[10000] Solisium Mainland (10000 << 1)

    /// <summary>
    /// DEV-ONLY diagnostic (off unless env var <c>LIBERTYCORE_DEV_ENTRY_REPLAY_DIR</c> is set): replays raw retail
    /// open-world entry payloads verbatim before 0x12347A7D, to find which one the client needs before it starts its
    /// interactable scan (C2S 0x12347178). Files are named <c>&lt;seq&gt;_S2C_&lt;OPCODE&gt;.bin</c> (the World.Tests
    /// <c>--export-op</c> format) and are sent in <c>seq</c> order. Payloads hold retail character data: never ship this.
    /// </summary>
    private void AppendDevEntryReplayFrames(List<RawPacketFrame> batch)
    {
        string? dir = Environment.GetEnvironmentVariable("LIBERTYCORE_DEV_ENTRY_REPLAY_DIR");
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
        {
            return;
        }

        var files = new List<(int Seq, uint Opcode, string Path)>();
        foreach (string path in Directory.EnumerateFiles(dir, "*_S2C_*.bin"))
        {
            string[] parts = Path.GetFileNameWithoutExtension(path).Split('_');
            if (parts.Length == 3
                && int.TryParse(parts[0], out int seq)
                && uint.TryParse(parts[2], System.Globalization.NumberStyles.HexNumber, null, out uint opcode))
            {
                files.Add((seq, opcode, path));
            }
        }

        foreach ((int seq, uint opcode, string path) in files.OrderBy(f => f.Seq))
        {
            byte[] payload = File.ReadAllBytes(path);
            batch.Add(new RawPacketFrame(opcode, payload));
            logger.LogWarning("[DEV-REPLAY] Injected retail entry payload 0x{Opcode:X8} ({Len}B) from {File}", opcode, payload.Length, Path.GetFileName(path));
        }
    }

    /// <summary>Tutorial-mode player actor state (slot 14); tutorial maps only, never in Solisium open world.</summary>
    public const uint TutorialModeStateHash = 1890514916u;

    /// <summary>
    /// Resolves the wire MapId for <c>0x12347A7D</c>/<c>0x12347A70</c>/<c>0x12346F78</c>.
    /// Whispering Island (post-tutorial, X &lt; -750,000) uses <c>20212</c> (<c>TLMap[10106]</c>),
    /// while Solisium Mainland (Kastleton, Laslan, Talandre/Herba Village, X &gt;= -750,000) uses
    /// <c>20000</c> (<c>TLMap[10000]</c>) so UE4 loads all 55 Solisium fog regions, minimap icons,
    /// and 195 blue Waypoint teleporters.
    /// </summary>
    public static uint ResolveWireMapId(uint zoneId, float x) =>
        zoneId == OpenWorldZoneId && x >= -750_000.0f ? SolisiumWireMapId : zoneId;

    private static (string Source, string? Secret) ResolveSrpSecret(string transferTicket)
    {
        // Verified live 2026-12-15: the zone SRP secret is the transfer ticket GUID string.
        return transferTicket.Length > 0 ? ("ticket", transferTicket) : ("ticket:none", null);
    }

    private async ValueTask<bool> HandleZoneEnterAsync(
        WorldSessionState session,
        ReadOnlyMemory<byte> payload,
        ChannelWriter<RawPacketFrame> outboundWriter,
        CancellationToken cancellationToken)
    {
        ZoneEnterRequest request;
        try
        {
            request = ZoneEnterRequest.Parser.ParseFrom(payload.Span);
        }
        catch (InvalidProtocolBufferException ex)
        {
            logger.LogWarning(
                "Malformed ZoneEnterRequest (0x{Opcode:X8}) on session {SessionId}: {Error}",
                WorldOpcodes.ZoneEnterRequestC2S,
                session.SessionId,
                ex.Message);
            return false;
        }

        // A new ZoneEnterRequest always restarts the transport cipher handshake.
        session.C2SDecrypt = null;
        session.KeyExchangeCompleted = false;

        string transferTicket = request.Ticket?.TransferTicket ?? string.Empty;
        CharacterEntity? character = null;
        string resolvedVia = "DefaultSession";
        if (!string.IsNullOrWhiteSpace(transferTicket))
        {
            character = await characterRepository.GetByTransferTicketAsync(transferTicket, cancellationToken).ConfigureAwait(false);
            if (character is not null)
            {
                resolvedVia = "TransferTicket";
            }
        }

        if (character is null)
        {
            character = await characterRepository.GetMostRecentAsync(null, cancellationToken).ConfigureAwait(false);
            if (character is not null)
            {
                resolvedVia = "MostRecentFallback";
            }
        }

        logger.LogDebug(
            "World [C2S] ZoneEnterRequest resolved Character={Name} (CharId={CharId}, Zone={ZoneId}, Source={Source}, Ticket={Ticket}) on session {SessionId}.",
            character?.Name ?? session.CharacterName,
            character?.CharacterId ?? (long)session.CharacterId,
            character?.ZoneId ?? (int)session.ZoneId,
            resolvedVia,
            string.IsNullOrWhiteSpace(transferTicket) ? "<none>" : transferTicket,
            session.SessionId);
        if (character is not null)
        {
            session.CharacterId = (ulong)character.CharacterId;
            session.CharacterName = character.Name;
            session.WorldId = character.WorldId;
            session.WorldCode = character.WorldCode;
            session.BodyType = character.BodyType;
            session.Level = character.Level > 0 ? character.Level : 1;
            session.Experience = Math.Max(0L, character.Experience);
            session.AppearanceBlob = character.AppearanceBlob.Length > 0 ? character.AppearanceBlob : new byte[200];
            session.ZoneId = (uint)(character.ZoneId > 0 ? character.ZoneId : (int)TutorialZoneId);
            session.X = character.PosX;
            session.Y = character.PosY;
            session.Z = character.PosZ;
            if (session.ZoneId == TutorialZoneId && IsOpenWorldLaslanCoordinates(session.X, session.Y))
            {
                logger.LogInformation(
                    "Auto-promoting {Char} (CharId={CharId}) from Zone 20202 to Open World Zone 20212 for Laslan coordinates ({X}, {Y}, {Z}).",
                    session.CharacterName,
                    session.CharacterId,
                    session.X,
                    session.Y,
                    session.Z);
                session.ZoneId = OpenWorldZoneId;
                if (characterRepository is not null)
                {
                    await characterRepository
                        .UpdateCharacterPositionAsync(session.CharacterId, (int)session.ZoneId, session.X, session.Y, session.Z, cancellationToken)
                        .ConfigureAwait(false);
                }
            }

            if (session.ZoneId != TutorialZoneId)
            {
                session.CutsceneCompleted = true;
                session.ActiveCutsceneName = string.Empty;
            }
            session.AnchorX = session.X;
            session.AnchorY = session.Y;
            session.AnchorZ = session.Z;
            session.HasPlaintextPosition = true;
            session.Heading = character.Yaw > 0 ? (uint)character.Yaw : 37864u;
            session.MaxHp = character.MaxHp > 0 ? character.MaxHp : 5562;
            session.CurrentHp = character.CurrentHp > 0 ? Math.Min(character.CurrentHp, session.MaxHp) : session.MaxHp;
            session.MaxMp = character.Level <= 1 ? 450 : (character.MaxMp > 0 ? character.MaxMp : 3000);
            session.CurrentMp = character.CurrentMp > 0 ? Math.Min(character.CurrentMp, session.MaxMp) : session.MaxMp;
            session.Equipment = character.EquipmentItems.ToArray();
            session.Inventory = character.InventoryItems.ToArray();
            session.Skills = character.Skills.ToArray();
        }

        session.MoveSpeed = gameDataRepository is not null
            ? await gameDataRepository.GetDefaultMoveSpeedAsync(cancellationToken).ConfigureAwait(false)
            : 600.0f;
        await EnsureSessionStarterCollectionsAsync(session, cancellationToken).ConfigureAwait(false);

        // [S2C] 0x12347F6F server SRP key exchange reply.
        // Real handshake: B = k*v + g^b mod N, computed from the client's A and the transfer ticket secret.
        string clientBlobB64 = request.ClientKeyBlob.Length > 0
            ? Encoding.ASCII.GetString(request.ClientKeyBlob.Span).Trim()
            : string.Empty;
        byte[] keyEnvelope = new byte[132];
        BinaryPrimitives.WriteUInt32LittleEndian(keyEnvelope, 128u);
        byte[] base64Blob;
        (string secretSource, string? secretValue) = ResolveSrpSecret(transferTicket);
        if (!string.IsNullOrEmpty(clientBlobB64) && !string.IsNullOrEmpty(secretValue))
        {
            try
            {
                ClientTransportCrypto.HandshakeResult handshake = ClientTransportCrypto.ServerHandshake(
                    Encoding.ASCII.GetBytes(clientBlobB64),
                    secretValue);
                base64Blob = handshake.ServerKeyBlob;
                keyEnvelope = Convert.FromBase64String(Encoding.ASCII.GetString(base64Blob));
                session.C2SDecrypt = new Rc4State(handshake.SessionKey);
                logger.LogInformation(
                    "World SRP handshake OK on session {SessionId}: secretSource={Source}, clientBlobLen={ClientBlobLen}, serverBlobLen={ServerBlobLen}.",
                    session.SessionId,
                    secretSource,
                    clientBlobB64.Length,
                    base64Blob.Length);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "World SRP handshake failed on session {SessionId} (secretSource={Source}); using random key blob.", session.SessionId, secretSource);
                session.C2SDecrypt = null;
                RandomNumberGenerator.Fill(keyEnvelope.AsSpan(4));
                keyEnvelope[4] &= 0x7F;
                base64Blob = Encoding.ASCII.GetBytes(Convert.ToBase64String(keyEnvelope));
            }
        }
        else
        {
            logger.LogWarning(
                "World SRP handshake skipped on session {SessionId}: clientBlobLen={ClientLen}, secretSource={Source}.",
                session.SessionId,
                clientBlobB64.Length,
                secretSource);
            session.C2SDecrypt = null;
            RandomNumberGenerator.Fill(keyEnvelope.AsSpan(4));
            keyEnvelope[4] &= 0x7F;
            base64Blob = Encoding.ASCII.GetBytes(Convert.ToBase64String(keyEnvelope));
        }

        var keyExchange = new ZoneEnterKeyExchange
        {
            ServerKeyBlob = ByteString.CopyFrom(base64Blob)
        };
        outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.ZoneEnterKeyExchangeS2C, keyExchange.ToByteArray()));
        session.KeyExchangeCompleted = true;

        DateTimeOffset now = DateTimeOffset.UtcNow;
        var timestamp = new GateTimestamp
        {
            Seconds = now.ToUnixTimeSeconds(),
            Nanos = (int)((now.Ticks % TimeSpan.TicksPerSecond) * 100)
        };

        var entityIndex = new ZoneEntityIndexNotify
        {
            EntityId = session.EntityId,
            EntityIndex = 182
        };

        var actorState = new ZoneActorStateNotify
        {
            StateHash = 1803970572u,
            EntityId = session.EntityId,
            SlotType = 2u,
            TargetEntityId = session.EntityId,
            StateFlagA = 1,
            StateFlagB = 1,
            LifeMode = 2,
            Transform = new WorldTransform
            {
                Position = new WorldVector3 { X = session.X, Y = session.Y, Z = session.Z },
                Heading = session.Heading
            },
            Sequence = 2,
            ActorFlags = 2
        };

        if (session.ZoneId != TutorialZoneId)
        {
            lock (session.SyncRoot)
            {
                _equipmentHandler.EnsureEquippedWeaponSkillsLearned(session);
            }
        }

        uint[] skillIds = session.Skills.Select(s => unchecked((uint)s.SkillId)).ToArray();
        var playerLoad = new ZonePlayerLoadResponse
        {
            EntityId = session.EntityId,
            CharacterName = session.CharacterName,
            CharacterId = session.CharacterId,
            SpawnPos = new WorldVector3 { X = session.X, Y = session.Y, Z = session.Z },
            WorldId = session.WorldId,
            WorldCode = session.WorldCode,
            BodyType = session.BodyType,
            AccountGuid = (ulong)(character?.CharacterGuid ?? 2892950275074428375L),
            UnknownField11 = 2,
            UnknownField18 = 1,
            UnknownField20 = 2,
            UnknownField31 = 1,
            UnknownField36 = 260,
            UnknownField40 = 40,
            PackedSkillIds = ByteString.CopyFrom(EncodePackedVarints(skillIds)),
            Stats = BuildPlayerStats(session),
            ActorState = new ZoneActorStateInline
            {
                StateHash = 1803970572u,
                EntityId = session.EntityId,
                SlotType = 2u,
                LifeMode = 2
            },
            EntityIndex = 182,
            UnknownField69 = 6,
            CurrentZoneId = 1000402,
            ServerLabel = "992",
            ServerTime = timestamp,
            UnknownField120 = 1080,
            UnknownField127 = 1,
            UnknownField128 = 100010,
            UnknownField130 = 1,
            UnknownField134 = 18,
            TutorialFlags137 = new ZoneBytePayloadWrapper { Data = ByteString.CopyFrom(BuildBitfield(128, (11, 0x08))) },
            TutorialFlags138 = new ZoneBytePayloadWrapper { Data = ByteString.CopyFrom(BuildBitfield(256, (1, 0x02))) },
            UnknownField149 = 120,
            UnknownField155 = 1,
            TutorialFlags156 = new ZoneBytePayloadWrapper { Data = ByteString.CopyFrom(new byte[64]) },
            TutorialFlags167 = ByteString.CopyFrom(BuildBitfield(128, (0, 0x06), (3, 0x40))),
            TutorialFlags168 = ByteString.CopyFrom(BuildBitfield(128, (0, 0x06), (3, 0x04))),
            SkillVariants = BuildSkillVariantTable(),
            UnlockedPresets181 = BuildUnlockedPresetsInfo()
        };

        if (session.ZoneId != TutorialZoneId)
        {
            // Verified from captures/kastleton.pcapng [3] & captures/talandre.pcapng [3] + client TLTerritoryFog.json:
            // #85 (128B bitfield) reveals TLTerritoryFog regions (bit = UID - 1), minimap icons, and blue Waypoint
            // Teleporters on the World Map (M); #176 unlocks region groups; #137 marks open-world features active.
            byte[] waypoints85 = LibertyCore.World.OpenWorld.MapExplorationCatalog.Instance.BuildExplorationBitfield(session.DiscoveredFogUids);
            playerLoad.UnlockedWaypoints85 = ByteString.CopyFrom(waypoints85);
            playerLoad.UnlockedRegions176 = ByteString.CopyFrom(Convert.FromHexString(
                "D29A0CC29A0CC49A0CC69A0CC89A0CCA9A0CCE9A0CE2B60DD09A0CD49A0CD69A0CD89A0CDA9A0CDC9A0CDE9A0CE09A0CE29A0CE49A0C"));
            byte[] openWorldFlags137 = new byte[128];
            byte[] flags137Prefix = Convert.FromHexString("0000F67F0000000000000008000000802000000608000000000000000000A0060004");
            flags137Prefix.CopyTo(openWorldFlags137, 0);
            playerLoad.TutorialFlags137 = new ZoneBytePayloadWrapper { Data = ByteString.CopyFrom(openWorldFlags137) };
        }

        foreach (uint sid in skillIds)
        {
            playerLoad.SkillRefs.Add(new ZoneSkillIdEntry { SkillId = sid });
        }

        foreach (CharacterEquipmentEntity eq in session.Equipment)
        {
            int itemSlot = eq.EquipSlot switch
            {
                7 => 0,
                8 => 2,
                _ => gameDataRepository?.CachedCatalog?.Items.TryGetValue(eq.ItemTemplateId, out ItemTemplateEntity? tpl) == true &&
                     tpl.ItemSlotIndex.HasValue
                    ? tpl.ItemSlotIndex.Value
                    : StarterLoadoutSeed.StarterEquipment.FirstOrDefault(x => x.EquipSlot == eq.EquipSlot).ItemSlotIndex
            };
            playerLoad.GearItems.Add(new ZoneInventoryItem
            {
                ItemTemplateId = eq.ItemTemplateId,
                ItemGuid = (ulong)eq.ItemGuid,
                ContainerType = 2,
                SlotIndex = itemSlot,
                Quantity = 1,
                UnknownField26 = 2
            });
        }

        foreach (CharacterInventoryEntity inv in session.Inventory)
        {
            playerLoad.BagItems.Add(new ZoneInventoryItem
            {
                ItemTemplateId = inv.ItemTemplateId,
                ItemGuid = (ulong)inv.ItemGuid,
                ContainerType = 1,
                SlotIndex = inv.BagSlot,
                Quantity = inv.Quantity
            });
        }

        for (int tab = 1; tab <= 5; tab++)
        {
            playerLoad.SlotTabs144.Add(new ZoneSlotTabEntry { TabId = tab });
        }

        playerLoad.Limits147.Add(new ZoneLimitEntry { Value = 260 });
        playerLoad.Limits147.Add(new ZoneLimitEntry { Id = 1, Value = 600 });
        playerLoad.Limits147.Add(new ZoneLimitEntry { Id = 2, Value = 2000 });
        playerLoad.Limits147.Add(new ZoneLimitEntry { Id = 3, Value = 300 });
        playerLoad.Limits147.Add(new ZoneLimitEntry { Id = 4, Value = 240 });

        playerLoad.RegionFlags154.Add(new ZoneRegionFlagEntry { RegionId = 1000402u, Flag = 1 });
        playerLoad.RegionFlags154.Add(new ZoneRegionFlagEntry { Flag = 4 });
        playerLoad.RegionFlags154.Add(new ZoneRegionFlagEntry { Flag = 5 });

        var morphUnlocks = new ZoneMorphUnlockListNotify
        {
            Entries =
            {
                new ZoneMorphUnlockEntry { MorphOrAreaId = 1000202u },
                new ZoneMorphUnlockEntry { MorphOrAreaId = 2u },
                new ZoneMorphUnlockEntry { MorphOrAreaId = 1000402u },
                new ZoneMorphUnlockEntry { MorphOrAreaId = 1000002u }
            }
        };

        var timeString = new ZoneServerTimeStringNotify
        {
            ServerTimeText = now.ToString("yyyy-MM-dd HH:mm:ss")
        };

        uint wireMapId = ResolveWireMapId(session.ZoneId, session.X);
        var mapEnter = new ZoneMapEnterNotify
        {
            ZoneId = wireMapId,
            Position = new WorldVector3 { X = session.X, Y = session.Y, Z = session.Z },
            InstanceGuid = 0x2826000000000000UL | wireMapId,
            PreviousZoneId = wireMapId,
            UnknownField8 = 1,
            UnknownField9 = 7650000,
            Heading = session.Heading
        };

        List<RawPacketFrame> spawnBatchList =
        [
            new RawPacketFrame(WorldOpcodes.ZoneQuickslotBarPresetsNotifyS2C, BuildQuickslotBarPresets().ToByteArray()),
            new RawPacketFrame(WorldOpcodes.ZoneActiveQuickslotPresetNotifyS2C, new ZoneActiveQuickslotPresetNotify { PresetId = 1 }.ToByteArray()),
            new RawPacketFrame(WorldOpcodes.ZoneEntityIndexNotifyS2C, entityIndex.ToByteArray())
        ];
        if (session.ZoneId == TutorialZoneId)
        {
            spawnBatchList.Add(new RawPacketFrame(WorldOpcodes.ZoneActorStateNotifyS2C, actorState.ToByteArray()));
            spawnBatchList.Add(new RawPacketFrame(WorldOpcodes.ZoneInputControlNotifyS2C, ReadOnlyMemory<byte>.Empty));
        }
        spawnBatchList.AddRange(
        [
            new RawPacketFrame(WorldOpcodes.ZonePlayerLoadResponseS2C, playerLoad.ToByteArray()),
            new RawPacketFrame(WorldOpcodes.ZoneMorphUnlockListNotifyS2C, morphUnlocks.ToByteArray()),
            new RawPacketFrame(WorldOpcodes.ZoneServerTimeStringNotifyS2C, timeString.ToByteArray()),
            new RawPacketFrame(WorldOpcodes.ZoneTickMarkerNotifyS2C, new ZoneTickMarkerNotify { TickId = 261, ServerTime = timestamp }.ToByteArray()),
            new RawPacketFrame(WorldOpcodes.ZoneGameplaySettingsNotifyS2C, BuildGameplaySettings().ToByteArray()),
            new RawPacketFrame(WorldOpcodes.ZoneEquipmentLoadoutNotifyS2C, BuildEquipmentLoadout(session).ToByteArray()),
            new RawPacketFrame(WorldOpcodes.ZoneActiveSkillGroupNotifyS2C, new ZoneActiveSkillGroupNotify { PackedSkillGroupIds = ByteString.CopyFrom(EncodePackedVarints(StarterLoadoutSeed.ActiveSkillGroupIds)) }.ToByteArray()),
            new RawPacketFrame(WorldOpcodes.ZoneSkillListNotifyS2C, BuildSkillList(session).ToByteArray()),
            new RawPacketFrame(WorldOpcodes.ZoneSkillSummaryListNotifyS2C, BuildSkillSummaryList(session).ToByteArray()),
            new RawPacketFrame(WorldOpcodes.ZoneMovementParamsNotifyS2C, BuildMovementParams().ToByteArray()),
            new RawPacketFrame(
                WorldOpcodes.ZoneReadySubAck1S2C,
                session.ZoneId != TutorialZoneId
                    ? Convert.FromHexString("0A0508964E10010A0508AE4E10010A0508D04E10010A0508DA4E10010A0508944F10010A0508984F10010A0508EE4F10010A0508F24F10010A0508E65D10010A0508B25E1001")
                    : ReadOnlyMemory<byte>.Empty),
            new RawPacketFrame(WorldOpcodes.ZoneReadySubAck2S2C, ReadOnlyMemory<byte>.Empty),
            new RawPacketFrame(WorldOpcodes.ZoneReadySubAck3S2C, ReadOnlyMemory<byte>.Empty),
            new RawPacketFrame(WorldOpcodes.ZoneReadySubAck4S2C, ReadOnlyMemory<byte>.Empty),
            new RawPacketFrame(WorldOpcodes.ZoneReadySubAck5S2C, ReadOnlyMemory<byte>.Empty),
            new RawPacketFrame(WorldOpcodes.ZoneReadySubAck6S2C, ReadOnlyMemory<byte>.Empty),
            new RawPacketFrame(WorldOpcodes.ZoneReadySubAck7S2C, ReadOnlyMemory<byte>.Empty),
            new RawPacketFrame(WorldOpcodes.ZoneReadySubAck8S2C, ReadOnlyMemory<byte>.Empty),
            new RawPacketFrame(WorldOpcodes.ZoneReadySubAck9S2C, ReadOnlyMemory<byte>.Empty),
            new RawPacketFrame(WorldOpcodes.ZoneReadySubAck10S2C, ReadOnlyMemory<byte>.Empty),
            new RawPacketFrame(WorldOpcodes.ZoneReadySubAck11S2C, ReadOnlyMemory<byte>.Empty),
            new RawPacketFrame(WorldOpcodes.ZoneReadySubAck12S2C, ReadOnlyMemory<byte>.Empty),
            new RawPacketFrame(WorldOpcodes.ZoneReadySubAck13S2C, ReadOnlyMemory<byte>.Empty),
            new RawPacketFrame(WorldOpcodes.ZoneWorldTimeScheduleNotifyS2C, BuildWorldTimeSchedule(now.ToUnixTimeSeconds()).ToByteArray())
        ]);
        if (session.ZoneId != TutorialZoneId)
        {
            // Verified [30], [31], [39], [41] in captures/kastleton.pcapng: emit active skill bar (0x12346878),
            // full open-world feature unlocks (0x12346F72), 95-entry TLContentsOpen snapshot (0x12340168),
            // and player world-ready flag (0x12346FF9) BEFORE 0x12347A7D (MapEnter).
            spawnBatchList.Add(new RawPacketFrame(
                WorldOpcodes.ZoneActiveSkillBarNotifyS2C,
                BuildActiveSkillBar(session, unlockAll: true).ToByteArray()));
            spawnBatchList.Add(new RawPacketFrame(
                WorldOpcodes.ZoneFeatureUnlockNotifyS2C,
                BuildFeatureUnlocks(OpenWorldRetailFeatureUnlocks).ToByteArray()));
            spawnBatchList.Add(TutorialDirector.BuildOpenWorldContentsOpenSnapshot());
            using var ms6ff9 = new MemoryStream(12);
            using (var cos = new CodedOutputStream(ms6ff9, leaveOpen: true))
            {
                cos.WriteTag(1, WireFormat.WireType.Varint);
                cos.WriteUInt64(session.EntityId);
                cos.WriteTag(2, WireFormat.WireType.Varint);
                cos.WriteInt32(1);
            }
            spawnBatchList.Add(new RawPacketFrame(0x12346FF9u, ms6ff9.ToArray()));

            AppendDevEntryReplayFrames(spawnBatchList);

            // Verified from captures/chatnoticeboard.pcapng [16], [38], [39], [40] & captures/chat.pcapng:
            // Emit server time string (0x12347F7E), character social/chat permission flags (0x1234027A),
            // and active season/event period (0x12340E78 + 0x12340E74) on Open World entry.
            using (var ms7f7e = new MemoryStream(24))
            {
                using (var cos = new CodedOutputStream(ms7f7e, leaveOpen: true))
                {
                    cos.WriteTag(1, WireFormat.WireType.LengthDelimited);
                    cos.WriteString(now.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture));
                }
                spawnBatchList.Add(new RawPacketFrame(0x12347F7Eu, ms7f7e.ToArray()));
            }

            using (var ms027a = new MemoryStream(32))
            {
                byte[] inner027a;
                using (var ims = new MemoryStream(28))
                {
                    using (var icos = new CodedOutputStream(ims, leaveOpen: true))
                    {
                        icos.WriteTag(1, WireFormat.WireType.Varint);
                        icos.WriteUInt64(session.CharacterId > 0 ? session.CharacterId : session.EntityId);
                        icos.WriteTag(7, WireFormat.WireType.LengthDelimited);
                        icos.WriteBytes(ByteString.CopyFrom([0x0A, 0x08, 0x08, 0x01, 0x10, 0x01, 0x18, 0x01, 0x20, 0x01]));
                        icos.WriteTag(9, WireFormat.WireType.LengthDelimited);
                        icos.WriteBytes(ByteString.CopyFrom([0x08, 0x01]));
                    }
                    inner027a = ims.ToArray();
                }

                using (var cos = new CodedOutputStream(ms027a, leaveOpen: true))
                {
                    cos.WriteTag(3, WireFormat.WireType.LengthDelimited);
                    cos.WriteBytes(ByteString.CopyFrom(inner027a));
                }
                spawnBatchList.Add(new RawPacketFrame(0x1234027Au, ms027a.ToArray()));
            }

            spawnBatchList.Add(new RawPacketFrame(
                0x12340E78u,
                Convert.FromHexString("0A0418022002122908A21F120608E088D0D7061A0608DFFFD1E80620022A0608E0DCE3D806320608E0B0F7D90638014001")));
            spawnBatchList.Add(new RawPacketFrame(
                0x12340E74u,
                Convert.FromHexString("08A21F1002")));
        }
        spawnBatchList.Add(new RawPacketFrame(WorldOpcodes.ZoneMapEnterNotifyS2C, mapEnter.ToByteArray()));
        RawPacketFrame[] spawnBatch = spawnBatchList.ToArray();

        outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.Lz4BatchS2C, Lz4BlockCodec.EncodeBatchedFrames(spawnBatch)));

        // Defer setupBatch (0x12346F78 Appearance, 0x12346E77 Vitals, 0x12346F66 Unlock) until [C2S] 0x12347A7E
        // arrives after UE4 finishes loading the zone map, matching live 231357.pcapng.
        session.MapEnterAcked = false;
        session.SetupEmitted = false;
        session.PendingMapLoadedAck = false;
        session.PostSpawnUnlocked = false;
        session.CutsceneCompleted = session.ZoneId != TutorialZoneId;
        if (session.ZoneId != TutorialZoneId)
        {
            session.ActiveCutsceneName = string.Empty;
        }
        session.CurrentTargetEntityId = 0;
        session.PrimaryCombatNpcEntityId = 0;
        session.SpawnedNpcs.Clear();

        logger.LogInformation(
            "World [C2S] ZoneEnterRequest (0x{ReqOp:X8}, Ticket={Ticket}, Label={Label}) -> [S2C] KeyExchange + LZ4 Spawn (CharId={CharId}, Name={Name}, HP={Hp}/{MaxHp}, MP={Mp}/{MaxMp}, Gear={GearCount}, Skills={SkillCount}, Zone={Zone}, Pos=({X}, {Y}, {Z})) on session {SessionId}.",
            WorldOpcodes.ZoneEnterRequestC2S,
            transferTicket,
            request.SessionLabel,
            session.CharacterId,
            session.CharacterName,
            session.CurrentHp,
            session.MaxHp,
            session.CurrentMp,
            session.MaxMp,
            session.Equipment.Count,
            session.Skills.Count,
            session.ZoneId,
            session.X,
            session.Y,
            session.Z,
            session.SessionId);
        return true;
    }


    private async ValueTask<bool> HandleMapEnterAckAsync(
        WorldSessionState session,
        ChannelWriter<RawPacketFrame> outboundWriter,
        CancellationToken cancellationToken)
    {
        session.MapEnterAcked = true;
        if (!session.SetupEmitted)
        {
            await EmitPostMapLoadSetupAsync(session, outboundWriter, cancellationToken).ConfigureAwait(false);
        }

        outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.ZoneReadyAckS2C, ReadOnlyMemory<byte>.Empty));

        if (session.PendingMapLoadedAck && !session.PostSpawnUnlocked)
        {
            await EmitPostSpawnUnlockAsync(session, outboundWriter, cancellationToken).ConfigureAwait(false);
            outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.ZoneReadyAckS2C, ReadOnlyMemory<byte>.Empty));
        }

        logger.LogInformation(
            "World [C2S] MapEnterAck (0x{Opcode:X8}) -> [S2C] AppearanceSetup + ZoneReadyAck at Zone={Zone} ({X}, {Y}, {Z}) on session {SessionId}.",
            WorldOpcodes.ZoneMapEnterAckC2S,
            session.ZoneId,
            session.X,
            session.Y,
            session.Z,
            session.SessionId);
        return true;
    }

    private async ValueTask<bool> HandleMapLoadedAckAsync(
        WorldSessionState session,
        ChannelWriter<RawPacketFrame> outboundWriter,
        CancellationToken cancellationToken)
    {
        if (!session.MapEnterAcked)
        {
            // Defer final unlock until 0x12347A7E confirms UE4 finished loading the level.
            session.PendingMapLoadedAck = true;
            outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.ZoneReadyAckS2C, ReadOnlyMemory<byte>.Empty));
            logger.LogInformation(
                "World [C2S] Early MapReady (0x{Opcode:X8}) before MapEnterAck -> [S2C] ZoneReadyAck (unlock deferred) on session {SessionId}.",
                WorldOpcodes.ZoneMapLoadedAckC2S,
                session.SessionId);
            return true;
        }

        if (!session.SetupEmitted)
        {
            await EmitPostMapLoadSetupAsync(session, outboundWriter, cancellationToken).ConfigureAwait(false);
        }

        await EmitPostSpawnUnlockAsync(session, outboundWriter, cancellationToken).ConfigureAwait(false);
        outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.ZoneReadyAckS2C, ReadOnlyMemory<byte>.Empty));

        logger.LogInformation(
            "World [C2S] MapReady (0x{Opcode:X8}) -> [S2C] PostSpawnUnlock + ZoneReadyAck at Zone={Zone} ({X}, {Y}, {Z}) on session {SessionId}.",
            WorldOpcodes.ZoneMapLoadedAckC2S,
            session.ZoneId,
            session.X,
            session.Y,
            session.Z,
            session.SessionId);
        return true;
    }

    private async Task EmitPostMapLoadSetupAsync(
        WorldSessionState session,
        ChannelWriter<RawPacketFrame> outboundWriter,
        CancellationToken cancellationToken)
    {
        session.SetupEmitted = true;
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var timestamp = new GateTimestamp
        {
            Seconds = now.ToUnixTimeSeconds(),
            Nanos = (int)((now.Ticks % TimeSpan.TicksPerSecond) * 100)
        };

        ulong visualGuid = EquipmentAndWeaponHandler.ResolveActiveWeaponVisualGuid(session, session.ActiveWeaponSlot);
        byte[] packedVisual = EncodePackedVarints([visualGuid]);

        List<RawPacketFrame> setupBatch =
        [
            new RawPacketFrame(WorldOpcodes.ZonePlayerStatsUpdateS2C, BuildStatsDeltaVitalsA(session).ToByteArray())
        ];
        if (session.ZoneId == TutorialZoneId)
        {
            setupBatch.AddRange(
            [
                new RawPacketFrame(WorldOpcodes.ZoneActorStateNotifyS2C, BuildActorControllerState(session, 1883608798u, slotType: 4u, targetEntityId: session.EntityId, lifeMode: 2, sequence: 4, includeTransform: false).ToByteArray()),
                new RawPacketFrame(WorldOpcodes.ZoneActorStateNotifyS2C, BuildActorControllerState(session, 1883534806u, slotType: 4u, targetEntityId: session.EntityId, lifeMode: 2, sequence: 6, includeTransform: false).ToByteArray()),
                new RawPacketFrame(WorldOpcodes.ZoneActorStateNotifyS2C, BuildActorControllerState(session, 1881173758u, slotType: 6u, targetEntityId: session.EntityId, lifeMode: 2, sequence: 8, includeTransform: false).ToByteArray()),
                new RawPacketFrame(WorldOpcodes.ZoneActorStateNotifyS2C, BuildActorControllerState(session, 1883633464u, slotType: 10u, targetEntityId: session.EntityId, lifeMode: 2, sequence: 12, includeTransform: false).ToByteArray()),
                new RawPacketFrame(WorldOpcodes.ZoneActorAttrTimerNotifyS2C, BuildActorAttrTimer(session, 1890502648u, 10, 2400, 2400, 2, 16).ToByteArray())
            ]);
        }
        setupBatch.AddRange(
        [
            new RawPacketFrame(WorldOpcodes.ZonePlayerAppearanceNotifyS2C, BuildAppearanceNotify(session, timestamp).ToByteArray()),
            new RawPacketFrame(WorldOpcodes.ZonePlayerEntityReadyNotifyS2C, new ZonePlayerEntityReadyNotify { EntityId = session.EntityId }.ToByteArray()),
            new RawPacketFrame(WorldOpcodes.ZoneWeaponVisualSync1S2C, new ZoneWeaponVisualSyncNotify { PackedVisualGuids = ByteString.CopyFrom(packedVisual) }.ToByteArray()),
            new RawPacketFrame(WorldOpcodes.ZoneWeaponVisualSync2S2C, new ZoneWeaponVisualSyncNotify { PackedVisualGuids = ByteString.CopyFrom(packedVisual) }.ToByteArray()),
            new RawPacketFrame(WorldOpcodes.ZonePlayerStatsUpdateS2C, BuildStatsDeltaVitalsB(session).ToByteArray()),
            new RawPacketFrame(WorldOpcodes.ZoneInputControlNotifyS2C, new ZoneInputControlNotify { UnknownField2 = 1 }.ToByteArray()),
            new RawPacketFrame(WorldOpcodes.ZoneActiveSkillBarNotifyS2C, BuildActiveSkillBar(session, unlockAll: true).ToByteArray()),
            new RawPacketFrame(WorldOpcodes.ZoneFeatureUnlockNotifyS2C, BuildFeatureUnlocks([148, 152, 142, 140, 120, 124, 122, 128]).ToByteArray()),
            new RawPacketFrame(WorldOpcodes.ZoneReadySubAck14S2C, ReadOnlyMemory<byte>.Empty),
            new RawPacketFrame(WorldOpcodes.ZoneReadySubAck15S2C, ReadOnlyMemory<byte>.Empty),
            new RawPacketFrame(WorldOpcodes.ZoneReadySubAck16S2C, ReadOnlyMemory<byte>.Empty),
            new RawPacketFrame(WorldOpcodes.ZoneReadySubAck17S2C, ReadOnlyMemory<byte>.Empty)
        ]);

        if (session.ZoneId == TutorialZoneId)
        {
            var cutsceneStart = new ZoneCutsceneStartNotify
            {
                Body = new ZoneCutsceneStartBody
                {
                    CutsceneName = "SNR_FI_CS_01_Nightmare",
                    Position = new WorldVector3 { X = session.X, Y = session.Y, Z = session.Z },
                    Heading = session.Heading,
                    ExtraTag = "None",
                    ServerTime = timestamp,
                    Flag6 = 1
                }
            };
            setupBatch.Add(new RawPacketFrame(WorldOpcodes.ZoneCutsceneStartNotifyS2C, cutsceneStart.ToByteArray()));
        }

        setupBatch.Add(new RawPacketFrame(WorldOpcodes.ZoneCurrentZoneNotifyS2C, new ZoneCurrentZoneNotify { ZoneId = ResolveWireMapId(session.ZoneId, session.X) }.ToByteArray()));
        outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.Lz4BatchS2C, Lz4BlockCodec.EncodeBatchedFrames([.. setupBatch])));
    }

    private async Task EmitPostSpawnUnlockAsync(
        WorldSessionState session,
        ChannelWriter<RawPacketFrame> outboundWriter,
        CancellationToken cancellationToken)
    {
        if (session.PostSpawnUnlocked)
        {
            return;
        }

        session.PostSpawnUnlocked = true;
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var timestamp = new GateTimestamp
        {
            Seconds = now.ToUnixTimeSeconds(),
            Nanos = (int)((now.Ticks % TimeSpan.TicksPerSecond) * 100)
        };

        List<RawPacketFrame> unlockBatch = [];

        // Tutorial-mode actor state 1890514916 (slot 14): retail applies it only on the tutorial maps
        // (231357.pcapng [96] on 20202, removed at [3064] right after tutorial quest completion 0x12341771,
        // re-added at [3152] on Whispering Island 20212). It never appears in Solisium open-world captures
        // (kastleton/talandre/chat/chatnoticeboard.pcapng), and keeping it on the player suppresses the
        // client's interactable scan (no C2S 0x12347178 / F key on NPCs, Waypoints, props).
        if (ResolveWireMapId(session.ZoneId, session.X) != SolisiumWireMapId)
        {
            unlockBatch.Add(new RawPacketFrame(WorldOpcodes.ZoneActorStateNotifyS2C, BuildActorControllerState(session, TutorialModeStateHash, slotType: 14u, targetEntityId: session.EntityId, lifeMode: 2, sequence: 20, includeTransform: false).ToByteArray()));
        }

        unlockBatch.AddRange(
        [
            new RawPacketFrame(WorldOpcodes.ZoneEntityCombatStateNotifyS2C, BuildCombatState(session, timestamp).ToByteArray()),
            // Open world uses retail chatnoticeboard.pcapng [971]/[1209] slots (44/68) so they don't collide with
            // the inline 0x12346F78 state 1881173758 that occupies slot 32.
            session.ZoneId == TutorialZoneId
                ? new RawPacketFrame(WorldOpcodes.ZoneActorAttrTimerNotifyS2C, BuildActorAttrTimer(session, 1890502648u, 34, 2400, 2400, 2, 22).ToByteArray())
                : new RawPacketFrame(WorldOpcodes.ZoneActorAttrTimerNotifyS2C, BuildActorAttrTimer(session, 1890502648u, 44, 2400, 2400, 32, 48).ToByteArray()),
            session.ZoneId == TutorialZoneId
                ? new RawPacketFrame(WorldOpcodes.ZoneActorAttrTimerNotifyS2C, BuildActorAttrTimer(session, 4239782034u, 32, 20000, 20000, 16, 22).ToByteArray())
                : new RawPacketFrame(WorldOpcodes.ZoneActorAttrTimerNotifyS2C, BuildActorAttrTimer(session, 4239782034u, 68, 20000, 20000, 48, 58).ToByteArray()),
            new RawPacketFrame(WorldOpcodes.ZoneActorStateLinkNotifyS2C, new ZoneActorStateLinkNotify { StateHash = 1890816116u, EntityId = session.EntityId, SlotType = 34, TargetEntityId = session.EntityId, ParentHash = 1891038500u }.ToByteArray()),
            new RawPacketFrame(WorldOpcodes.ZoneActorStateLinkNotifyS2C, new ZoneActorStateLinkNotify { StateHash = 1883457472u, EntityId = session.EntityId, SlotType = 40, TargetEntityId = session.EntityId }.ToByteArray()),
            new RawPacketFrame(WorldOpcodes.ZoneTickMarkerNotifyS2C, new ZoneTickMarkerNotify { TickId = 279, ServerTime = timestamp }.ToByteArray()),
            new RawPacketFrame(WorldOpcodes.ZoneHudFlagsNotifyS2C, new ZoneHudFlagsNotify { TickId = 279, Body = new ZoneHudFlagsBody { F1 = 5, F2 = 18, F4 = 128, F5 = 128 } }.ToByteArray()),
            new RawPacketFrame(WorldOpcodes.ZoneCurrentZoneNotifyS2C, new ZoneCurrentZoneNotify { ZoneId = ResolveWireMapId(session.ZoneId, session.X) }.ToByteArray()),
            new RawPacketFrame(WorldOpcodes.ZoneEquipmentPresetTimersS2C, BuildEquipmentPresetTimers(session).ToByteArray()),
            new RawPacketFrame(WorldOpcodes.ZoneActiveSkillBarNotifyS2C, BuildActiveSkillBar(session, unlockAll: true).ToByteArray())
        ]);

        if (session.ZoneId == TutorialZoneId)
        {
            unlockBatch.Add(new RawPacketFrame(WorldOpcodes.ZoneActorStateNotifyS2C, BuildActorControllerState(session, 1901294888u, slotType: 38u, targetEntityId: session.EntityId, lifeMode: 2, sequence: 34, includeTransform: true).ToByteArray()));
            unlockBatch.Add(new RawPacketFrame(WorldOpcodes.ZoneActorStateNotifyS2C, BuildActorControllerState(session, 1891494238u, slotType: 40u, targetEntityId: session.EntityId, lifeMode: 2, sequence: 36, includeTransform: true, stateFlagA: 162156, stateFlagB: 162156).ToByteArray()));
            unlockBatch.Add(new RawPacketFrame(WorldOpcodes.ZoneFeatureUnlockNotifyS2C, BuildFeatureUnlocks([118]).ToByteArray()));
            unlockBatch.Add(new RawPacketFrame(WorldOpcodes.ZoneInputControlNotifyS2C, ReadOnlyMemory<byte>.Empty));
            unlockBatch.Add(new RawPacketFrame(
                WorldOpcodes.ZoneQuestAcceptNotifyS2C,
                new ZoneQuestLifecycleNotify { QuestId = 7015825462339568901UL }.ToByteArray()));
            // Retail 110200.pcapng [104..107] & [130]: unlock CO_FixedQuickSlot + CO_HubMenu + initial tutorial state.
            TutorialDirector.AppendContentUnlock(unlockBatch, TutorialDirector.ContentFixedQuickSlot, now, TutorialDirector.ContentFixedQuickSlotStart);
            TutorialDirector.AppendContentUnlock(unlockBatch, TutorialDirector.ContentHubMenu, now, TutorialDirector.ContentHubMenuStart);
            unlockBatch.Add(TutorialDirector.BuildTutorialMilestoneSyncFrame(0xA2, 0x01));
        }
        else
        {
            session.CutsceneCompleted = true;
            session.ActiveCutsceneName = string.Empty;
            unlockBatch.Add(new RawPacketFrame(WorldOpcodes.ZoneActorStateRemoveNotifyS2C, new ZoneActorStateRemoveNotify
            {
                StateHash = 1891494238u,
                EntityId = session.EntityId,
                SlotType = 40u,
                TargetEntityId = session.EntityId,
                Sequence = 36,
                Flag6 = 1
            }.ToByteArray()));
            unlockBatch.Add(new RawPacketFrame(WorldOpcodes.ZoneActorStateRemoveNotifyS2C, new ZoneActorStateRemoveNotify
            {
                StateHash = 1901294888u,
                EntityId = session.EntityId,
                SlotType = 38u,
                TargetEntityId = session.EntityId,
                Sequence = 34,
                Flag6 = 1
            }.ToByteArray()));
            unlockBatch.Add(new RawPacketFrame(WorldOpcodes.ZoneFeatureUnlockNotifyS2C, BuildFeatureUnlocks(OpenWorldRetailFeatureUnlocks).ToByteArray()));
            unlockBatch.Add(new RawPacketFrame(WorldOpcodes.ZoneFeatureUnlockNotifyS2C, BuildFeatureUnlocks([148, 152, 142, 140, 120, 124, 128, 118]).ToByteArray()));
            unlockBatch.Add(new RawPacketFrame(WorldOpcodes.ZonePlayerUnlockPosNotifyS2C, new ZonePlayerUnlockPosNotify
            {
                EntityId = session.EntityId,
                Position = new WorldVector3 { X = session.X, Y = session.Y, Z = session.Z },
                Heading = session.Heading
            }.ToByteArray()));
            unlockBatch.Add(new RawPacketFrame(WorldOpcodes.ZoneInputControlNotifyS2C, new ZoneInputControlNotify { UnknownField2 = 1 }.ToByteArray()));
            unlockBatch.Add(new RawPacketFrame(WorldOpcodes.ZoneFeatureUnlockNotifyS2C, BuildFeatureUnlocks([122]).ToByteArray()));
            unlockBatch.Add(new RawPacketFrame(
                WorldOpcodes.ZoneQuestAcceptNotifyS2C,
                new ZoneQuestLifecycleNotify { QuestId = 7015827489580451970UL }.ToByteArray()));
            // Open World (20212): send full 95-entry TLContentsOpen snapshot (0x12340168, verified [45] in kastleton.pcapng)
            // and the player's own 0x12346F69 faction flags (#5=4 Player, verified [155] in kastleton.pcapng) so UE4 enables
            // F-key interaction on friendly NPCs, Waypoint Teleporters, and props.
            unlockBatch.Add(TutorialDirector.BuildOpenWorldContentsOpenSnapshot());
            unlockBatch.Add(new RawPacketFrame(
                WorldOpcodes.ZoneWeaponSwapStatsS2C,
                EquipmentAndWeaponHandler.BuildWeaponSwapStatsReply(session, session.ActiveWeaponSlot).ToByteArray()));
            unlockBatch.Add(new RawPacketFrame(
                WorldOpcodes.ZonePropStateFlagsNotifyS2C,
                BuildPlayerFlagsNotify(session.EntityId)));
            foreach (ulong guid in new[]
            {
                TutorialDirector.ContentFixedQuickSlot,
                TutorialDirector.ContentHubMenu,
                TutorialDirector.ContentPadOperation,
                TutorialDirector.ContentSkillTab,
                TutorialDirector.ContentWeaponSwap,
                TutorialDirector.ContentPolymorphMobility,
                TutorialDirector.ContentPolymorph,
                TutorialDirector.ContentWorldMap,
                TutorialDirector.ContentMiniMap,
                TutorialDirector.ContentCodex,
                TutorialDirector.ContentInventory,
                TutorialDirector.ContentCharacter
            })
            {
                TutorialDirector.AppendContentUnlock(unlockBatch, guid, now);
            }

            uint dashMorphId;
            lock (session.SyncRoot)
            {
                if (session.ActiveMorphId == 0)
                {
                    session.ActiveMorphId = 1000202u;
                }

                dashMorphId = session.ActiveMorphId;
            }

            unlockBatch.Add(new RawPacketFrame(WorldOpcodes.ZoneDashMorphEquipAckS2C, new ZoneMorphAckNotify { MorphId = dashMorphId }.ToByteArray()));
            unlockBatch.Add(new RawPacketFrame(WorldOpcodes.ZoneGlideMorphEquipAckS2C, new ZoneMorphAckNotify { MorphId = 1000402u }.ToByteArray()));
        }

        if (gameDataRepository is not null)
        {
            if (session.ZoneId != OpenWorldZoneId)
            {
                IReadOnlyList<StaticNpcSpawnEntity> npcSpawns = await gameDataRepository
                    .GetStaticNpcSpawnsByZoneAsync((int)session.ZoneId, cancellationToken)
                    .ConfigureAwait(false);
                foreach (StaticNpcSpawnEntity spawn in npcSpawns.Take(50))
            {
                NpcTemplateEntity? tmpl = await gameDataRepository
                    .GetNpcTemplateAsync(spawn.NpcId, cancellationToken)
                    .ConfigureAwait(false);
                NpcSpawnDefinition? def = null;
                gameDataRepository.CachedCatalog?.NpcSpawnsByEntity?.TryGetValue((ulong)spawn.Id, out def);
                ulong npcEntityId = def is not null
                    ? def.EntityId
                    : 26420000UL + (ulong)(Math.Abs(spawn.Id) % 100_000L);
                int npcMaxHp = def is { MaxHp: > 0 } ? def.MaxHp : (tmpl?.MaxHp > 0 ? tmpl.MaxHp : 2600);
                if (session.ZoneId == TutorialZoneId &&
                    spawn.NpcId is 2020046 or 2020048 or 20060004 or 2020050 &&
                    npcMaxHp >= 5000)
                {
                    // world_npcs.json carries a 10000 placeholder HP on un-killed Room 4 captures;
                    // normalize to retail tutorial HP (2600 for 2020050 from npcs.json, 1200 for Room 4 trash mobs).
                    npcMaxHp = tmpl is { MaxHp: > 0 and < 5000 }
                        ? tmpl.MaxHp
                        : (spawn.NpcId == 2020050 ? 2600 : 1200);
                }
                uint npcHeading = def is not null ? def.Yaw : unchecked((uint)Math.Max(0, spawn.Yaw));
                bool isHostile = ResolveNpcHostility(def, tmpl, spawn.NpcId);
                float runSpeed = def is { RunSpeed: > 0f } ? def.RunSpeed : (tmpl?.MoveSpeed > 0 ? tmpl.MoveSpeed : 400.0f);
                float walkSpeed = def is { WalkSpeed: > 0f } ? def.WalkSpeed : 220.0f;
                float aggroRangeCm = session.ZoneId == TutorialZoneId && spawn.NpcId is 2020046 or 2020048 or 20060004
                    ? 650.0f
                    : ResolveNpcAggroRangeCm(tmpl);

                var npcState = new NpcRuntimeState
                {
                    EntityId = npcEntityId,
                    NpcTemplateId = spawn.NpcId,
                    IsWireEncodedNpcId = true,
                    MaxHp = npcMaxHp,
                    Level = def is { Level: > 0 } ? def.Level : (tmpl?.Level > 0 ? tmpl.Level : 18),
                    MoveSpeed = runSpeed,
                    WalkSpeed = walkSpeed,
                    RunSpeed = runSpeed,
                    PatrolWaypoints = def?.PatrolWaypoints ?? [],
                    PatrolWaypointIndex = def is { PatrolWaypoints.Count: >= 2 } ? 1 : 0,
                    AggroRangeCm = aggroRangeCm,
                    IsHostile = isHostile,
                    HomeX = spawn.PosX,
                    HomeY = spawn.PosY,
                    HomeZ = spawn.PosZ,
                    HomeHeading = npcHeading,
                    CurrentHp = npcMaxHp,
                    X = spawn.PosX,
                    Y = spawn.PosY,
                    Z = spawn.PosZ,
                    Heading = npcHeading
                };

                bool deferTutorialBoss = session.ZoneId == TutorialZoneId &&
                                         isHostile &&
                                         spawn.NpcId != 2020018;

                bool isDuplicateSpawn = false;
                lock (session.SyncRoot)
                {
                    // Deduplicate identical-spot spawns merged from multiple retail captures (e.g. Boss 3 20060008
                    // appears as both 25932444 and 26532768 at (-865212.44, 638857.44) in world_npcs.json).
                    foreach (NpcRuntimeState existing in session.SpawnedNpcs.Values.Concat(session.DeferredTutorialNpcs.Values))
                    {
                        if (existing.NpcTemplateId == spawn.NpcId)
                        {
                            float ddx = existing.HomeX - spawn.PosX;
                            float ddy = existing.HomeY - spawn.PosY;
                            if (((ddx * ddx) + (ddy * ddy)) <= 100.0f * 100.0f)
                            {
                                isDuplicateSpawn = true;
                                break;
                            }
                        }
                    }

                    if (!isDuplicateSpawn)
                    {
                        if (deferTutorialBoss)
                        {
                            session.DeferredTutorialNpcs[npcEntityId] = npcState;
                        }
                        else
                        {
                            session.SpawnedNpcs[npcEntityId] = npcState;
                            if (spawn.NpcId == 2020018 || (session.PrimaryCombatNpcEntityId == 0 && isHostile))
                            {
                                session.PrimaryCombatNpcEntityId = npcEntityId;
                            }
                        }
                    }
                }

                if (isDuplicateSpawn)
                {
                    continue;
                }

                if (!deferTutorialBoss)
                {
                    unlockBatch.Add(new RawPacketFrame(WorldOpcodes.ZoneNpcSpawnNotifyS2C, BuildNpcSpawnNotify(npcState).ToByteArray()));
                }
            }
            }

            if (session.ZoneId == OpenWorldZoneId)
            {
                lock (session.SyncRoot)
                {
                    TryStreamNearbyOpenWorldHubsLocked(session, gameDataRepository, unlockBatch);
                }
            }
        }

        unlockBatch.Add(new RawPacketFrame(WorldOpcodes.ZoneReadySubAck18S2C, ReadOnlyMemory<byte>.Empty));
        unlockBatch.Add(new RawPacketFrame(WorldOpcodes.ZoneReadySubAck19S2C, ReadOnlyMemory<byte>.Empty));
        unlockBatch.Add(new RawPacketFrame(WorldOpcodes.ZoneReadyAck20S2C, ReadOnlyMemory<byte>.Empty));

        outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.Lz4BatchS2C, Lz4BlockCodec.EncodeBatchedFrames([.. unlockBatch])));
    }

    public async Task<NpcRuntimeState?> SpawnCatalogNpcAsync(
        WorldSessionState session,
        int npcId,
        float x,
        float y,
        float z,
        bool? hostileOverride,
        ChannelWriter<RawPacketFrame> outboundWriter,
        CancellationToken cancellationToken)
    {
        if (gameDataRepository is null)
        {
            return null;
        }

        NpcTemplateEntity? tmpl = await gameDataRepository
            .GetNpcTemplateAsync(npcId, cancellationToken)
            .ConfigureAwait(false);
        if (tmpl is null)
        {
            return null;
        }

        ulong entityId = 26900000UL + (ulong)(Random.Shared.Next(1, 900_000));
        int maxHp = tmpl.MaxHp > 0 ? tmpl.MaxHp : 2600;
        float runSpeed = tmpl.MoveSpeed > 0 ? tmpl.MoveSpeed : 400.0f;
        bool isHostile = hostileOverride ?? ResolveNpcHostility(null, tmpl, npcId);
        uint heading = session.Heading;

        NpcRuntimeState npcState;
        lock (session.SyncRoot)
        {
            while (session.SpawnedNpcs.ContainsKey(entityId))
            {
                entityId++;
            }

            npcState = new NpcRuntimeState
            {
                EntityId = entityId,
                NpcTemplateId = npcId,
                MaxHp = maxHp,
                Level = tmpl.Level > 0 ? tmpl.Level : 1,
                MoveSpeed = runSpeed,
                WalkSpeed = 220.0f,
                RunSpeed = runSpeed,
                AggroRangeCm = ResolveNpcAggroRangeCm(tmpl),
                IsHostile = isHostile,
                HomeX = x,
                HomeY = y,
                HomeZ = z,
                HomeHeading = heading,
                CurrentHp = maxHp,
                X = x,
                Y = y,
                Z = z,
                Heading = heading
            };

            session.SpawnedNpcs[entityId] = npcState;
        }

        List<RawPacketFrame> batch =
        [
            new RawPacketFrame(WorldOpcodes.ZoneNpcSpawnNotifyS2C, BuildNpcSpawnNotify(npcState).ToByteArray())
        ];
        if (!npcState.IsHostile)
        {
            batch.Add(new RawPacketFrame(
                WorldOpcodes.ZonePropStateFlagsNotifyS2C,
                BuildFriendlyNpcFlagsNotify(npcState.EntityId, isTalandre: npcState.X > -350_000.0f)));
        }

        outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.Lz4BatchS2C, Lz4BlockCodec.EncodeBatchedFrames(batch.ToArray())));
        return npcState;
    }

    public async Task<int> RespawnZoneNpcsAsync(
        WorldSessionState session,
        List<RawPacketFrame> batch,
        CancellationToken cancellationToken)
    {
        lock (session.SyncRoot)
        {
            foreach (NpcRuntimeState existing in session.SpawnedNpcs.Values)
            {
                batch.Add(new RawPacketFrame(
                    WorldOpcodes.ZoneEntityDespawnNotifyS2C,
                    new ZoneEntityDespawnNotify { EntityId = existing.EntityId, Reason2 = 1 }.ToByteArray()));
            }

            session.SpawnedNpcs.Clear();
            session.RespawningNpcs.Clear();
            session.PendingCorpseDespawns.Clear();
            session.PendingPlayerHits.Clear();
            session.DefeatedTutorialNpcTemplates.Clear();
            session.PrimaryCombatNpcEntityId = 0;
            session.CurrentTargetEntityId = 0;
        }

        if (gameDataRepository is null)
        {
            return 0;
        }

        IReadOnlyList<StaticNpcSpawnEntity> npcSpawns = await gameDataRepository
            .GetStaticNpcSpawnsByZoneAsync((int)session.ZoneId, cancellationToken)
            .ConfigureAwait(false);
        int spawnedCount = 0;
        foreach (StaticNpcSpawnEntity spawn in npcSpawns.Take(50))
        {
            NpcTemplateEntity? tmpl = await gameDataRepository
                .GetNpcTemplateAsync(spawn.NpcId, cancellationToken)
                .ConfigureAwait(false);
            ulong npcEntityId = 26420000UL + (ulong)(Math.Abs(spawn.Id) % 100_000L);
            int npcMaxHp = tmpl?.MaxHp > 0 ? tmpl.MaxHp : 2600;
            uint npcHeading = unchecked((uint)Math.Max(0, spawn.Yaw));
            bool isHostile = ResolveNpcHostility(null, tmpl, spawn.NpcId);

            var npcState = new NpcRuntimeState
            {
                EntityId = npcEntityId,
                NpcTemplateId = spawn.NpcId,
                IsWireEncodedNpcId = true,
                MaxHp = npcMaxHp,
                Level = tmpl?.Level > 0 ? tmpl.Level : 18,
                MoveSpeed = tmpl?.MoveSpeed > 0 ? tmpl.MoveSpeed : 400.0f,
                AggroRangeCm = ResolveNpcAggroRangeCm(tmpl),
                IsHostile = isHostile,
                HomeX = spawn.PosX,
                HomeY = spawn.PosY,
                HomeZ = spawn.PosZ,
                HomeHeading = npcHeading,
                CurrentHp = npcMaxHp,
                X = spawn.PosX,
                Y = spawn.PosY,
                Z = spawn.PosZ,
                Heading = npcHeading
            };

            lock (session.SyncRoot)
            {
                session.SpawnedNpcs[npcEntityId] = npcState;
                if (spawn.NpcId == 2020018 || (session.PrimaryCombatNpcEntityId == 0 && isHostile))
                {
                    session.PrimaryCombatNpcEntityId = npcEntityId;
                }
            }

            batch.Add(new RawPacketFrame(WorldOpcodes.ZoneNpcSpawnNotifyS2C, BuildNpcSpawnNotify(npcState).ToByteArray()));
            spawnedCount++;
        }

        return spawnedCount;
    }

    private async ValueTask<bool> HandleCutsceneFinishAsync(
        WorldSessionState session,
        ChannelWriter<RawPacketFrame> outboundWriter,
        CancellationToken cancellationToken)
    {
        if (session.ZoneId != TutorialZoneId)
        {
            session.CutsceneCompleted = true;
            session.ActiveCutsceneName = string.Empty;
            RawPacketFrame[] owFinishBatch =
            [
                new RawPacketFrame(WorldOpcodes.ZoneInputControlNotifyS2C, new ZoneInputControlNotify { UnknownField2 = 1 }.ToByteArray()),
                new RawPacketFrame(WorldOpcodes.ZoneActiveSkillBarNotifyS2C, BuildActiveSkillBar(session, unlockAll: true).ToByteArray())
            ];
            outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.Lz4BatchS2C, Lz4BlockCodec.EncodeBatchedFrames(owFinishBatch)));
            return true;
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        var timestamp = new GateTimestamp
        {
            Seconds = now.ToUnixTimeSeconds(),
            Nanos = (int)((now.Ticks % TimeSpan.TicksPerSecond) * 100)
        };

        // Handle mid-tutorial ("SNR_FI_CS_20_MeetYan") and final tutorial ("SNR_FI_CS_05_Barrack_B") cutscenes verified from 231357.pcapng.
        if (session.CutsceneCompleted)
        {
            if (string.Equals(session.ActiveCutsceneName, "SNR_FI_CS_20_MeetYan", StringComparison.Ordinal) &&
                session.ZoneId == TutorialZoneId)
            {
                session.ActiveCutsceneName = string.Empty;
                session.TutorialStage = 6;
                const ulong CutscenePropId = 26683464UL;
                WorldObjectRecord? cutsceneProp = _tutorialDirector.ResolveWorldObject(CutscenePropId);
                List<RawPacketFrame> bossEndBatch =
                [
                    new RawPacketFrame(WorldOpcodes.ZoneCutsceneStopNotifyS2C, new ZoneCutsceneStopNotify { CutsceneName = "SNR_FI_CS_20_MeetYan" }.ToByteArray()),
                    new RawPacketFrame(WorldOpcodes.ZoneInputControlNotifyS2C, new ZoneInputControlNotify { UnknownField2 = 1 }.ToByteArray()),
                    new RawPacketFrame(
                        WorldOpcodes.ZoneQuestCompleteNotifyS2C,
                        new ZoneQuestLifecycleNotify { QuestId = 7015825462339568901UL }.ToByteArray()),
                    new RawPacketFrame(WorldOpcodes.ZonePropDespawnNotifyS2C, new ZonePropDespawnNotify { PropEntityId = CutscenePropId, Reason = 1 }.ToByteArray()),
                    new RawPacketFrame(WorldOpcodes.ZonePropDespawnNotifyS2C, new ZonePropDespawnNotify { PropEntityId = 26492560UL, Reason = 1 }.ToByteArray()),
                    new RawPacketFrame(WorldOpcodes.ZonePropDespawnNotifyS2C, new ZonePropDespawnNotify { PropEntityId = 26489224UL, Reason = 1 }.ToByteArray())
                ];
                lock (session.SyncRoot)
                {
                    foreach (NpcRuntimeState boss in session.SpawnedNpcs.Values.Where(n => n.NpcTemplateId is 2020016 or 20060016))
                    {
                        bossEndBatch.Add(new RawPacketFrame(
                            WorldOpcodes.ZoneEntityDespawnNotifyS2C,
                            new ZoneEntityDespawnNotify { EntityId = boss.EntityId, Reason2 = 1 }.ToByteArray()));
                    }
                }

                outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.Lz4BatchS2C, Lz4BlockCodec.EncodeBatchedFrames([.. bossEndBatch])));
                await TriggerMapTransitionAsync(session, OpenWorldZoneId, outboundWriter, cancellationToken).ConfigureAwait(false);
                logger.LogInformation(
                    "World [C2S] CutsceneFinish (SNR_FI_CS_20_MeetYan, Prop={PropId} [{Category}]) -> persisted & teleported to Open World zone {ZoneId} on session {SessionId}.",
                    CutscenePropId,
                    cutsceneProp?.Category ?? "fallback",
                    OpenWorldZoneId,
                    session.SessionId);
                return true;
            }

            if ((string.Equals(session.ActiveCutsceneName, "SNR_FI_CS_05_Barrack_B", StringComparison.Ordinal) ||
                 session.TutorialStage >= 5) &&
                session.ZoneId == TutorialZoneId)
            {
                session.ActiveCutsceneName = string.Empty;
                session.TutorialStage = 6;
                RawPacketFrame[] barrackFinishBatch =
                [
                    new RawPacketFrame(WorldOpcodes.ZoneCutsceneStopNotifyS2C, new ZoneCutsceneStopNotify { CutsceneName = "SNR_FI_CS_05_Barrack_B" }.ToByteArray()),
                    new RawPacketFrame(WorldOpcodes.ZoneInputControlNotifyS2C, new ZoneInputControlNotify { UnknownField2 = 1 }.ToByteArray()),
                    new RawPacketFrame(
                        WorldOpcodes.ZoneQuestCompleteNotifyS2C,
                        new ZoneQuestLifecycleNotify { QuestId = 7015825462339568901UL }.ToByteArray()),
                    new RawPacketFrame(WorldOpcodes.ZonePropDespawnNotifyS2C, new ZonePropDespawnNotify { PropEntityId = 26683464UL, Reason = 1 }.ToByteArray()),
                    new RawPacketFrame(WorldOpcodes.ZonePropDespawnNotifyS2C, new ZonePropDespawnNotify { PropEntityId = 26492560UL, Reason = 1 }.ToByteArray()),
                    new RawPacketFrame(WorldOpcodes.ZonePropDespawnNotifyS2C, new ZonePropDespawnNotify { PropEntityId = 26489224UL, Reason = 1 }.ToByteArray())
                ];
                outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.Lz4BatchS2C, Lz4BlockCodec.EncodeBatchedFrames(barrackFinishBatch)));
                await TriggerMapTransitionAsync(session, OpenWorldZoneId, outboundWriter, cancellationToken).ConfigureAwait(false);
                return true;
            }

            // Always emit input-control unlock on any cutscene skip/finish so player controls never freeze.
            outboundWriter.TryWrite(new RawPacketFrame(
                WorldOpcodes.ZoneInputControlNotifyS2C,
                new ZoneInputControlNotify { UnknownField2 = 1 }.ToByteArray()));
            return true;
        }

        session.CutsceneCompleted = true;
        session.ActiveCutsceneName = string.Empty;

        List<RawPacketFrame> finishBatch =
        [
            new RawPacketFrame(
                WorldOpcodes.ZonePlayerUnlockPosNotifyS2C,
                new ZonePlayerUnlockPosNotify
                {
                    EntityId = session.EntityId,
                    Position = new WorldVector3 { X = session.X, Y = session.Y, Z = session.Z },
                    Heading = session.Heading
                }.ToByteArray()),
            new RawPacketFrame(WorldOpcodes.ZoneCutsceneStopNotifyS2C, new ZoneCutsceneStopNotify { CutsceneName = "SNR_FI_CS_01_Nightmare" }.ToByteArray()),
            new RawPacketFrame(WorldOpcodes.ZoneInputControlNotifyS2C, new ZoneInputControlNotify { UnknownField2 = 1 }.ToByteArray()),
            new RawPacketFrame(WorldOpcodes.ZoneActiveSkillBarNotifyS2C, BuildActiveSkillBar(session, unlockAll: true).ToByteArray()),
            new RawPacketFrame(WorldOpcodes.ZoneFeatureUnlockNotifyS2C, BuildFeatureUnlocks([148, 152, 142, 140, 120, 124, 128, 118]).ToByteArray()),
            new RawPacketFrame(WorldOpcodes.ZoneTutorialStepNotifyS2C, _tutorialDirector.BuildTutorialStepNotify("1_Tutorial_FI_Combat_00").ToByteArray()),
            // Retail 231357.pcapng [104] & 110200.pcapng [103]: illuminate Nightmare FogWall on Zone 20202 start.
            TutorialDirector.BuildLevelSequenceStartFrame(TutorialDirector.NightmareWallLightSequence, DateTimeOffset.UtcNow),
            // Unlock WASD locomotion immediately on tutorial start (1_Tutorial_FI_Combat_00 alone restricts WASD client-side until 2_Tutorial_FI_Move_00).
            new RawPacketFrame(WorldOpcodes.ZoneTutorialStepNotifyS2C, _tutorialDirector.BuildTutorialStepNotify("2_Tutorial_FI_Move_00").ToByteArray()),
            new RawPacketFrame(WorldOpcodes.ZoneFeatureUnlockNotifyS2C, BuildFeatureUnlocks([122]).ToByteArray()),
            new RawPacketFrame(WorldOpcodes.ZonePlayerStatsUpdateS2C, BuildStatsDeltaVitalsC(session).ToByteArray()),
            new RawPacketFrame(
                WorldOpcodes.ZoneActorStateRemoveNotifyS2C,
                new ZoneActorStateRemoveNotify
                {
                    StateHash = 1891494238u,
                    EntityId = session.EntityId,
                    SlotType = 40u,
                    TargetEntityId = session.EntityId,
                    Sequence = 36,
                    Flag6 = 1
                }.ToByteArray()),
            new RawPacketFrame(
                WorldOpcodes.ZoneActorStateRemoveNotifyS2C,
                new ZoneActorStateRemoveNotify
                {
                    StateHash = 1901294888u,
                    EntityId = session.EntityId,
                    SlotType = 38u,
                    TargetEntityId = session.EntityId,
                    Sequence = 34,
                    Flag6 = 1
                }.ToByteArray()),
            new RawPacketFrame(WorldOpcodes.ZoneActorStateNotifyS2C, BuildActorControllerState(session, 1895180990u, slotType: 44u, targetEntityId: session.EntityId, lifeMode: 2, sequence: 44, includeTransform: false).ToByteArray()),
            new RawPacketFrame(WorldOpcodes.ZoneTargetRelationNotifyS2C, new ZoneTargetRelationNotify { EntityId = session.EntityId, Flag2 = 2 }.ToByteArray())
        ];
        // Retail 110200.pcapng [210..211]: unlock CO_PadOperation (HUD Key Guide) when opening cutscene finishes.
        TutorialDirector.AppendContentUnlock(finishBatch, TutorialDirector.ContentPadOperation, DateTimeOffset.UtcNow, TutorialDirector.ContentPadOperationStart);

        if (session.SpawnedNpcs.TryGetValue(session.PrimaryCombatNpcEntityId, out NpcRuntimeState? npc))
        {
            // Verified 110200.pcapng [36]: immediately step Boss 1 (2020018) forward onto the cave floor
            // (-856186.81, 630580.62, -51090.0) facing the player so UE4 activates its movement/LOS capsule
            // and never reports "Target is out of line of sight" on frame 0.
            if (npc.NpcTemplateId == 2020018)
            {
                lock (session.SyncRoot)
                {
                    npc.X = -856186.81f;
                    npc.Y = 630580.62f;
                    npc.Z = -51090.0f;
                    npc.Heading = ComputeWireHeading(session.X - npc.X, session.Y - npc.Y);
                    npc.IsAggroed = true;
                }
            }

            finishBatch.Add(new RawPacketFrame(
                WorldOpcodes.ZoneTargetSelectNotifyS2C,
                new ZoneTargetSelectNotify
                {
                    SourceEntityId = npc.EntityId,
                    TargetEntityId = session.EntityId,
                    Mode3 = 2,
                    OwnerEntityId = 1,
                    Mode5 = 2
                }.ToByteArray()));
            finishBatch.Add(new RawPacketFrame(
                WorldOpcodes.ZoneTargetRelationNotifyS2C,
                new ZoneTargetRelationNotify
                {
                    EntityId = npc.EntityId,
                    Flag2 = 2
                }.ToByteArray()));
            finishBatch.Add(new RawPacketFrame(
                WorldOpcodes.ZoneNpcMoveToNotifyS2C,
                new ZoneNpcMoveToNotify
                {
                    EntityId = npc.EntityId,
                    Transform = new WorldTransform
                    {
                        Position = new WorldVector3 { X = npc.X, Y = npc.Y, Z = npc.Z },
                        Heading = npc.Heading
                    }
                }.ToByteArray()));

            lock (session.SyncRoot)
            {
                npc.IsAggroed = true;
                npc.PendingHitAtUtc = null;
                npc.NextMoveUtc = now.AddMilliseconds(300);
                npc.NextAttackUtc = now.AddMilliseconds(1600);
            }
        }

        outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.Lz4BatchS2C, Lz4BlockCodec.EncodeBatchedFrames([.. finishBatch])));
        logger.LogInformation(
            "World [C2S] CutsceneFinish (0x{Opcode:X8}) -> [S2C] PostCutsceneUnlock + CombatActivation (TargetNpc={TargetNpc}) on session {SessionId}.",
            WorldOpcodes.ZoneCutsceneFinishC2S,
            session.PrimaryCombatNpcEntityId,
            session.SessionId);
        return true;
    }

    private bool HandleTutorialPromptClose(
        WorldSessionState session,
        ChannelWriter<RawPacketFrame> outboundWriter)
    {
        if (session.ZoneId != TutorialZoneId)
        {
            RawPacketFrame[] owPromptBatch =
            [
                new RawPacketFrame(WorldOpcodes.ZoneInputControlNotifyS2C, new ZoneInputControlNotify { UnknownField2 = 1 }.ToByteArray()),
                new RawPacketFrame(WorldOpcodes.ZoneActiveSkillBarNotifyS2C, BuildActiveSkillBar(session, unlockAll: true, hotbarOnly: true).ToByteArray()),
                new RawPacketFrame(
                    WorldOpcodes.ZoneFeatureUnlockNotifyS2C,
                    EquipmentAndWeaponHandler.BuildFeatureCooldownSnapshot(session, EquipmentAndWeaponHandler.HotbarCooldownFeatureIds, DateTimeOffset.UtcNow).ToByteArray())
            ];
            outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.Lz4BatchS2C, Lz4BlockCodec.EncodeBatchedFrames(owPromptBatch)));
            return true;
        }

        string[] prompts =
        [
            "CD_Tutorial_DefenceAction_001",
            "CD_Tutorial_DashPolymorph_001",
            "CD_Tutorial_PCName_001",
            "CD_Tutorial_Map_001"
        ];

        int idx = Math.Clamp(session.TutorialPromptIndex, 0, prompts.Length - 1);
        string codexId = prompts[idx];
        session.TutorialPromptIndex++;
        session.Room2CodexUnlockFallbackUtc = null;

        DateTimeOffset promptNow = DateTimeOffset.UtcNow;
        List<RawPacketFrame> batch =
        [
            new RawPacketFrame(WorldOpcodes.ZoneInputControlNotifyS2C, new ZoneInputControlNotify { UnknownField2 = 1 }.ToByteArray()),
            // Retail 110200.pcapng [521..525] / S2C [414]: re-emit 10-entry 0x12346878 + 0x12346F72
            // so Basic 'E' (1897506892 -> 1895908316, #3=1) + RMB Valiant Brawl (1897769536 -> 1912351328)
            // + Q Defense Block (1926432504 -> 1936926228) unlock cleanly on Boss 2.
            new RawPacketFrame(
                WorldOpcodes.ZoneActiveSkillBarNotifyS2C,
                BuildActiveSkillBar(session, unlockAll: true, hotbarOnly: true).ToByteArray()),
            new RawPacketFrame(
                WorldOpcodes.ZoneFeatureUnlockNotifyS2C,
                EquipmentAndWeaponHandler.BuildFeatureCooldownSnapshot(session, EquipmentAndWeaponHandler.HotbarCooldownFeatureIds, promptNow).ToByteArray()),
            new RawPacketFrame(WorldOpcodes.ZoneCodexDialogNotifyS2C, new ZoneCodexDialogNotify { CodexId = codexId }.ToByteArray())
        ];

        if (idx == 0)
        {
            // Retail 110200.pcapng [526..529]: unlock CO_Skill (MainMenuSkill / Skills Tab 'K') on CD_Tutorial_DefenceAction_001 completion.
            TutorialDirector.AppendSkillsTabUnlock(batch, promptNow);
        }
        else if (idx == 1)
        {
            // Retail 231357.pcapng [1448..1456]: on CD_Tutorial_DashPolymorph_001 close, unlock CO_PolymorphMobility,
            // equip Dash/Glide morphs, and immediately apply 0x12346FD7 + 0x12346F36 (1000202u Dash Wolf capsule).
            session.ActiveMorphId = 1000202u;
            session.IsMorphed = true;
            session.MoveSpeed = 1000.0f;
            var physics = new ZoneMorphPhysicsBlock
            {
                SpeedScale = new ZoneMorphFloatVal { Value = 1.35f },
                HeightScale = new ZoneMorphFloatVal { Value = 1.0f }
            };
            TutorialDirector.AppendContentUnlock(batch, TutorialDirector.ContentPolymorphMobility, promptNow, TutorialDirector.ContentPolymorphMobilityStart);
            TutorialDirector.AppendContentUnlock(batch, TutorialDirector.ContentPolymorph, promptNow);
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
                WorldOpcodes.ZoneMorphPhysicsNotifyS2C,
                new ZoneMorphPhysicsNotify { Physics = physics }.ToByteArray()));
            batch.Add(new RawPacketFrame(
                WorldOpcodes.ZoneMorphTransformNotifyS2C,
                new ZoneMorphTransformNotify
                {
                    EntityId = session.EntityId,
                    MorphId = 1000202u,
                    Flag6 = 1,
                    Physics = physics
                }.ToByteArray()));
            batch.Add(new RawPacketFrame(WorldOpcodes.ZoneGlideMorphEquipAckS2C, new ZoneMorphAckNotify { MorphId = 1000402u }.ToByteArray()));
            batch.Add(new RawPacketFrame(WorldOpcodes.ZoneDashMorphEquipAckS2C, new ZoneMorphAckNotify { MorphId = 1000202u }.ToByteArray()));
        }
        else if (idx == 3 && session.ZoneId == TutorialZoneId)
        {
            // After CD_Tutorial_Map_001, unlock CO_WorldMap + CO_MiniMap and trigger final tutorial cutscene SNR_FI_CS_05_Barrack_B -> 20212 transition (231357.pcapng [3001]).
            TutorialDirector.AppendContentUnlock(batch, TutorialDirector.ContentWorldMap, promptNow);
            TutorialDirector.AppendContentUnlock(batch, TutorialDirector.ContentMiniMap, promptNow);
            session.ActiveCutsceneName = "SNR_FI_CS_05_Barrack_B";
            DateTimeOffset now = DateTimeOffset.UtcNow;
            batch.Add(new RawPacketFrame(
                WorldOpcodes.ZoneCutsceneStartNotifyS2C,
                new ZoneCutsceneStartNotify
                {
                    Body = new ZoneCutsceneStartBody
                    {
                        CutsceneName = "SNR_FI_CS_05_Barrack_B",
                        Position = ToWorldVector3(ResolveSafeSpawn(OpenWorldZoneId)),
                        Heading = 109700u,
                        ExtraTag = "None",
                        ServerTime = new GateTimestamp
                        {
                            Seconds = now.ToUnixTimeSeconds(),
                            Nanos = (int)((now.Ticks % TimeSpan.TicksPerSecond) * 100)
                        },
                        Flag6 = 1
                    }
                }.ToByteArray()));
        }

        outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.Lz4BatchS2C, Lz4BlockCodec.EncodeBatchedFrames([.. batch])));
        logger.LogInformation(
            "World [C2S] TutorialPromptClose (0x{Opcode:X8}) -> [S2C] Codex={CodexId} (Idx={Idx}) on session {SessionId}.",
            WorldOpcodes.ZoneTutorialPromptCloseC2S,
            codexId,
            idx,
            session.SessionId);
        return true;
    }


    private async ValueTask<bool> HandleZoneNameCheckAsync(
        WorldSessionState session,
        ReadOnlyMemory<byte> payload,
        ChannelWriter<RawPacketFrame> outboundWriter,
        CancellationToken cancellationToken)
    {
        // TODO: Unverified wire field — post-0x12347F6F C2S payloads are stream-encrypted; parse plaintext if unencrypted.
        if (TryParseProto(payload.Span, ZoneNameCheckRequest.Parser, out ZoneNameCheckRequest? req) &&
            !string.IsNullOrWhiteSpace(req.CharacterName))
        {
            bool available = await characterRepository
                .IsNameAvailableAsync(session.WorldCode, req.CharacterName, cancellationToken)
                .ConfigureAwait(false);
            var response = new ZoneNameCheckResponse
            {
                CharacterName = req.CharacterName,
                ErrorCode = available ? 0 : 7
            };
            outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.ZoneNameCheckResponseS2C, response.ToByteArray()));
            logger.LogInformation(
                "World [C2S] ZoneNameCheck (0x{Req:X8}, Name={Name}, Available={Available}) -> [S2C] 0x{Res:X8} on session {SessionId}.",
                WorldOpcodes.ZoneNameCheckRequestC2S,
                req.CharacterName,
                available,
                WorldOpcodes.ZoneNameCheckResponseS2C,
                session.SessionId);
        }
        else
        {
            // Stream-encrypted C2S payload: acknowledge availability using the session's current name so the tutorial naming dialog never hangs.
            var fallback = new ZoneNameCheckResponse
            {
                CharacterName = session.CharacterName,
                ErrorCode = 0
            };
            outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.ZoneNameCheckResponseS2C, fallback.ToByteArray()));
            logger.LogDebug(
                "World [C2S] ZoneNameCheck (0x{Req:X8}, encrypted {Len}B) -> [S2C] 0x{Res:X8} (Available=True, Name={Name}) on session {SessionId}.",
                WorldOpcodes.ZoneNameCheckRequestC2S,
                payload.Length,
                WorldOpcodes.ZoneNameCheckResponseS2C,
                session.CharacterName,
                session.SessionId);
        }

        return true;
    }

    private async ValueTask<bool> HandleZoneNameConfirmAsync(
        WorldSessionState session,
        ReadOnlyMemory<byte> payload,
        ChannelWriter<RawPacketFrame> outboundWriter,
        CancellationToken cancellationToken)
    {
        // TODO: Unverified wire field — post-0x12347F6F C2S payloads are stream-encrypted; parse plaintext if unencrypted.
        if (TryParseProto(payload.Span, ZoneCharacterNameConfirmRequest.Parser, out ZoneCharacterNameConfirmRequest? req) &&
            !string.IsNullOrWhiteSpace(req.CharacterName))
        {
            session.CharacterName = req.CharacterName.Trim();
            await characterRepository
                .UpdateCharacterNameAsync(session.CharacterId, session.CharacterName, cancellationToken)
                .ConfigureAwait(false);

            var response = new ZoneCharacterNameConfirmResponse
            {
                CharacterName = session.CharacterName,
                UnknownField4 = 1
            };
            outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.ZoneNameConfirmResponseS2C, response.ToByteArray()));
            logger.LogInformation(
                "World [C2S] ZoneNameConfirm (0x{Req:X8}, Name={Name}) -> [S2C] 0x{Res:X8} on session {SessionId}.",
                WorldOpcodes.ZoneNameConfirmRequestC2S,
                session.CharacterName,
                WorldOpcodes.ZoneNameConfirmResponseS2C,
                session.SessionId);
        }
        else
        {
            // Stream-encrypted C2S payload: confirm with the session's current name so tutorial progression continues cleanly.
            var fallback = new ZoneCharacterNameConfirmResponse
            {
                CharacterName = session.CharacterName,
                UnknownField4 = 1
            };
            outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.ZoneNameConfirmResponseS2C, fallback.ToByteArray()));
            logger.LogDebug(
                "World [C2S] ZoneNameConfirm (0x{Req:X8}, encrypted {Len}B) -> [S2C] 0x{Res:X8} (Name={Name}) on session {SessionId}.",
                WorldOpcodes.ZoneNameConfirmRequestC2S,
                payload.Length,
                WorldOpcodes.ZoneNameConfirmResponseS2C,
                session.CharacterName,
                session.SessionId);
        }

        return true;
    }

    /// <summary>
    /// Restores full HP/MP and teleports the character to the verified safe respawn point for the current zone.
    /// // TODO: Unverified wire field — wire [C2S] resurrection request opcode awaits capture; any unknown C2S opcode logs hex cleanly.
    /// </summary>
    public async ValueTask RespawnAtSafePlaceAsync(
        WorldSessionState session,
        ChannelWriter<RawPacketFrame> outboundWriter,
        CancellationToken cancellationToken)
    {
        uint safeZoneId = session.ZoneId == OpenWorldZoneId ? OpenWorldZoneId : TutorialZoneId;
        ZoneTemplateRecord? zoneRecord = gameDataRepository is not null &&
            gameDataRepository.Zones.TryGetValue((int)safeZoneId, out ZoneTemplateRecord? zr) &&
            (zr.PosX != 0f || zr.PosY != 0f || zr.PosZ != 0f)
            ? zr
            : null;
        ZoneSafePointEntity? safePoint = gameDataRepository is not null
            ? await gameDataRepository.GetDefaultSafePointAsync((int)safeZoneId, cancellationToken).ConfigureAwait(false)
            : null;
        float safeX = zoneRecord?.PosX ?? safePoint?.PosX ?? (safeZoneId == TutorialZoneId ? TutorialSpawn.X : OpenWorldSpawn.X);
        float safeY = zoneRecord?.PosY ?? safePoint?.PosY ?? (safeZoneId == TutorialZoneId ? TutorialSpawn.Y : OpenWorldSpawn.Y);
        float safeZ = zoneRecord?.PosZ ?? safePoint?.PosZ ?? (safeZoneId == TutorialZoneId ? TutorialSpawn.Z : OpenWorldSpawn.Z);
        uint safeHeading = zoneRecord is { Yaw: > 0 }
            ? (uint)zoneRecord.Yaw
            : safePoint is { Yaw: > 0 } ? (uint)safePoint.Yaw : 37864u;

        float curX;
        float curY;
        lock (session.SyncRoot)
        {
            curX = session.HasPlaintextPosition ? session.X : session.AnchorX;
            curY = session.HasPlaintextPosition ? session.Y : session.AnchorY;
        }

        if (safeZoneId == OpenWorldZoneId &&
            LibertyCore.World.OpenWorld.OpenWorldRpgService.TryResolveNearestSafeWaypoint(
                gameDataRepository, curX, curY, safeX, safeY, safeZ, out TeleportTemplateRecord? wp) &&
            wp is not null)
        {
            safeX = wp.PosX;
            safeY = wp.PosY;
            safeZ = wp.PosZ;
        }

        lock (session.SyncRoot)
        {
            session.ZoneId = safeZoneId;
            session.X = safeX;
            session.Y = safeY;
            session.Z = safeZ;
            session.AnchorX = safeX;
            session.AnchorY = safeY;
            session.AnchorZ = safeZ;
            session.HasPlaintextPosition = true;
            session.Heading = safeHeading;
            session.CurrentHp = session.MaxHp > 0 ? session.MaxHp : 5562;
            session.MaxHp = session.MaxHp > 0 ? session.MaxHp : 5562;
            session.CurrentMp = session.MaxMp > 0 ? session.MaxMp : 3000;
            session.MaxMp = session.MaxMp > 0 ? session.MaxMp : 3000;
            session.CurrentStamina = session.MaxStamina > 0 ? session.MaxStamina : 200;
            session.ActiveAbnormals.Clear();
            session.PendingPlayerHits.Clear();
            session.PendingCastEndAtUtc = null;
            session.ActionLockUntilUtc = DateTimeOffset.MinValue;
            session.CurrentTargetEntityId = 0;
            session.InCombatStance = false;
            session.AutoAttackEngaged = false;
            session.AutoAttackBlockedUntilUtc = DateTimeOffset.MinValue;
            session.IsMorphed = false;
            session.MoveSpeed = 600.0f;
            if (safeZoneId != TutorialZoneId)
            {
                session.CutsceneCompleted = true;
                session.ActiveCutsceneName = string.Empty;
            }
        }

        await characterRepository
            .UpdateCharacterPositionAsync(session.CharacterId, (int)safeZoneId, safeX, safeY, safeZ, cancellationToken)
            .ConfigureAwait(false);
        await characterRepository
            .UpdateCharacterVitalsAsync(session.CharacterId, session.CurrentHp, session.MaxHp, session.CurrentMp, session.MaxMp, cancellationToken)
            .ConfigureAwait(false);

        DateTimeOffset now = DateTimeOffset.UtcNow;
        var timestamp = new GateTimestamp
        {
            Seconds = now.ToUnixTimeSeconds(),
            Nanos = (int)((now.Ticks % TimeSpan.TicksPerSecond) * 100)
        };

        var actorState = new ZoneActorStateNotify
        {
            StateHash = 1803970572u,
            EntityId = session.EntityId,
            SlotType = 2u,
            TargetEntityId = session.EntityId,
            StateFlagA = 1,
            StateFlagB = 1,
            LifeMode = 2,
            Transform = new WorldTransform
            {
                Position = new WorldVector3 { X = safeX, Y = safeY, Z = safeZ },
                Heading = safeHeading
            },
            Sequence = (int)++session.MoveSequence,
            ActorFlags = 2
        };

        uint safeWireMapId = ResolveWireMapId(safeZoneId, safeX);
        var mapEnter = new ZoneMapEnterNotify
        {
            ZoneId = safeWireMapId,
            Position = new WorldVector3 { X = safeX, Y = safeY, Z = safeZ },
            InstanceGuid = 0x2826000000000000UL | safeWireMapId,
            PreviousZoneId = ResolveWireMapId(session.ZoneId, session.X),
            UnknownField8 = 1,
            UnknownField9 = 7650000,
            Heading = safeHeading
        };

        RawPacketFrame[] reviveBatch =
        [
            new RawPacketFrame(WorldOpcodes.ZonePlayerStatsUpdateS2C, BuildStatsDeltaVitalsA(session).ToByteArray()),
            new RawPacketFrame(WorldOpcodes.ZonePlayerStatsUpdateS2C, BuildStatsDeltaVitalsB(session).ToByteArray()),
            new RawPacketFrame(WorldOpcodes.ZoneActorStateNotifyS2C, actorState.ToByteArray()),
            new RawPacketFrame(WorldOpcodes.ZoneMapEnterNotifyS2C, mapEnter.ToByteArray()),
            new RawPacketFrame(WorldOpcodes.ZonePlayerAppearanceNotifyS2C, BuildAppearanceNotify(session, timestamp).ToByteArray()),
            new RawPacketFrame(WorldOpcodes.ZoneCurrentZoneNotifyS2C, new ZoneCurrentZoneNotify { ZoneId = safeWireMapId }.ToByteArray()),
            new RawPacketFrame(WorldOpcodes.ZoneInputControlNotifyS2C, new ZoneInputControlNotify { UnknownField2 = 1 }.ToByteArray())
        ];

        outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.Lz4BatchS2C, Lz4BlockCodec.EncodeBatchedFrames(reviveBatch)));
        if (safeZoneId == OpenWorldZoneId)
        {
            await EnsureOpenWorldHubPopulatedAsync(session, outboundWriter, cancellationToken).ConfigureAwait(false);
        }
        logger.LogInformation(
            "World revived CharacterId={CharacterId} at safe place Zone={Zone} ({X}, {Y}, {Z}) HP={Hp}/{MaxHp}.",
            session.CharacterId,
            safeZoneId,
            safeX,
            safeY,
            safeZ,
            session.CurrentHp,
            session.MaxHp);
    }


    private async Task EnsureSessionStarterCollectionsAsync(WorldSessionState session, CancellationToken cancellationToken)
    {
        long signedId = unchecked((long)session.CharacterId);
        long baseGuid = 2892951727577600000L + (Math.Abs(signedId) % 1_000_000L);

        if (session.Equipment.Count == 0)
        {
            IReadOnlyList<StarterLoadoutSeed.EquipmentSeed> starterEquipment = gameDataRepository is not null
                ? await gameDataRepository.GetStarterEquipmentAsync(cancellationToken).ConfigureAwait(false)
                : StarterLoadoutSeed.StarterEquipment;

            session.Equipment = starterEquipment
                .Select(eq => new CharacterEquipmentEntity
                {
                    CharacterId = signedId,
                    EquipSlot = eq.EquipSlot,
                    ItemTemplateId = eq.ItemTemplateId,
                    ItemGuid = baseGuid + eq.EquipSlot
                })
                .ToArray();
        }

        if (session.Inventory.Count == 0)
        {
            session.Inventory =
            [
                new CharacterInventoryEntity
                {
                    CharacterId = signedId,
                    BagSlot = StarterLoadoutSeed.StarterPotionBagSlot,
                    ItemTemplateId = StarterLoadoutSeed.StarterPotionTemplateId,
                    Quantity = StarterLoadoutSeed.StarterPotionQuantity,
                    ItemGuid = baseGuid + 100L,
                    AcquiredAt = DateTimeOffset.UtcNow
                }
            ];
        }

        if (session.Skills.Count == 0)
        {
            IReadOnlyList<StarterLoadoutSeed.SkillSeed> starterSkills = gameDataRepository is not null
                ? await gameDataRepository.GetStarterSkillsAsync(cancellationToken).ConfigureAwait(false)
                : StarterLoadoutSeed.StarterSkills;

            session.Skills = starterSkills
                .Select(sk => new CharacterSkillEntity
                {
                    CharacterId = signedId,
                    SkillId = sk.SkillId,
                    SkillLevel = sk.SkillLevel,
                    EquippedVariantId = sk.EquippedVariantId,
                    SlotIndex = sk.SlotIndex,
                    Flags = sk.Flags
                })
                .ToArray();
        }

        if (gameDataRepository is not null && session.SkillTemplates.Count == 0)
        {
            if (gameDataRepository.CachedCatalog is { Skills.Count: > 0 } catalog)
            {
                session.SkillTemplates = catalog.Skills;
            }
            else
            {
                IEnumerable<int> templateIds = session.Skills.Select(x => x.SkillId)
                    .Concat(GreatswordLmbProfiles.Select(p => unchecked((int)p.SkillHash)))
                    .Concat(DaggerLmbProfiles.Select(p => unchecked((int)p.SkillHash)))
                    .Concat(StarterHotbarProfiles.Select(p => unchecked((int)p.SkillHash)))
                    .Append(unchecked((int)BlockSkillProfile.SkillHash));

                session.SkillTemplates = await gameDataRepository
                    .GetSkillTemplatesByIdsAsync(templateIds, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
    }


    private bool ResolveNpcHostility(NpcSpawnDefinition? spawnDef, NpcTemplateEntity? template, int npcTemplateId)
    {
        if (npcTemplateId is 2020046 or 2020048 or 20060004)
        {
            // Room 4 tutorial combat enemies (world_npcs.json had is_hostile=false on patrol-only rows).
            return true;
        }

        if (spawnDef is not null)
        {
            return spawnDef.IsHostile;
        }

        if (template is not null)
        {
            return template.IsHostile;
        }

        if (gameDataRepository?.CachedCatalog?.NpcSpawnsByEntity is { Count: > 0 } spawns)
        {
            foreach (NpcSpawnDefinition entry in spawns.Values)
            {
                if (entry.NpcTemplateId == npcTemplateId)
                {
                    return entry.IsHostile;
                }
            }
        }

        // Defensive fallback used only when npcs.json / world_npcs.json are not loaded (e.g. unit tests with empty catalog).
        return npcTemplateId is 2020018 or 2020020 or 20060008 or 20060004 or 2020016 or 20060016
            or 2020046 or 2020048 or 2020050 or 4020496 or 4020490 or 4020492;
    }

    private static float ResolveNpcAggroRangeCm(NpcTemplateEntity? tmpl)
    {
        const float DefaultAggroRangeCm = 1200.0f;
        if (tmpl is null || string.IsNullOrWhiteSpace(tmpl.RawPropertiesJson))
        {
            return DefaultAggroRangeCm;
        }

        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(tmpl.RawPropertiesJson);
            System.Text.Json.JsonElement root = doc.RootElement;
            if (root.ValueKind == System.Text.Json.JsonValueKind.Object)
            {
                foreach (string propName in new[] { "AggroRangeCm", "AggroRange", "SightRange", "DetectRange", "RecognitionRange" })
                {
                    if (root.TryGetProperty(propName, out System.Text.Json.JsonElement el) &&
                        el.ValueKind == System.Text.Json.JsonValueKind.Number &&
                        el.TryGetSingle(out float val) &&
                        val > 0.0f)
                    {
                        return val <= 50.0f ? val * 100.0f : Math.Clamp(val, 400.0f, 2000.0f);
                    }
                }
            }
        }
        catch (System.Text.Json.JsonException)
        {
            // Fall back to default aggro radius on non-JSON fragments.
        }

        return DefaultAggroRangeCm;
    }

    private (float X, float Y, float Z) ResolveSafeSpawn(uint zoneId)
    {
        // 1. Primary source: tools/data/zones.json via IGameDataRepository.Zones
        if (gameDataRepository is not null &&
            gameDataRepository.Zones.TryGetValue((int)zoneId, out ZoneTemplateRecord? zoneRec) &&
            (zoneRec.PosX != 0f || zoneRec.PosY != 0f || zoneRec.PosZ != 0f))
        {
            return (zoneRec.PosX, zoneRec.PosY, zoneRec.PosZ);
        }

        // 2. Secondary source: catalog SafePoints
        if (gameDataRepository?.CachedCatalog is { SafePoints.Count: > 0 } catalog)
        {
            ZoneSafePointEntity? match = catalog.SafePoints
                .Where(sp => sp.ZoneId == (int)zoneId)
                .OrderByDescending(sp => sp.IsDefaultSpawn)
                .ThenBy(sp => sp.Id)
                .FirstOrDefault();
            if (match is not null && (match.PosX != 0f || match.PosY != 0f || match.PosZ != 0f))
            {
                return (match.PosX, match.PosY, match.PosZ);
            }
        }

        // 3. Defensive fallback when catalog is unpopulated
        return zoneId == OpenWorldZoneId ? OpenWorldSpawn : TutorialSpawn;
    }

    private static WorldVector3 ToWorldVector3((float X, float Y, float Z) pos) =>
        new() { X = pos.X, Y = pos.Y, Z = pos.Z };

    /// <summary>
    /// Ensures nearby Open-World (Zone 20212) Laslan hub NPCs (Kastleton Town, Kastleton Harbor,
    /// Blackhowl Plains, Golden Rye Pastures, Windhill Shores) are spawned and broadcast after
    /// same-zone warps or teleports. Idempotent and respects 35s respawn timers.
    /// </summary>
    public Task<int> EnsureOpenWorldHubPopulatedAsync(
        WorldSessionState session,
        ChannelWriter<RawPacketFrame> outboundWriter,
        CancellationToken cancellationToken)
    {
        _ = cancellationToken;
        if (session.ZoneId != OpenWorldZoneId || gameDataRepository is null)
        {
            return Task.FromResult(0);
        }

        List<RawPacketFrame> spawnBatch = [];
        int count;
        lock (session.SyncRoot)
        {
            count = TryStreamNearbyOpenWorldHubsLocked(session, gameDataRepository, spawnBatch);
        }

        if (spawnBatch.Count > 0)
        {
            outboundWriter.TryWrite(new RawPacketFrame(
                WorldOpcodes.Lz4BatchS2C,
                Lz4BlockCodec.EncodeBatchedFrames([.. spawnBatch])));
        }

        return Task.FromResult(count);
    }

    /// <summary>
    /// Synchronous, lock-held proximity hub streamer for Zone 20212 map loads, same-zone teleports,
    /// and on-foot exploration in <see cref="WorldSimulationEngine"/>. Deduplicates against both
    /// active <see cref="WorldSessionState.SpawnedNpcs"/> and pending <see cref="WorldSessionState.RespawningNpcs"/>
    /// so killed mobs always honor their 35s respawn queue.
    /// </summary>
    public static int TryStreamNearbyOpenWorldHubsLocked(
        WorldSessionState session,
        IGameDataRepository? gameDataRepository,
        List<RawPacketFrame> outboundBatch)
    {
        if (session.ZoneId != OpenWorldZoneId ||
            gameDataRepository?.CachedCatalog is not { Npcs.Count: > 0 } catalog)
        {
            return 0;
        }

        const float hubRadiusCm = 25_000.0f;
        const float hubRadiusSq = hubRadiusCm * hubRadiusCm;
        // Expand retail world_npcs.json streaming to 600m when C2S walking is encrypted (Anchor stays at the
        // town waypoint while the player walks up to 484m into Kastleton outskirts); keep 250m when plaintext
        // coordinates track the player live so neighboring hubs (e.g. Blackhowl Plains) stay cleanly isolated.
        float retailSpawnRadiusCm = session.HasPlaintextPosition ? hubRadiusCm : 60_000.0f;
        float retailSpawnRadiusSq = retailSpawnRadiusCm * retailSpawnRadiusCm;
        float px = session.HasPlaintextPosition ? session.X : session.AnchorX;
        float py = session.HasPlaintextPosition ? session.Y : session.AnchorY;

        int spawnedTotal = 0;
        HashSet<int>? existingTemplates = null;
        HashSet<ulong> respawningIds = [];
        foreach (NpcRuntimeState r in session.RespawningNpcs)
        {
            respawningIds.Add(r.EntityId);
        }

        // 1. Stream retail-captured Zone 20212 NPCs & monsters from world_npcs.json (e.g. Kastleton town +
        //    all 140 outskirts monsters up to 484m away) within 600m AoI radius, preserving exact
        //    coordinates, yaw, HP, hostility, retail 0x12346F69 flags, and patrol waypoints.
        TryStreamKastletonFountainLocked(session, outboundBatch);
        TryStreamKastletonTeleportersLocked(session, outboundBatch);
        if (catalog.NpcSpawnsByEntity is { Count: > 0 } retailSpawns)
        {
            const int maxSpawnsPerBatch = 600;
            foreach (NpcSpawnDefinition def in retailSpawns.Values)
            {
                if (spawnedTotal >= maxSpawnsPerBatch)
                {
                    break;
                }

                if (def.ZoneId != (int)OpenWorldZoneId ||
                    session.SpawnedNpcs.ContainsKey(def.EntityId) ||
                    respawningIds.Contains(def.EntityId))
                {
                    continue;
                }

                float dx = px - def.X;
                float dy = py - def.Y;
                if (((dx * dx) + (dy * dy)) > retailSpawnRadiusSq)
                {
                    continue;
                }

                int catalogNpcId = def.NpcTemplateId >> 1;
                NpcTemplateEntity? tmpl = null;
                if (!catalog.Npcs.TryGetValue(catalogNpcId, out tmpl))
                {
                    catalog.Npcs.TryGetValue(def.NpcTemplateId, out tmpl);
                }

                int maxHp = def.MaxHp > 0 ? def.MaxHp : (tmpl?.MaxHp > 0 ? tmpl.MaxHp : 2600);
                float runSpeed = def.RunSpeed > 0f ? def.RunSpeed : (tmpl?.MoveSpeed > 0 ? tmpl.MoveSpeed : 400.0f);
                float walkSpeed = def.WalkSpeed > 0f ? def.WalkSpeed : 220.0f;
                bool isHostile = def.IsHostile || (tmpl?.IsHostile ?? false);

                var npcState = new NpcRuntimeState
                {
                    EntityId = def.EntityId,
                    NpcTemplateId = def.NpcTemplateId,
                    IsWireEncodedNpcId = true,
                    MaxHp = maxHp,
                    Level = def.Level > 0 ? def.Level : (tmpl?.Level > 0 ? tmpl.Level : 1),
                    MoveSpeed = runSpeed,
                    WalkSpeed = walkSpeed,
                    RunSpeed = runSpeed,
                    PatrolWaypoints = def.PatrolWaypoints,
                    PatrolWaypointIndex = def.PatrolWaypoints.Count >= 2 ? 1 : 0,
                    AggroRangeCm = isHostile ? ResolveNpcAggroRangeCm(tmpl) : 0.0f,
                    IsHostile = isHostile,
                    HomeX = def.X,
                    HomeY = def.Y,
                    HomeZ = def.Z,
                    HomeHeading = def.Yaw,
                    CurrentHp = maxHp,
                    X = def.X,
                    Y = def.Y,
                    Z = def.Z,
                    Heading = def.Yaw
                };

                session.SpawnedNpcs[def.EntityId] = npcState;
                if (isHostile && session.PrimaryCombatNpcEntityId == 0)
                {
                    session.PrimaryCombatNpcEntityId = def.EntityId;
                }

                outboundBatch.Add(new RawPacketFrame(WorldOpcodes.ZoneNpcSpawnNotifyS2C, BuildNpcSpawnNotify(npcState).ToByteArray()));
                outboundBatch.Add(new RawPacketFrame(
                    WorldOpcodes.ZonePropStateFlagsNotifyS2C,
                    npcState.IsHostile
                        ? BuildHostileNpcFlagsNotify(npcState.EntityId)
                        : BuildFriendlyNpcFlagsNotify(npcState.EntityId, isTalandre: npcState.X > -350_000.0f)));
                spawnedTotal++;
            }
        }

        // 2. Supplement any uncaptured Laslan hubs (e.g. Blackhowl Plains, Windhill Shores) without duplicating templates.
        foreach (OpenWorldHubDefinition hub in OpenWorldLaslanHubs)
        {
            float dx = px - hub.Center.X;
            float dy = py - hub.Center.Y;
            if (((dx * dx) + (dy * dy)) > hubRadiusSq)
            {
                continue;
            }

            if (existingTemplates is null)
            {
                existingTemplates = [];
                foreach (NpcRuntimeState n in session.SpawnedNpcs.Values)
                {
                    if (n.CurrentHp > 0)
                    {
                        existingTemplates.Add(n.NpcTemplateId);
                        if (n.IsWireEncodedNpcId)
                        {
                            existingTemplates.Add(n.NpcTemplateId >> 1);
                        }
                    }
                }

                foreach (NpcRuntimeState r in session.RespawningNpcs)
                {
                    existingTemplates.Add(r.NpcTemplateId);
                }
            }

            for (int i = 0; i < hub.Spawns.Length; i++)
            {
                (int npcId, float ox, float oy) = hub.Spawns[i];
                if (existingTemplates.Contains(npcId) ||
                    !catalog.Npcs.TryGetValue(npcId, out NpcTemplateEntity? tmpl))
                {
                    continue;
                }

                int maxHp = tmpl.MaxHp > 0 ? tmpl.MaxHp : 2600;
                float runSpeed = tmpl.MoveSpeed > 0 ? tmpl.MoveSpeed : 400.0f;
                float sx = hub.Center.X + ox;
                float sy = hub.Center.Y + oy;
                float sz = hub.Center.Z;
                ulong npcEntityId = hub.EntityIdBase + (ulong)i;

                IReadOnlyList<NpcPatrolWaypoint> patrolWaypoints = [];
                if (hub.IsHostile)
                {
                    float roamDx = (i % 2) == 0 ? 260.0f : -260.0f;
                    float roamDy = i < 2 ? 220.0f : -220.0f;
                    patrolWaypoints =
                    [
                        new NpcPatrolWaypoint(sx, sy, sz),
                        new NpcPatrolWaypoint(sx + roamDx, sy + roamDy, sz)
                    ];
                }

                var npcState = new NpcRuntimeState
                {
                    EntityId = npcEntityId,
                    NpcTemplateId = npcId,
                    MaxHp = maxHp,
                    Level = tmpl.Level > 0 ? tmpl.Level : 1,
                    MoveSpeed = runSpeed,
                    WalkSpeed = hub.IsHostile ? 180.0f : 220.0f,
                    RunSpeed = runSpeed,
                    PatrolWaypoints = patrolWaypoints,
                    PatrolWaypointIndex = patrolWaypoints.Count >= 2 ? 1 : 0,
                    AggroRangeCm = hub.IsHostile ? ResolveNpcAggroRangeCm(tmpl) : 0.0f,
                    IsHostile = hub.IsHostile,
                    HomeX = sx,
                    HomeY = sy,
                    HomeZ = sz,
                    HomeHeading = session.Heading,
                    CurrentHp = maxHp,
                    X = sx,
                    Y = sy,
                    Z = sz,
                    Heading = session.Heading
                };

                session.SpawnedNpcs[npcEntityId] = npcState;
                existingTemplates.Add(npcId);
                if (hub.IsHostile && session.PrimaryCombatNpcEntityId == 0)
                {
                    session.PrimaryCombatNpcEntityId = npcEntityId;
                }

                outboundBatch.Add(new RawPacketFrame(WorldOpcodes.ZoneNpcSpawnNotifyS2C, BuildNpcSpawnNotify(npcState).ToByteArray()));
                outboundBatch.Add(new RawPacketFrame(
                    WorldOpcodes.ZonePropStateFlagsNotifyS2C,
                    npcState.IsHostile
                        ? BuildHostileNpcFlagsNotify(npcState.EntityId)
                        : BuildFriendlyNpcFlagsNotify(npcState.EntityId, isTalandre: npcState.X > -350_000.0f)));
                spawnedTotal++;
            }
        }

        return spawnedTotal;
    }
}
