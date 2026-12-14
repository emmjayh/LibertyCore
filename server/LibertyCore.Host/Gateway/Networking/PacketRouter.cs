using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Threading.Channels;
using Google.Protobuf;
using LibertyCore.Gateway.Configuration;
using LibertyCore.Shared.Ipc;
using LibertyCore.Shared.Packets;
using LibertyCore.Shared.Persistence;
using LibertyCore.Shared.Protocol;
using LibertyCore.Shared.Sessions;
using LibertyCore.Shared.World;
using Microsoft.Extensions.Options;

namespace LibertyCore.Gateway.Networking;

/// <summary>
/// Decodes framed Gate TCP packets and routes them using exhaustive C# 15 union switches.
/// </summary>
public sealed class PacketRouter(
    ILogger<PacketRouter> logger,
    IOptions<GatewayOptions> options,
    WorldCommandChannel worldCommandChannel,
    ISessionTokenStore sessionTokenStore,
    ICharacterRepository characterRepository)
{
    private const ulong FallbackAccountUid = 100001UL;
    private const ulong FallbackEnterToken = 31804828UL;
    private static readonly string DefaultAccountKey = LocalAccountProvisioner.DefaultLocalIdentity.AccountId;
    private const int DefaultTutorialZoneId = 20202;
    private const string ClientTutorialPlaceholderName = "안녕하세요안녕하세요";

    private readonly GatewayOptions _options = options.Value;
    private readonly ConcurrentDictionary<Guid, string> _sessionAccounts = new();
    private readonly ConcurrentDictionary<Guid, string> _sessionCheckedNames = new();

    /// <summary>
    /// Converts a raw frame into a typed <see cref="PacketEnvelope"/>.
    /// </summary>
    public PacketEnvelope Decode(RawPacketFrame frame) => frame.Opcode switch
    {
        GateOpcodes.WorldListRequestC2S => DecodeEmptyPacket(
            frame.Payload,
            "GateWorldListRequest",
            static () => new GateWorldListRequestPacket()),
        GateOpcodes.GateAuthRequestC2S => DecodeProtoPacket(
            frame.Payload,
            "GateAuthRequest",
            GateAuthRequest.Parser,
            static msg => new GateAuthRequestPacket(msg)),
        GateOpcodes.PostAuthQuery1RequestC2S => DecodeEmptyPacket(
            frame.Payload,
            "GatePostAuthQuery1Request",
            static () => new GatePostAuthQuery1RequestPacket()),
        GateOpcodes.PostAuthQuery2RequestC2S => DecodeEmptyPacket(
            frame.Payload,
            "GatePostAuthQuery2Request",
            static () => new GatePostAuthQuery2RequestPacket()),
        GateOpcodes.CharacterListRequestC2S => DecodeEmptyPacket(
            frame.Payload,
            "GateCharacterListRequest",
            static () => new GateCharacterListRequestPacket()),
        GateOpcodes.ClientPongC2S => DecodeProtoPacket(
            frame.Payload,
            "GateServerPing",
            GateServerPing.Parser,
            static msg => new GateClientPongPacket(msg)),
        GateOpcodes.ClientPingC2S => DecodeProtoPacket(
            frame.Payload,
            "GateClientPing",
            GateClientPing.Parser,
            static msg => new GateClientPingPacket(msg)),
        GateOpcodes.DisconnectNotifyC2S => DecodeProtoPacket(
            frame.Payload,
            "GateDisconnectNotify",
            GateDisconnectNotify.Parser,
            static msg => new GateDisconnectNotifyPacket(msg)),
        GateOpcodes.SelectWorldRequestC2S => DecodeProtoPacket(
            frame.Payload,
            "GateSelectWorldRequest",
            GateSelectWorldRequest.Parser,
            static msg => new GateSelectWorldRequestPacket(msg)),
        GateOpcodes.LobbyStateNotifyC2S => DecodeProtoPacket(
            frame.Payload,
            "GateLobbyStateNotify",
            GateLobbyStateNotify.Parser,
            static msg => new GateLobbyStateNotifyPacket(msg)),
        GateOpcodes.LobbySettingNotifyC2S => DecodeProtoPacket(
            frame.Payload,
            "GateLobbySettingNotify",
            GateLobbySettingNotify.Parser,
            static msg => new GateLobbySettingNotifyPacket(msg)),
        GateOpcodes.CharacterNameCheckRequestC2S => DecodeProtoPacket(
            frame.Payload,
            "GateCharacterNameCheckRequest",
            GateCharacterNameCheckRequest.Parser,
            static msg => new GateCharacterNameCheckRequestPacket(msg)),
        GateOpcodes.CreateCharacterRequestC2S => DecodeProtoPacket(
            frame.Payload,
            "GateCreateCharacterRequest",
            GateCreateCharacterRequest.Parser,
            static msg => new GateCreateCharacterRequestPacket(msg)),
        GateOpcodes.EnterWorldRequestC2S => DecodeProtoPacket(
            frame.Payload,
            "GateEnterWorldRequest",
            GateEnterWorldRequest.Parser,
            static msg => new GateEnterWorldRequestPacket(msg)),
        _ => new UnknownPacket(frame.Opcode, frame.Payload)
    };

    /// <summary>
    /// Evaluates a decoded packet envelope via an exhaustive C# 15 switch expression.
    /// </summary>
    public PacketHandlerResult Route(PacketEnvelope envelope) => envelope switch
    {
        GateWorldListRequestPacket => new PacketHandled(),
        GateAuthRequestPacket => new PacketHandled(),
        GatePostAuthQuery1RequestPacket => new PacketHandled(),
        GatePostAuthQuery2RequestPacket => new PacketHandled(),
        GateCharacterListRequestPacket => new PacketHandled(),
        GateClientPongPacket => new PacketHandled(),
        GateClientPingPacket => new PacketHandled(),
        GateDisconnectNotifyPacket => new PacketHandled(),
        GateSelectWorldRequestPacket => new PacketHandled(),
        GateLobbyStateNotifyPacket => new PacketHandled(),
        GateLobbySettingNotifyPacket => new PacketHandled(),
        GateCharacterNameCheckRequestPacket => new PacketHandled(),
        GateCreateCharacterRequestPacket => new PacketHandled(),
        GateEnterWorldRequestPacket => new PacketHandled(),
        UnknownPacket unknown => new UnknownOpcodeResult(unknown.Opcode, unknown.Payload),
        MalformedPacket malformed => new ProtocolErrorResult(malformed.Reason)
    };

    /// <summary>
    /// Executes the routed outcome, enqueues any [S2C] reply frames, and returns false if the connection should close.
    /// </summary>
    public async ValueTask<bool> HandleFrameAsync(
        Guid sessionId,
        PacketEnvelope envelope,
        ChannelWriter<RawPacketFrame> outboundWriter,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        PacketHandlerResult result = Route(envelope);
        return result switch
        {
            PacketHandled => await HandleVerifiedPacketAsync(sessionId, envelope, outboundWriter, cancellationToken),
            UnknownOpcodeResult unknown => HandleUnknownOpcode(sessionId, envelope, unknown),
            ProtocolErrorResult error => HandleProtocolError(sessionId, error)
        };
    }

    private static PacketEnvelope DecodeEmptyPacket(
        ReadOnlyMemory<byte> payload,
        string name,
        Func<PacketEnvelope> factory) =>
        payload.IsEmpty
            ? factory()
            : new MalformedPacket($"Unexpected {name} payload length {payload.Length} (expected 0).", payload);

    private static PacketEnvelope DecodeProtoPacket<TMessage>(
        ReadOnlyMemory<byte> payload,
        string name,
        MessageParser<TMessage> parser,
        Func<TMessage, PacketEnvelope> factory)
        where TMessage : IMessage<TMessage>
    {
        try
        {
            return factory(parser.ParseFrom(payload.Span));
        }
        catch (InvalidProtocolBufferException ex)
        {
            return new MalformedPacket($"Failed to parse {name} protobuf: {ex.Message}", payload);
        }
    }

    private async ValueTask<bool> HandleVerifiedPacketAsync(
        Guid sessionId,
        PacketEnvelope envelope,
        ChannelWriter<RawPacketFrame> outboundWriter,
        CancellationToken cancellationToken) => envelope switch
    {
        GateWorldListRequestPacket => HandleWorldListRequest(sessionId, outboundWriter),
        GateAuthRequestPacket auth => await HandleGateAuthAndForwardAsync(sessionId, auth, envelope, outboundWriter, cancellationToken),
        GatePostAuthQuery1RequestPacket => HandlePostAuthQuery(sessionId, GateOpcodes.PostAuthQuery1RequestC2S, GateOpcodes.PostAuthQuery1ResponseS2C, outboundWriter),
        GatePostAuthQuery2RequestPacket => HandlePostAuthQuery(sessionId, GateOpcodes.PostAuthQuery2RequestC2S, GateOpcodes.PostAuthQuery2ResponseS2C, outboundWriter),
        GateCharacterListRequestPacket => await HandleCharacterListRequestAsync(sessionId, envelope, outboundWriter, cancellationToken),
        GateClientPongPacket pong => HandleClientPong(sessionId, pong),
        GateClientPingPacket ping => HandleClientPing(sessionId, ping, outboundWriter),
        GateDisconnectNotifyPacket disconnect => HandleDisconnectNotify(sessionId, disconnect),
        GateSelectWorldRequestPacket selectWorld => HandleSelectWorldRequest(sessionId, selectWorld, envelope, outboundWriter),
        GateLobbyStateNotifyPacket lobbyState => HandleLobbyStateNotify(sessionId, lobbyState),
        GateLobbySettingNotifyPacket lobbySetting => HandleLobbySettingNotify(sessionId, lobbySetting),
        GateCharacterNameCheckRequestPacket nameCheck => await HandleCharacterNameCheckRequestAsync(sessionId, nameCheck, outboundWriter, cancellationToken),
        GateCreateCharacterRequestPacket createChar => await HandleCreateCharacterRequestAsync(sessionId, createChar, envelope, outboundWriter, cancellationToken),
        GateEnterWorldRequestPacket enterWorld => await HandleEnterWorldRequestAsync(sessionId, enterWorld, envelope, outboundWriter, cancellationToken),
        UnknownPacket unknown => HandleUnknownOpcode(sessionId, envelope, new UnknownOpcodeResult(unknown.Opcode, unknown.Payload)),
        MalformedPacket malformed => HandleProtocolError(sessionId, new ProtocolErrorResult(malformed.Reason))
    };

    private GateWorldListBody BuildWorldListBody() => new()
    {
        Configs =
        {
            // TODO: Unverified wire field — exact key semantics unverified (observed in tcp_10000_full.pcapng).
            new GateWorldConfigEntry { Key = 8, Value = 120 },
            new GateWorldConfigEntry { Key = 10, Value = 1080 },
            new GateWorldConfigEntry { Key = 14, Value = 599 }
        },
        Worlds =
        {
            // Verified AS world entry from captures/tcp_10000_full.pcapng (193.203.4.8:10000).
            new GateWorldServerInfo
            {
                WorldId = 10858,
                WorldCode = 84,
                UnknownField4 = 1,
                UnknownField5 = 1,
                UnknownField6 = 1,
                UnknownField12 = 2,
                UnknownField13 = 20,
                UnknownField15 = 2,
                RegionCode = "AS",
                UnknownField19 = 1,
                UnknownField21 = 1600,
                UnknownField22 = 118,
                UnknownField25 = 1,
                UnknownField26 = 1,
                UnknownField28 = 1
            }
        },
        Endpoints =
        {
            new GateLobbyEndpoint
            {
                RegionCode = "AS",
                Host = _options.LobbyEndpointHost,
                Port = _options.LobbyEndpointPort
            }
        }
    };

    private bool HandleWorldListRequest(Guid sessionId, ChannelWriter<RawPacketFrame> outboundWriter)
    {
        var response = new GateWorldListResponse
        {
            Body = BuildWorldListBody()
        };

        byte[] payload = response.ToByteArray();
        outboundWriter.TryWrite(new RawPacketFrame(GateOpcodes.WorldListResponseS2C, payload));

        logger.LogInformation(
            "Gate [C2S] WorldListRequest (0x{ReqOpcode:X8}) -> [S2C] WorldListResponse (0x{ResOpcode:X8}, {PayloadBytes} bytes, Worlds={WorldCount}, Endpoints={EndpointCount} -> {Host}:{Port}) on session {SessionId}.",
            GateOpcodes.WorldListRequestC2S,
            GateOpcodes.WorldListResponseS2C,
            payload.Length,
            response.Body.Worlds.Count,
            response.Body.Endpoints.Count,
            _options.LobbyEndpointHost,
            _options.LobbyEndpointPort,
            sessionId);

        return true;
    }

    private async ValueTask<bool> HandleGateAuthAndForwardAsync(
        Guid sessionId,
        GateAuthRequestPacket auth,
        PacketEnvelope envelope,
        ChannelWriter<RawPacketFrame> outboundWriter,
        CancellationToken cancellationToken)
    {
        GateAuthRequest payload = auth.Payload;
        SessionLookupResult lookup = string.IsNullOrWhiteSpace(payload.AuthnToken)
            ? new SessionNotFound()
            : await sessionTokenStore.ValidateAsync(payload.AuthnToken, cancellationToken);

        ulong? resolvedAccountUid = lookup switch
        {
            SessionFound found => LogAndResolveFoundAccount(found, payload, sessionId),
            SessionNotFound => LogAndResolveFallbackAccount(payload, sessionId),
            SessionExpired expired => LogExpiredToken(expired, sessionId)
        };

        if (resolvedAccountUid is not ulong accountUid)
        {
            return false;
        }

        var response = new GateAuthResponse
        {
            AccountUid = accountUid,
            ServerTime = CreateGateTimestamp(DateTimeOffset.UtcNow),
            UnknownField3 = 1,
            UnknownField4 = 1080
        };

        outboundWriter.TryWrite(new RawPacketFrame(GateOpcodes.GateAuthResponseS2C, response.ToByteArray()));
        worldCommandChannel.Writer.TryWrite(new InboundPacketCommand(sessionId, envelope));
        return true;
    }

    private ulong? LogAndResolveFoundAccount(SessionFound found, GateAuthRequest payload, Guid sessionId)
    {
        ulong accountUid = found.Session.AccountGuid is { } guid ? ComputeAccountUid(guid) : FallbackAccountUid;
        string accountKey = !string.IsNullOrWhiteSpace(found.Session.AccountId)
            ? found.Session.AccountId
            : ResolveFallbackAccountKey(payload.ClientGuid);
        _sessionAccounts[sessionId] = accountKey;

        logger.LogInformation(
            "Gate [C2S] AuthRequest (0x{ReqOpcode:X8}) validated for AccountId={AccountId}, AccountUid={AccountUid}, Lang={LanguageCode}, ClientGuid={ClientGuid} -> [S2C] AuthResponse (0x{ResOpcode:X8}) on session {SessionId}.",
            GateOpcodes.GateAuthRequestC2S,
            found.Session.AccountId,
            accountUid,
            payload.LanguageCode,
            payload.ClientGuid,
            GateOpcodes.GateAuthResponseS2C,
            sessionId);
        return accountUid;
    }

    private ulong? LogAndResolveFallbackAccount(GateAuthRequest payload, Guid sessionId)
    {
        ulong accountUid = Guid.TryParse(payload.ClientGuid, out Guid clientGuid)
            ? ComputeAccountUid(clientGuid)
            : FallbackAccountUid;
        _sessionAccounts[sessionId] = ResolveFallbackAccountKey(payload.ClientGuid);

        logger.LogInformation(
            "Gate [C2S] AuthRequest (0x{ReqOpcode:X8}) decoded on session {SessionId} (TokenLength={TokenLength}, Lang={LanguageCode}, ClientGuid={ClientGuid}). Token not in local ISessionTokenStore (configure RedisConnectionString to share across processes); using local dev AccountUid={AccountUid} -> [S2C] AuthResponse (0x{ResOpcode:X8}).",
            GateOpcodes.GateAuthRequestC2S,
            sessionId,
            payload.AuthnToken.Length,
            payload.LanguageCode,
            payload.ClientGuid,
            accountUid,
            GateOpcodes.GateAuthResponseS2C);
        return accountUid;
    }

    private ulong? LogExpiredToken(SessionExpired expired, Guid sessionId)
    {
        logger.LogWarning(
            "Gate [C2S] AuthRequest (0x{ReqOpcode:X8}) rejected expired AuthnToken (TokenLength={TokenLength}) on session {SessionId}.",
            GateOpcodes.GateAuthRequestC2S,
            expired.Token.Length,
            sessionId);
        return null;
    }

    private bool HandlePostAuthQuery(
        Guid sessionId,
        uint reqOpcode,
        uint resOpcode,
        ChannelWriter<RawPacketFrame> outboundWriter)
    {
        // Verified empty 8-byte acknowledgment frame in captures/tcp_10000.pcapng.
        outboundWriter.TryWrite(new RawPacketFrame(resOpcode, ReadOnlyMemory<byte>.Empty));
        logger.LogInformation(
            "Gate [C2S] 0x{ReqOpcode:X8} -> [S2C] 0x{ResOpcode:X8} (0 bytes) on session {SessionId}.",
            reqOpcode,
            resOpcode,
            sessionId);
        return true;
    }

    private async ValueTask<bool> HandleCharacterListRequestAsync(
        Guid sessionId,
        PacketEnvelope envelope,
        ChannelWriter<RawPacketFrame> outboundWriter,
        CancellationToken cancellationToken)
    {
        // Verified in captures/tcp_10000_full.pcapng (193.203.4.1 & 193.203.4.8):
        // Server responds to 0x1234F65A with GateCharacterListResponse (0x1234F65B carrying embedded #5 GateWorldListBody)
        // followed immediately by GateWorldListResponse (0x1234F65E).
        string accountKey = GetSessionAccountKey(sessionId);
        IReadOnlyList<CharacterEntity> characters =
            await characterRepository.ListCharactersAsync(accountKey, cancellationToken).ConfigureAwait(false);

        GateWorldListBody worldList = BuildWorldListBody();

        var charListResponse = new GateCharacterListResponse
        {
            UnknownField3 = 12,
            ServerTime = CreateGateTimestamp(DateTimeOffset.UtcNow),
            WorldList = worldList,
            Config6 = new GateCharacterListConfig6
            {
                UnknownField1 = 60,
                UnknownField2 = 10
            },
            Flags7 =
            {
                new GateCharacterListFlag7 { UnknownField2 = 2 },
                new GateCharacterListFlag7 { UnknownField1 = 1 }
            }
        };

        foreach (CharacterEntity character in characters)
        {
            charListResponse.Characters.Add(character.ToProto());
        }

        byte[] charPayload = charListResponse.ToByteArray();
        outboundWriter.TryWrite(new RawPacketFrame(GateOpcodes.CharacterListResponseS2C, charPayload));

        var worldListResponse = new GateWorldListResponse
        {
            Body = worldList
        };
        byte[] worldPayload = worldListResponse.ToByteArray();
        outboundWriter.TryWrite(new RawPacketFrame(GateOpcodes.WorldListResponseS2C, worldPayload));

        worldCommandChannel.Writer.TryWrite(new InboundPacketCommand(sessionId, envelope));

        logger.LogInformation(
            "Gate [C2S] CharacterListRequest (0x{ReqOpcode:X8}) -> [S2C] CharacterListResponse (0x{CharOpcode:X8}, AccountKey={AccountKey}, Characters={Count}, {CharBytes}B) + WorldListResponse (0x{WorldOpcode:X8}, {WorldBytes}B) on session {SessionId}.",
            GateOpcodes.CharacterListRequestC2S,
            GateOpcodes.CharacterListResponseS2C,
            accountKey,
            charListResponse.Characters.Count,
            charPayload.Length,
            GateOpcodes.WorldListResponseS2C,
            worldPayload.Length,
            sessionId);
        return true;
    }

    private bool HandleSelectWorldRequest(
        Guid sessionId,
        GateSelectWorldRequestPacket selectWorld,
        PacketEnvelope envelope,
        ChannelWriter<RawPacketFrame> outboundWriter)
    {
        var response = new GateSelectWorldResponse
        {
            EnterToken = FallbackEnterToken
        };

        byte[] payload = response.ToByteArray();
        outboundWriter.TryWrite(new RawPacketFrame(GateOpcodes.SelectWorldResponseS2C, payload));
        worldCommandChannel.Writer.TryWrite(new InboundPacketCommand(sessionId, envelope));

        logger.LogInformation(
            "Gate [C2S] SelectWorldRequest (0x{ReqOpcode:X8}, WorldCode={WorldCode}) -> [S2C] SelectWorldResponse (0x{ResOpcode:X8}, EnterToken={EnterToken}, Lobby={Host}:{Port}) on session {SessionId}.",
            GateOpcodes.SelectWorldRequestC2S,
            selectWorld.Payload.WorldCode,
            GateOpcodes.SelectWorldResponseS2C,
            response.EnterToken,
            _options.LobbyEndpointHost,
            _options.LobbyEndpointPort,
            sessionId);
        return true;
    }

    private bool HandleLobbyStateNotify(Guid sessionId, GateLobbyStateNotifyPacket lobbyState)
    {
        logger.LogInformation(
            "Gate [C2S] LobbyStateNotify (0x{Opcode:X8}, State={State}) on session {SessionId}.",
            GateOpcodes.LobbyStateNotifyC2S,
            lobbyState.Payload.State,
            sessionId);
        return true;
    }

    private bool HandleLobbySettingNotify(Guid sessionId, GateLobbySettingNotifyPacket lobbySetting)
    {
        logger.LogInformation(
            "Gate [C2S] LobbySettingNotify (0x{Opcode:X8}, Field1={Field1}, Field2={Field2}) on session {SessionId}.",
            GateOpcodes.LobbySettingNotifyC2S,
            lobbySetting.Payload.UnknownField1,
            lobbySetting.Payload.UnknownField2,
            sessionId);
        return true;
    }

    private async ValueTask<bool> HandleCharacterNameCheckRequestAsync(
        Guid sessionId,
        GateCharacterNameCheckRequestPacket nameCheck,
        ChannelWriter<RawPacketFrame> outboundWriter,
        CancellationToken cancellationToken)
    {
        string name = nameCheck.Payload.CharacterName.Replace("\0", string.Empty, StringComparison.Ordinal).Trim();
        if (!string.IsNullOrWhiteSpace(name))
        {
            _sessionCheckedNames[sessionId] = name;
        }

        bool available = await characterRepository.IsNameAvailableAsync(84, name, cancellationToken).ConfigureAwait(false);

        // TODO: Unverified wire field — 0x1234F651 mirrors verified ZoneNameCheckResponse (0x12347F77: #1 error_code, #2 character_name)
        // so build 1.494.12.11121 character creation does not hang waiting on name validation.
        var response = new ZoneNameCheckResponse
        {
            ErrorCode = available ? 0 : 7,
            CharacterName = name
        };
        byte[] payload = response.ToByteArray();
        outboundWriter.TryWrite(new RawPacketFrame(GateOpcodes.CharacterNameCheckResponseS2C, payload));

        logger.LogInformation(
            "Gate [C2S] CharacterNameCheckRequest (0x{ReqOpcode:X8}, Name={Name}, Available={Available}) -> [S2C] 0x{ResOpcode:X8} ({Bytes}B) on session {SessionId}.",
            GateOpcodes.CharacterNameCheckRequestC2S,
            name,
            available,
            GateOpcodes.CharacterNameCheckResponseS2C,
            payload.Length,
            sessionId);
        return true;
    }

    private async ValueTask<bool> HandleCreateCharacterRequestAsync(
        Guid sessionId,
        GateCreateCharacterRequestPacket createChar,
        PacketEnvelope envelope,
        ChannelWriter<RawPacketFrame> outboundWriter,
        CancellationToken cancellationToken)
    {
        string accountKey = GetSessionAccountKey(sessionId);
        int worldCode = createChar.Payload.WorldCode > 0 ? createChar.Payload.WorldCode : 84;
        int worldId = ResolveWorldId(worldCode);
        string rawName = (createChar.Payload.Character?.CharacterName ?? string.Empty)
            .Replace("\0", string.Empty, StringComparison.Ordinal)
            .Trim();
        string requestedName = await ResolveCreateCharacterNameAsync(sessionId, worldCode, rawName, cancellationToken)
            .ConfigureAwait(false);
        int bodyType = createChar.Payload.Character?.BodyType ?? 2;
        byte[] appearanceBlob = createChar.Payload.Character?.AppearanceBlob.ToByteArray() ?? [];

        CharacterEntity created = await characterRepository.CreateCharacterAsync(
            accountKey,
            worldId,
            worldCode,
            requestedName,
            bodyType,
            appearanceBlob,
            cancellationToken).ConfigureAwait(false);

        var createResponse = new GateCreateCharacterResponse
        {
            Character = created.ToProto()
        };

        byte[] createPayload = createResponse.ToByteArray();
        outboundWriter.TryWrite(new RawPacketFrame(GateOpcodes.CreateCharacterResponseS2C, createPayload));

        // Verified in captures/tcp_10000_live_20261205_225257.pcapng:
        // GateCreateCharacterResponse (0x1234F613) is immediately followed by GateWorldListResponse (0x1234F65E).
        var worldListResponse = new GateWorldListResponse
        {
            Body = BuildWorldListBody()
        };
        byte[] worldPayload = worldListResponse.ToByteArray();
        outboundWriter.TryWrite(new RawPacketFrame(GateOpcodes.WorldListResponseS2C, worldPayload));

        worldCommandChannel.Writer.TryWrite(new InboundPacketCommand(sessionId, envelope));

        logger.LogInformation(
            "Gate [C2S] CreateCharacterRequest (0x{ReqOpcode:X8}, WorldCode={WorldCode}, Name={Name}, BodyType={BodyType}, BlobBytes={BlobBytes}) -> [S2C] CreateCharacterResponse (0x{ResOpcode:X8}, CharId={CharacterId}, Zone={ZoneId}, {ResBytes}B) + WorldListResponse (0x{WorldOpcode:X8}, {WorldBytes}B) on session {SessionId}.",
            GateOpcodes.CreateCharacterRequestC2S,
            worldCode,
            created.Name,
            created.BodyType,
            created.AppearanceBlob.Length,
            GateOpcodes.CreateCharacterResponseS2C,
            created.CharacterId,
            created.ZoneId,
            createPayload.Length,
            GateOpcodes.WorldListResponseS2C,
            worldPayload.Length,
            sessionId);
        return true;
    }

    private async ValueTask<bool> HandleEnterWorldRequestAsync(
        Guid sessionId,
        GateEnterWorldRequestPacket enterWorld,
        PacketEnvelope envelope,
        ChannelWriter<RawPacketFrame> outboundWriter,
        CancellationToken cancellationToken)
    {
        CharacterEntity? character = await characterRepository
            .GetByCharacterIdAsync(enterWorld.Payload.CharacterId, cancellationToken)
            .ConfigureAwait(false);

        int zoneId = character?.ZoneId ?? DefaultTutorialZoneId;
        string transferTicket = Guid.NewGuid().ToString("D").ToUpperInvariant();
        if (character is not null)
        {
            await characterRepository
                .SetTransferTicketAsync(enterWorld.Payload.CharacterId, transferTicket, cancellationToken)
                .ConfigureAwait(false);
        }

        // Verified sequence in captures/tcp_10000_live_20261205_225257.pcapng:
        // 0x1234F622 -> 0x1234F623 -> 0x1234F625 (#2=1) -> 0x1234F626 -> 0x1234F62F (0B)
        var enterWorldResponse = new GateEnterWorldResponse
        {
            UnknownField2 = 1,
            UnknownField4 = ByteString.Empty
        };
        outboundWriter.TryWrite(new RawPacketFrame(GateOpcodes.EnterWorldResponseS2C, enterWorldResponse.ToByteArray()));

        var transitionNotify = new GateTransitionStateNotify
        {
            UnknownField2 = 1
        };
        outboundWriter.TryWrite(new RawPacketFrame(GateOpcodes.TransitionStateNotifyS2C, transitionNotify.ToByteArray()));

        var transferInfo = new GateWorldTransferInfo
        {
            WorldHost = _options.WorldEndpointHost,
            WorldPortHint = _options.WorldEndpointPortHint,
            ZoneId = zoneId,
            Timestamp = CreateGateTimestamp(DateTimeOffset.UtcNow),
            UnknownField6 = 1,
            Ticket = new GateWorldTransferTicket
            {
                TransferTicket = transferTicket,
                UnknownField2 = 10938
            }
        };
        byte[] transferPayload = transferInfo.ToByteArray();
        outboundWriter.TryWrite(new RawPacketFrame(GateOpcodes.WorldTransferInfoS2C, transferPayload));
        outboundWriter.TryWrite(new RawPacketFrame(GateOpcodes.WorldTransferReleaseS2C, ReadOnlyMemory<byte>.Empty));

        worldCommandChannel.Writer.TryWrite(new InboundPacketCommand(sessionId, envelope));

        logger.LogInformation(
            "Gate [C2S] EnterWorldRequest (0x{ReqOpcode:X8}, CharId={CharacterId}) -> [S2C] 0x{AckOpcode:X8} + 0x{StateOpcode:X8} + WorldTransferInfo (0x{TransferOpcode:X8}, World={WorldHost}:{PortHint}, Zone={ZoneId}, Ticket={Ticket}) + 0x{ReleaseOpcode:X8} on session {SessionId}.",
            GateOpcodes.EnterWorldRequestC2S,
            enterWorld.Payload.CharacterId,
            GateOpcodes.EnterWorldResponseS2C,
            GateOpcodes.TransitionStateNotifyS2C,
            GateOpcodes.WorldTransferInfoS2C,
            _options.WorldEndpointHost,
            _options.WorldEndpointPortHint,
            zoneId,
            transferTicket,
            GateOpcodes.WorldTransferReleaseS2C,
            sessionId);
        return true;
    }

    private bool HandleClientPong(Guid sessionId, GateClientPongPacket pong)
    {
        logger.LogDebug(
            "Gate [C2S] ClientPong (0x{Opcode:X8}, FileTimeUtc={FileTimeUtc}) on session {SessionId}.",
            GateOpcodes.ClientPongC2S,
            pong.Payload.FiletimeUtc,
            sessionId);
        return true;
    }

    private bool HandleClientPing(
        Guid sessionId,
        GateClientPingPacket ping,
        ChannelWriter<RawPacketFrame> outboundWriter)
    {
        byte[] payload = ping.Payload.ToByteArray();
        outboundWriter.TryWrite(new RawPacketFrame(GateOpcodes.ServerPongS2C, payload));
        logger.LogDebug(
            "Gate [C2S] ClientPing (0x{ReqOpcode:X8}) -> [S2C] ServerPong (0x{ResOpcode:X8}) on session {SessionId}.",
            GateOpcodes.ClientPingC2S,
            GateOpcodes.ServerPongS2C,
            sessionId);
        return true;
    }

    private bool HandleDisconnectNotify(Guid sessionId, GateDisconnectNotifyPacket disconnect)
    {
        _sessionAccounts.TryRemove(sessionId, out _);
        _sessionCheckedNames.TryRemove(sessionId, out _);
        logger.LogInformation(
            "Gate [C2S] DisconnectNotify (0x{Opcode:X8}, Reason={Reason}) on session {SessionId}; closing connection cleanly.",
            GateOpcodes.DisconnectNotifyC2S,
            disconnect.Payload.Reason,
            sessionId);
        return false;
    }

    private bool HandleUnknownOpcode(
        Guid sessionId,
        PacketEnvelope envelope,
        UnknownOpcodeResult unknown)
    {
        string hexDump = unknown.Payload.IsEmpty
            ? "<empty>"
            : Convert.ToHexString(unknown.Payload.Span);

        logger.LogWarning(
            "Unknown packet from session {SessionId}: Opcode=0x{OpcodeHex:X8} ({OpcodeDec}), Length={PayloadLength}, Hex={HexDump}",
            sessionId,
            unknown.Opcode,
            unknown.Opcode,
            unknown.Payload.Length,
            hexDump);

        worldCommandChannel.Writer.TryWrite(new InboundPacketCommand(sessionId, envelope));
        return true;
    }

    private bool HandleProtocolError(Guid sessionId, ProtocolErrorResult error)
    {
        _sessionAccounts.TryRemove(sessionId, out _);
        _sessionCheckedNames.TryRemove(sessionId, out _);
        logger.LogWarning(
            "Protocol error from session {SessionId}: {Reason}",
            sessionId,
            error.Reason);
        return false;
    }

    private string GetSessionAccountKey(Guid sessionId) =>
        _sessionAccounts.TryGetValue(sessionId, out string? accountKey) ? accountKey : DefaultAccountKey;

    private async ValueTask<string> ResolveCreateCharacterNameAsync(
        Guid sessionId,
        int worldCode,
        string rawName,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(rawName) &&
            !string.Equals(rawName, ClientTutorialPlaceholderName, StringComparison.Ordinal))
        {
            if (await characterRepository.IsNameAvailableAsync(worldCode, rawName, cancellationToken).ConfigureAwait(false))
            {
                return rawName;
            }

            for (int attempt = 2; attempt <= 99; attempt++)
            {
                string suffix = attempt.ToString(System.Globalization.CultureInfo.InvariantCulture);
                int maxPrefixLen = Math.Max(1, 16 - suffix.Length);
                string prefix = rawName.Length > maxPrefixLen ? rawName[..maxPrefixLen] : rawName;
                string candidate = $"{prefix}{suffix}";
                if (await characterRepository.IsNameAvailableAsync(worldCode, candidate, cancellationToken).ConfigureAwait(false))
                {
                    return candidate;
                }
            }
        }

        if (_sessionCheckedNames.TryGetValue(sessionId, out string? checkedName) &&
            await characterRepository.IsNameAvailableAsync(worldCode, checkedName, cancellationToken).ConfigureAwait(false))
        {
            return checkedName;
        }

        if (await characterRepository.IsNameAvailableAsync(worldCode, "Vaelor", cancellationToken).ConfigureAwait(false))
        {
            return "Vaelor";
        }

        return $"Adventurer_{Random.Shared.Next(1000, 9999)}";
    }

    private static string ResolveFallbackAccountKey(string clientGuid)
    {
        _ = clientGuid;
        return DefaultAccountKey;
    }

    private static int ResolveWorldId(int worldCode) => worldCode switch
    {
        84 => 10858,
        86 => 10862,
        1982 => 10866,
        1984 => 10870,
        _ => 10858
    };

    private static GateTimestamp CreateGateTimestamp(DateTimeOffset timestamp) => new()
    {
        Seconds = timestamp.ToUnixTimeSeconds(),
        Nanos = (int)((timestamp.Ticks % TimeSpan.TicksPerSecond) * 100)
    };

    private static ulong ComputeAccountUid(Guid guid)
    {
        Span<byte> bytes = stackalloc byte[16];
        guid.TryWriteBytes(bytes);
        uint value = BinaryPrimitives.ReadUInt32LittleEndian(bytes) & 0x0FFF_FFFFu;
        return value == 0 ? FallbackAccountUid : value;
    }
}
