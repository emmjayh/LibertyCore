using System.Collections.Concurrent;
using System.Globalization;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using LibertyCore.Shared.Persistence;

namespace LibertyCore.ControlApi.Endpoints;

/// <summary>
/// Implements NCSoft LIME Chat REST endpoints (lime-tl-api.plaync.com) and STOMP-over-WebSocket
/// pub/sub push (wss://lime-tl-pub.plaync.com/stomp) verified from captures/live_https_20261216_095607.log.
/// </summary>
/// <remarks>
/// Verified flow: <c>getSubscriptionInfo</c> -> STOMP <c>CONNECT</c>/<c>SUBSCRIBE /mchat/{login}</c> ->
/// <c>getJoinedRoomList</c> (all rooms, then <c>gameRoomType: ONE_ON_ONE</c>) -> <c>getMessagesBackward</c> per
/// whisper room -> <c>sendMessage</c> (REGION/WORLD/GUILD) and <c>sendWhisper</c>, each answered by a STOMP
/// <c>MESSAGE</c> push to every recipient followed by the HTTP <c>{"guid"}</c> response.
/// </remarks>
public static class LimeChatEndpoints
{
    private const string DefaultServerKey = "992";

    private static readonly LimeChatHub Hub = new();

    public static WebApplication MapLimeChatEndpoints(this WebApplication app)
    {
        // Verified [09:57:47.558 -> 09:57:47.823]:
        // POST https://lime-tl-api.plaync.com/gameClient/getSubscriptionInfo
        app.MapPost("/gameClient/getSubscriptionInfo", async (
            HttpContext ctx,
            ILoggerFactory loggerFactory,
            CancellationToken ct) =>
        {
            ApplyLimeHeaders(ctx);
            using JsonDocument? doc = await TryReadJsonAsync(ctx.Request.Body, ct);
            string characterId = GetJsonString(doc, "characterId") ?? "1";
            string serverKey = GetJsonString(doc, "serverKey") ?? DefaultServerKey;

            string? characterName = await TryLookupCharacterNameAsync(ctx, characterId, ct);
            LimeUser user = Hub.GetOrCreateUser(characterId, serverKey, characterName);
            Hub.BindAuthorization(GetAuthorization(ctx), user);

            ILogger logger = loggerFactory.CreateLogger("LibertyCore.ControlApi.LimeChat");
            logger.LogInformation(
                "LIME Chat getSubscriptionInfo CharacterId={CharId} ({Name}), ServerKey={ServerKey} -> Login={Login}, Topic={Topic}.",
                characterId,
                user.UserName,
                serverKey,
                user.Login,
                user.TopicName);

            return Results.Ok(new
            {
                mtalkToken = user.MtalkToken,
                characterId = user.CharacterId,
                subscriptionInfo = new
                {
                    topicName = user.TopicName,
                    subscribeUrl = "wss://lime-tl-pub.plaync.com/stomp",
                    login = user.Login,
                    passcode = user.Passcode,
                    serverAppDest = "/app/mchat-api"
                },
                gameRoomInfoList = Array.Empty<object>()
            });
        });

        // Verified [09:57:49.410 -> 09:57:49.639] (no filter: MATCH_MAKING/GUILD/WORLD rooms) and
        // [09:57:49.688 -> 09:57:49.918] ({"gameRoomType":"ONE_ON_ONE","maxListCount":10}: whisper rooms only).
        app.MapPost("/gameClient/getJoinedRoomList", async (HttpContext ctx, CancellationToken ct) =>
        {
            ApplyLimeHeaders(ctx);
            using JsonDocument? doc = await TryReadJsonAsync(ctx.Request.Body, ct);
            string? roomType = GetJsonString(doc, "gameRoomType");
            int maxListCount = Math.Clamp(GetJsonInt(doc, "maxListCount") ?? 100, 1, 500);

            LimeUser? caller = Hub.ResolveCaller(GetAuthorization(ctx), userNameHint: null);
            return Results.Ok(new
            {
                gameRoomInfoList = Hub.ListJoinedRooms(caller, roomType, maxListCount).Select(r => r.ToRoomInfo()).ToArray()
            });
        });

        // Verified [09:57:49.443 -> 09:57:49.652]:
        app.MapPost("/gameClient/getBlockUserList", (HttpContext ctx) =>
        {
            ApplyLimeHeaders(ctx);
            return Results.Ok(new { blockedUserList = Array.Empty<object>() });
        });

        // Verified [09:57:49.688 -> 09:57:49.913]:
        app.MapPost("/gameClient/getInvitationList", (HttpContext ctx) =>
        {
            ApplyLimeHeaders(ctx);
            return Results.Ok(new { count = 0, invitationInfoList = Array.Empty<object>() });
        });

        // Verified [09:57:49.986 -> 09:57:50.189] and [09:57:49.987 -> 09:57:50.214]:
        // {"gameRoomKeyInfo":{...},"maxListCount":10} -> newest-first messageInfoList with backward/forward cursors.
        app.MapPost("/gameClient/getMessagesBackward", async (HttpContext ctx, CancellationToken ct) =>
        {
            ApplyLimeHeaders(ctx);
            using JsonDocument? doc = await TryReadJsonAsync(ctx.Request.Body, ct);
            RoomKey key = ReadRoomKey(doc?.RootElement, new RoomKey("WORLD", DefaultServerKey, DefaultServerKey));
            int maxListCount = Math.Clamp(GetJsonInt(doc, "maxListCount") ?? 10, 1, LimeRoom.HistoryCapacity);

            // TODO: Unverified wire field — the paging cursor request field was not exercised in the capture,
            // so only the newest page (maxListCount) is served.
            if (!Hub.TryGetRoom(key, out LimeRoom? room))
            {
                return Results.Ok(new
                {
                    roomId = "0",
                    gameRoomKeyInfo = key.ToJson(),
                    messageCount = 0,
                    messageInfoList = Array.Empty<object>()
                });
            }

            IReadOnlyList<LimeMessage> page = room.GetNewest(maxListCount);
            return Results.Ok(new
            {
                roomId = room.GameRoomId.ToString(CultureInfo.InvariantCulture),
                gameRoomKeyInfo = key.ToJson(),
                backwardCursor = page.Count > 0 ? page[^1].GuidText : null,
                forwardCursor = page.Count > 0 ? page[0].GuidText : null,
                messageCount = page.Count,
                messageInfoList = page.Select(m => m.ToHistoryInfo()).ToArray()
            });
        });

        // Verified [09:58:01.084] (REGION), [09:58:04.961] (WORLD), [09:58:09.849] (GUILD):
        // POST https://lime-tl-api.plaync.com/gameClient/sendMessage
        app.MapPost("/gameClient/sendMessage", async (
            HttpContext ctx,
            ILoggerFactory loggerFactory,
            CancellationToken ct) =>
        {
            ApplyLimeHeaders(ctx);
            using JsonDocument? doc = await TryReadJsonAsync(ctx.Request.Body, ct);
            string traceId = GetTraceId(ctx);

            RoomKey key = ReadRoomKey(doc?.RootElement, new RoomKey("REGION", DefaultServerKey, DefaultServerKey));
            MessageBody body = ReadMessageBody(doc?.RootElement);
            LimeUser sender = Hub.ResolveCaller(GetAuthorization(ctx), body.UserName) ?? Hub.GetOrCreateUser("0", key.ServerKey, body.UserName);
            sender.UserName = body.UserName ?? sender.UserName;

            LimeMessage message = await Hub.PublishRoomMessageAsync(traceId, key, sender, body, ct);

            ILogger logger = loggerFactory.CreateLogger("LibertyCore.ControlApi.LimeChat");
            logger.LogInformation(
                "LIME Chat sendMessage [{RoomType}:{RoomKey}] <{UserName}>: {Content} (Guid={Guid}, Clients={Clients}).",
                key.Type,
                key.Key,
                sender.UserName,
                body.Content,
                message.GuidText,
                Hub.ConnectedClientCount);

            return Results.Ok(new { guid = message.GuidText });
        });

        // Verified [09:58:22.366 -> 09:58:22.628]:
        // POST https://lime-tl-api.plaync.com/gameClient/sendWhisper
        // {"gameUserKey":{"characterId","serverKey"},"gameMessageInfo":{...,"receiverCharacterId"}}
        app.MapPost("/gameClient/sendWhisper", async (
            HttpContext ctx,
            ILoggerFactory loggerFactory,
            CancellationToken ct) =>
        {
            ApplyLimeHeaders(ctx);
            using JsonDocument? doc = await TryReadJsonAsync(ctx.Request.Body, ct);
            string traceId = GetTraceId(ctx);
            ILogger logger = loggerFactory.CreateLogger("LibertyCore.ControlApi.LimeChat");

            MessageBody body = ReadMessageBody(doc?.RootElement);
            string? receiverCharId = null;
            string receiverServerKey = DefaultServerKey;
            if (doc is not null && doc.RootElement.TryGetProperty("gameUserKey", out JsonElement userKey))
            {
                receiverCharId = GetString(userKey, "characterId");
                receiverServerKey = GetString(userKey, "serverKey") ?? receiverServerKey;
            }

            receiverCharId ??= body.ReceiverCharacterId;
            if (string.IsNullOrWhiteSpace(receiverCharId))
            {
                logger.LogWarning("LIME Chat sendWhisper rejected: missing gameUserKey.characterId.");
                return Results.BadRequest(new { code = "INVALID_PARAMETER", message = "gameUserKey.characterId is required" });
            }

            LimeUser sender = Hub.ResolveCaller(GetAuthorization(ctx), body.UserName) ?? Hub.GetOrCreateUser("0", receiverServerKey, body.UserName);
            sender.UserName = body.UserName ?? sender.UserName;

            string? receiverName = Hub.TryGetUser(receiverCharId)?.UserName
                ?? await TryLookupCharacterNameAsync(ctx, receiverCharId, ct);
            LimeUser receiver = Hub.GetOrCreateUser(receiverCharId, receiverServerKey, receiverName);

            LimeMessage message = await Hub.PublishWhisperAsync(traceId, sender, receiver, body, ct);

            logger.LogInformation(
                "LIME Chat sendWhisper <{UserName}> -> <{Target}> (CharId={TargetId}): {Content} (Guid={Guid}).",
                sender.UserName,
                receiver.UserName,
                receiver.CharacterId,
                body.Content,
                message.GuidText);

            return Results.Ok(new { guid = message.GuidText });
        });

        // Verified [09:57:48.406 -> 09:57:48.608 -> 09:57:48.956]:
        // GET wss://lime-tl-pub.plaync.com/stomp (STOMP 1.0/1.1/1.2 over WebSocket)
        app.Map("/stomp", async (HttpContext ctx, ILoggerFactory loggerFactory) =>
        {
            if (!ctx.WebSockets.IsWebSocketRequest)
            {
                ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            string? chosenSubProtocol = ctx.WebSockets.WebSocketRequestedProtocols
                .FirstOrDefault(p => p.Contains("stomp", StringComparison.OrdinalIgnoreCase))
                ?? "v10.stomp";

            using WebSocket socket = await ctx.WebSockets.AcceptWebSocketAsync(chosenSubProtocol);
            ILogger logger = loggerFactory.CreateLogger("LibertyCore.ControlApi.LimeStomp");
            await Hub.HandleStompConnectionAsync(socket, logger, ctx.RequestAborted);
        });

        return app;
    }

    private static void ApplyLimeHeaders(HttpContext ctx)
    {
        ctx.Response.Headers["Lime-Trace-Id"] = GetTraceId(ctx);
        ctx.Response.Headers["Lime-API-Version"] = "130";
    }

    private static string GetTraceId(HttpContext ctx)
    {
        if (ctx.Items.TryGetValue("Lime-Trace-Id", out object? cached) && cached is string s)
        {
            return s;
        }

        string traceId = ctx.Request.Headers["Lime-Trace-Id"].FirstOrDefault() ?? Guid.NewGuid().ToString("N");
        ctx.Items["Lime-Trace-Id"] = traceId;
        return traceId;
    }

    private static string? GetAuthorization(HttpContext ctx) =>
        ctx.Request.Headers.Authorization.FirstOrDefault() is { Length: > 0 } auth ? auth : null;

    private static async Task<string?> TryLookupCharacterNameAsync(HttpContext ctx, string characterId, CancellationToken ct)
    {
        if (!ulong.TryParse(characterId, NumberStyles.None, CultureInfo.InvariantCulture, out ulong id) || id == 0)
        {
            return null;
        }

        ICharacterRepository? repository = ctx.RequestServices.GetService<ICharacterRepository>();
        if (repository is null)
        {
            return null;
        }

        try
        {
            CharacterEntity? character = await repository.GetByCharacterIdAsync(id, ct);
            return string.IsNullOrWhiteSpace(character?.Name) ? null : character.Name;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Chat must keep working when PostgreSQL is unavailable; names fall back to LIME-supplied values.
            return null;
        }
    }

    private static async Task<JsonDocument?> TryReadJsonAsync(Stream body, CancellationToken ct)
    {
        try
        {
            return await JsonDocument.ParseAsync(body, cancellationToken: ct);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static RoomKey ReadRoomKey(JsonElement? root, RoomKey fallback)
    {
        if (root is not { ValueKind: JsonValueKind.Object } r || !r.TryGetProperty("gameRoomKeyInfo", out JsonElement rk))
        {
            return fallback;
        }

        return new RoomKey(
            (GetString(rk, "type") ?? fallback.Type).ToUpperInvariant(),
            GetString(rk, "serverKey") ?? fallback.ServerKey,
            GetString(rk, "roomKey") ?? fallback.Key);
    }

    private static MessageBody ReadMessageBody(JsonElement? root)
    {
        if (root is not { ValueKind: JsonValueKind.Object } r || !r.TryGetProperty("gameMessageInfo", out JsonElement mi))
        {
            return new MessageBody(null, "PUBLISH", "NORMAL", "", "{\"PlatformType\":\"PC\"}", null);
        }

        return new MessageBody(
            GetString(mi, "userName"),
            GetString(mi, "type") ?? "PUBLISH",
            GetString(mi, "subType") ?? "NORMAL",
            GetString(mi, "content") ?? GetString(mi, "originalContent") ?? "",
            GetString(mi, "optional") ?? "{\"PlatformType\":\"PC\"}",
            GetString(mi, "receiverCharacterId"));
    }

    private static string? GetJsonString(JsonDocument? doc, string prop) =>
        doc is not null ? GetString(doc.RootElement, prop) : null;

    private static int? GetJsonInt(JsonDocument? doc, string prop) =>
        doc is not null &&
        doc.RootElement.ValueKind == JsonValueKind.Object &&
        doc.RootElement.TryGetProperty(prop, out JsonElement el) &&
        el.ValueKind == JsonValueKind.Number &&
        el.TryGetInt32(out int v)
            ? v
            : null;

    private static string? GetString(JsonElement el, string prop)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(prop, out JsonElement val))
        {
            return null;
        }

        return val.ValueKind switch
        {
            JsonValueKind.String => val.GetString(),
            JsonValueKind.Number => val.GetRawText(),
            _ => null
        };
    }

    private static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private sealed record MessageBody(
        string? UserName,
        string Type,
        string SubType,
        string Content,
        string Optional,
        string? ReceiverCharacterId);

    private sealed record RoomKey(string Type, string ServerKey, string Key)
    {
        public string Name => $"tl.{Type}.{Key}";

        public object ToJson() => new { type = Type, serverKey = ServerKey, roomKey = Key };
    }

    private sealed class LimeUser(string characterId, string serverKey, string userName)
    {
        public string CharacterId { get; } = characterId;
        public string ServerKey { get; } = serverKey;
        public string UserName { get; set; } = userName;
        public string Login { get; } = $"LC{Guid.NewGuid():N}"[..20];
        public string Passcode { get; } = Guid.NewGuid().ToString("N")[..20];
        public string TopicName => $"/mchat/{Login}";

        // Retail gameUserIds are 19-digit snowflakes (e.g. 1449867344280589312); derive a stable local one per character.
        public long GameUserId { get; } = 1_449_000_000_000_000_000L +
            (long.TryParse(characterId, NumberStyles.None, CultureInfo.InvariantCulture, out long cid) ? cid % 1_000_000_000_000L : 0L);

        public string GameUserIdText => GameUserId.ToString(CultureInfo.InvariantCulture);

        /// <summary>JWT body (without the <c>Bearer </c> scheme) the client echoes back in later Authorization headers.</summary>
        public string MtalkJwt => _mtalkJwt ??= "eyJ0eXAiOiJKV1QiLCJhbGciOiJIUzI1NiJ9." +
            Convert.ToBase64String(Encoding.UTF8.GetBytes(
                $"{{\"exp\":{DateTimeOffset.UtcNow.AddDays(30).ToUnixTimeSeconds()},\"token\":\"{Passcode}\"}}")) +
            ".LibertyCoreLocalSig";

        public string MtalkToken => $"Bearer {MtalkJwt}";

        private string? _mtalkJwt;
    }

    private sealed class LimeMessage
    {
        public required long Guid { get; init; }
        public required long DateCreatedMs { get; init; }
        public required LimeRoom Room { get; init; }
        public required LimeUser Sender { get; init; }
        public required string SenderName { get; init; }
        public required MessageBody Body { get; init; }
        public LimeUser? Receiver { get; init; }

        public string GuidText => Guid.ToString(CultureInfo.InvariantCulture);

        // Verified messageInfoList entry shape (getMessagesBackward [09:57:50.189]).
        public Dictionary<string, object?> ToHistoryInfo()
        {
            var info = new Dictionary<string, object?>
            {
                ["guid"] = GuidText,
                ["gameUserId"] = Sender.GameUserIdText,
                ["playNcCharId"] = Sender.CharacterId,
                ["userName"] = SenderName,
                ["type"] = Body.Type,
                ["subType"] = Body.SubType,
                ["content"] = Body.Content,
                ["attribute"] = "BINARY",
                ["optional"] = Body.Optional,
                ["deleted"] = false,
                ["dateCreated"] = DateCreatedMs.ToString(CultureInfo.InvariantCulture),
                ["gameUserInfo"] = new
                {
                    gameUserId = Sender.GameUserIdText,
                    gameCode = "tl",
                    serverId = Sender.ServerKey,
                    characterId = Sender.CharacterId,
                    characterName = SenderName,
                    rankName = ""
                },
                ["userServerKey"] = Sender.ServerKey,
                ["hasReplacedContent"] = false
            };

            if (Receiver is not null)
            {
                info["receiverCharacterId"] = Receiver.CharacterId;
                info["receiverServerId"] = Receiver.ServerKey;
                info["receiverUserName"] = Receiver.UserName;
            }

            info["language"] = "en";
            info["locale"] = "en-US";
            info["country"] = "AU";
            info["isFromGame"] = true;
            info["externalAccounts"] = Array.Empty<object>();
            return info;
        }

        // Verified STOMP MESSAGE jsonData shapes ([09:58:01.341] REGION, [09:58:05.194] WORLD, [09:58:10.092] GUILD,
        // [09:58:22.628] ONE_ON_ONE). REGION pushes carry roomId "-1" and no role; channel rooms carry role "JOINER".
        public Dictionary<string, object?> ToPushData()
        {
            var data = new Dictionary<string, object?>
            {
                ["guid"] = GuidText,
                ["dateCreated"] = DateCreatedMs.ToString(CultureInfo.InvariantCulture),
                ["gameCode"] = "TL",
                ["gameUserId"] = Sender.GameUserIdText,
                ["roomId"] = Room.Key.Type == "REGION" ? "-1" : Room.GameRoomId.ToString(CultureInfo.InvariantCulture),
                ["playNcCharId"] = Sender.CharacterId,
                ["userName"] = SenderName
            };

            if (Receiver is not null)
            {
                data["receiverCharacterId"] = Receiver.CharacterId;
                data["receiverUserName"] = Receiver.UserName;
            }

            data["serverId"] = Sender.ServerKey;
            if (Receiver is not null)
            {
                data["receiverServerId"] = Receiver.ServerKey;
            }

            data["alias"] = SenderName;
            data["hasCastle"] = false;
            data["type"] = Body.Type;
            data["subType"] = Body.SubType;
            data["content"] = Body.Content;
            data["initialContent"] = Body.Content;
            data["attribute"] = "BINARY";
            data["optional"] = Body.Optional;
            data["gameRoomKeyInfo"] = Room.Key.ToJson();
            if (Receiver is null && Room.Key.Type != "REGION")
            {
                data["role"] = "JOINER";
            }

            data["isFromGame"] = true;
            data["senderGameCode"] = "TL";
            data["guildId"] = Room.Key.Type == "GUILD" ? Room.Key.Key : "0";
            if (Receiver is not null)
            {
                data["receiverGameCode"] = "TL";
                data["receiverGameUserId"] = Receiver.GameUserIdText;
            }
            else
            {
                data["receiverGameUserId"] = "null";
            }

            data["hasReplacedContent"] = false;
            data["replacedMessageInfoList"] = Array.Empty<object>();
            data["language"] = "en";
            data["country"] = "AU";
            data["locale"] = "en-US";
            data["externalAccounts"] = Array.Empty<object>();
            return data;
        }
    }

    private sealed class LimeRoom(RoomKey key, long gameRoomId, long dateCreatedMs)
    {
        public const int HistoryCapacity = 200;

        private readonly Lock _gate = new();
        private readonly LinkedList<LimeMessage> _history = new();
        private readonly HashSet<string> _memberCharacterIds = new(StringComparer.Ordinal);

        public RoomKey Key { get; } = key;
        public long GameRoomId { get; } = gameRoomId;
        public long DateCreatedMs { get; } = dateCreatedMs;

        /// <summary>World-wide channels every character implicitly joins.</summary>
        public bool IsOpenChannel => Key.Type is "WORLD" or "MATCH_MAKING";

        public void AddMember(string characterId)
        {
            lock (_gate)
            {
                _memberCharacterIds.Add(characterId);
            }
        }

        public bool HasMember(string characterId)
        {
            lock (_gate)
            {
                return _memberCharacterIds.Contains(characterId);
            }
        }

        public IReadOnlyCollection<string> MemberSnapshot()
        {
            lock (_gate)
            {
                return [.. _memberCharacterIds];
            }
        }

        public void Append(LimeMessage message)
        {
            lock (_gate)
            {
                _history.AddLast(message);
                while (_history.Count > HistoryCapacity)
                {
                    _history.RemoveFirst();
                }
            }
        }

        public IReadOnlyList<LimeMessage> GetNewest(int count)
        {
            lock (_gate)
            {
                var page = new List<LimeMessage>(Math.Min(count, _history.Count));
                for (LinkedListNode<LimeMessage>? node = _history.Last; node is not null && page.Count < count; node = node.Previous)
                {
                    page.Add(node.Value);
                }

                return page;
            }
        }

        // Verified gameRoomInfoList entry shape ([09:57:49.639]); rooms without messages omit the last-message fields.
        public Dictionary<string, object?> ToRoomInfo()
        {
            LimeMessage? last;
            int members;
            lock (_gate)
            {
                last = _history.Last?.Value;
                members = _memberCharacterIds.Count;
            }

            var info = new Dictionary<string, object?>
            {
                ["gameRoomKeyInfo"] = Key.ToJson(),
                ["gameCode"] = "tl",
                ["name"] = Key.Name,
                ["memberCount"] = members,
                ["maxMemberCount"] = int.MaxValue,
                ["voiceMemberCount"] = 0
            };

            if (last is not null)
            {
                info["lastMessageContent"] = last.Body.Content;
                info["dateLastMessagePublished"] = last.DateCreatedMs;
                info["lastMessageGuid"] = last.GuidText;
            }

            info["dateCreated"] = DateCreatedMs;
            info["deleted"] = false;
            info["gameRoomId"] = GameRoomId;
            info["adminGameUserId"] = 0L;
            return info;
        }
    }

    private sealed class StompClient
    {
        public required WebSocket Socket { get; init; }
        public SemaphoreSlim SendLock { get; } = new(1, 1);
        public string Login { get; set; } = "LibertyCoreUser";
        public string TopicName { get; set; } = "/mchat/LibertyCoreUser";
        public string SubscriptionId { get; set; } = "sub-0";
        public string? CharacterId { get; set; }
        public TimeSpan HeartbeatInterval { get; set; } = TimeSpan.Zero;
    }

    private sealed class LimeChatHub
    {
        // Retail server heart-beat advertisement ([09:57:48.956] CONNECTED heart-beat:30000,30000).
        private const int ServerHeartbeatMs = 30_000;

        private readonly ConcurrentDictionary<string, LimeUser> _usersByCharacter = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, LimeUser> _usersByLogin = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, LimeUser> _usersByAuthorization = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<RoomKey, LimeRoom> _rooms = new();
        private readonly ConcurrentDictionary<Guid, StompClient> _clients = new();
        private long _guidSeq = 1_450_400_000_000_000_000L;
        private long _roomIdSeq = 1_450_390_000_000_000_000L;
        private long _msgIdSeq = 42_681_600L;

        public LimeChatHub()
        {
            // Verified retail channel rooms from getJoinedRoomList [09:57:49.639].
            _rooms[new RoomKey("WORLD", DefaultServerKey, DefaultServerKey)] =
                new LimeRoom(new RoomKey("WORLD", DefaultServerKey, DefaultServerKey), 1435281525037962240L, 1793771781810L);
            _rooms[new RoomKey("MATCH_MAKING", DefaultServerKey, DefaultServerKey)] =
                new LimeRoom(new RoomKey("MATCH_MAKING", DefaultServerKey, DefaultServerKey), 1435281526942176256L, 1793771782264L);
        }

        public int ConnectedClientCount => _clients.Count;

        public LimeUser GetOrCreateUser(string characterId, string serverKey, string? userName)
        {
            LimeUser user = _usersByCharacter.GetOrAdd(characterId, cid =>
            {
                var created = new LimeUser(cid, serverKey, userName ?? $"Adventurer{cid}");
                _usersByLogin[created.Login] = created;
                return created;
            });

            if (!string.IsNullOrWhiteSpace(userName))
            {
                user.UserName = userName;
            }

            foreach (LimeRoom room in _rooms.Values.Where(r => r.IsOpenChannel))
            {
                room.AddMember(user.CharacterId);
            }

            return user;
        }

        public LimeUser? TryGetUser(string characterId) =>
            _usersByCharacter.TryGetValue(characterId, out LimeUser? user) ? user : null;

        public void BindAuthorization(string? authorization, LimeUser user)
        {
            if (authorization is not null)
            {
                _usersByAuthorization[authorization] = user;
            }

            _usersByAuthorization[user.MtalkToken] = user;
            _usersByAuthorization[user.MtalkJwt] = user;
        }

        /// <summary>
        /// Resolves the calling character: by the Authorization header bound at <c>getSubscriptionInfo</c>,
        /// then by the LIME-supplied <c>userName</c>, then (single local player) the only known user.
        /// </summary>
        public LimeUser? ResolveCaller(string? authorization, string? userNameHint)
        {
            if (authorization is not null)
            {
                if (_usersByAuthorization.TryGetValue(authorization, out LimeUser? byAuth))
                {
                    return byAuth;
                }

                LimeUser? byToken = _usersByCharacter.Values.FirstOrDefault(u =>
                    authorization.Contains(u.MtalkJwt, StringComparison.Ordinal));
                if (byToken is not null)
                {
                    _usersByAuthorization[authorization] = byToken;
                    return byToken;
                }
            }

            if (!string.IsNullOrWhiteSpace(userNameHint))
            {
                LimeUser? byName = _usersByCharacter.Values.FirstOrDefault(u =>
                    string.Equals(u.UserName, userNameHint, StringComparison.OrdinalIgnoreCase));
                if (byName is not null)
                {
                    return byName;
                }
            }

            return _usersByCharacter.Count == 1 ? _usersByCharacter.Values.First() : null;
        }

        public bool TryGetRoom(RoomKey key, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out LimeRoom? room) =>
            _rooms.TryGetValue(key, out room);

        public IEnumerable<LimeRoom> ListJoinedRooms(LimeUser? caller, string? roomTypeFilter, int maxListCount)
        {
            IEnumerable<LimeRoom> rooms = _rooms.Values.Where(r =>
                r.IsOpenChannel || (caller is not null && r.HasMember(caller.CharacterId)));

            rooms = string.IsNullOrWhiteSpace(roomTypeFilter)
                // Retail unfiltered list excludes REGION (zone-scoped) and ONE_ON_ONE (fetched separately).
                ? rooms.Where(r => r.Key.Type is not ("REGION" or "ONE_ON_ONE"))
                : rooms.Where(r => string.Equals(r.Key.Type, roomTypeFilter, StringComparison.OrdinalIgnoreCase));

            return rooms
                .OrderByDescending(r => r.GetNewest(1).FirstOrDefault()?.DateCreatedMs ?? r.DateCreatedMs)
                .Take(maxListCount);
        }

        public async Task<LimeMessage> PublishRoomMessageAsync(
            string traceId,
            RoomKey key,
            LimeUser sender,
            MessageBody body,
            CancellationToken ct)
        {
            LimeRoom room = _rooms.GetOrAdd(key, k => new LimeRoom(k, Interlocked.Increment(ref _roomIdSeq), NowMs()));
            room.AddMember(sender.CharacterId);

            LimeMessage message = NewMessage(room, sender, body, receiver: null);
            room.Append(message);

            // TODO: Unverified wire field — GUILD/PARTY/REGION membership is owned by the game server; with no
            // local guild/party/zone roster wired into LIME yet, non-whisper rooms fan out to every connected client.
            await PushAsync(traceId, message, _clients.Values, ct);
            return message;
        }

        public async Task<LimeMessage> PublishWhisperAsync(
            string traceId,
            LimeUser sender,
            LimeUser receiver,
            MessageBody body,
            CancellationToken ct)
        {
            // Verified ONE_ON_ONE room key = both gameUserIds concatenated, lower id first
            // (e.g. "1437921269244008448" + "1449867344280589312"), on serverKey "PURPLE".
            (long low, long high) = sender.GameUserId <= receiver.GameUserId
                ? (sender.GameUserId, receiver.GameUserId)
                : (receiver.GameUserId, sender.GameUserId);
            var key = new RoomKey(
                "ONE_ON_ONE",
                "PURPLE",
                low.ToString(CultureInfo.InvariantCulture) + high.ToString(CultureInfo.InvariantCulture));

            LimeRoom room = _rooms.GetOrAdd(key, k => new LimeRoom(k, Interlocked.Increment(ref _roomIdSeq), NowMs()));
            room.AddMember(sender.CharacterId);
            room.AddMember(receiver.CharacterId);

            LimeMessage message = NewMessage(room, sender, body, receiver);
            room.Append(message);

            IEnumerable<StompClient> targets = _clients.Values.Where(c =>
                c.CharacterId is not null && (c.CharacterId == sender.CharacterId || c.CharacterId == receiver.CharacterId));
            await PushAsync(traceId, message, targets, ct);
            return message;
        }

        public async Task HandleStompConnectionAsync(WebSocket socket, ILogger logger, CancellationToken ct)
        {
            Guid clientId = Guid.NewGuid();
            var client = new StompClient { Socket = socket };
            _clients[clientId] = client;

            using var connectionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Task heartbeatTask = RunHeartbeatLoopAsync(client, connectionCts.Token);

            byte[] buffer = new byte[16384];
            char[] chars = new char[Encoding.UTF8.GetMaxCharCount(buffer.Length)];
            Decoder decoder = Encoding.UTF8.GetDecoder();
            var frameBuf = new StringBuilder();
            logger.LogInformation("LIME STOMP WebSocket connected ({ClientId}).", clientId);

            try
            {
                while (socket.State == WebSocketState.Open && !ct.IsCancellationRequested)
                {
                    WebSocketReceiveResult result = await socket.ReceiveAsync(buffer, ct);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        break;
                    }

                    if (result.Count <= 0)
                    {
                        continue;
                    }

                    // Stateful decoder keeps multi-byte UTF-8 sequences intact across receive boundaries.
                    int charCount = decoder.GetChars(buffer, 0, result.Count, chars, 0, flush: false);
                    frameBuf.Append(chars, 0, charCount);

                    // STOMP frames terminate with NUL (\0); heart-beats are bare EOLs between frames.
                    while (true)
                    {
                        string current = frameBuf.ToString();
                        int nulIdx = current.IndexOf('\0');
                        if (nulIdx < 0)
                        {
                            if (current.Length > 0 && current.Trim('\r', '\n').Length == 0)
                            {
                                frameBuf.Clear();
                            }

                            break;
                        }

                        string rawFrame = current[..nulIdx];
                        frameBuf.Remove(0, nulIdx + 1);
                        if (!await ProcessStompFrameAsync(client, rawFrame, logger, ct))
                        {
                            return;
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (WebSocketException ex)
            {
                logger.LogDebug(ex, "LIME STOMP WebSocket {ClientId} dropped.", clientId);
            }
            finally
            {
                _clients.TryRemove(clientId, out _);
                await connectionCts.CancelAsync();
                try { await heartbeatTask; } catch (OperationCanceledException) { }

                logger.LogInformation("LIME STOMP WebSocket disconnected ({ClientId}, Login={Login}).", clientId, client.Login);
                if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                {
                    try
                    {
                        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "closed", CancellationToken.None);
                    }
                    catch (WebSocketException)
                    {
                    }
                }
            }
        }

        private static async Task RunHeartbeatLoopAsync(StompClient client, CancellationToken ct)
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            DateTime lastBeat = DateTime.UtcNow;
            try
            {
                while (await timer.WaitForNextTickAsync(ct))
                {
                    if (client.HeartbeatInterval <= TimeSpan.Zero || client.Socket.State != WebSocketState.Open)
                    {
                        continue;
                    }

                    if (DateTime.UtcNow - lastBeat >= client.HeartbeatInterval)
                    {
                        lastBeat = DateTime.UtcNow;
                        await SendStompRawAsync(client, "\n", ct);
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
        }

        /// <returns><see langword="false"/> when the client asked to DISCONNECT.</returns>
        private async Task<bool> ProcessStompFrameAsync(StompClient client, string rawFrame, ILogger logger, CancellationToken ct)
        {
            string trimmed = rawFrame.TrimStart('\r', '\n');
            if (string.IsNullOrWhiteSpace(trimmed))
            {
                return true;
            }

            string[] lines = trimmed.Split('\n');
            string command = lines[0].Trim().ToUpperInvariant();
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 1; i < lines.Length; i++)
            {
                string line = lines[i].TrimEnd('\r');
                if (string.IsNullOrEmpty(line))
                {
                    break;
                }

                int colon = line.IndexOf(':');
                if (colon > 0)
                {
                    headers.TryAdd(line[..colon].Trim(), line[(colon + 1)..].Trim());
                }
            }

            switch (command)
            {
                case "CONNECT":
                case "STOMP":
                    if (headers.TryGetValue("login", out string? login) && !string.IsNullOrWhiteSpace(login))
                    {
                        client.Login = login;
                        client.TopicName = $"/mchat/{login}";
                        if (_usersByLogin.TryGetValue(login, out LimeUser? user))
                        {
                            client.CharacterId = user.CharacterId;
                        }
                    }

                    client.HeartbeatInterval = NegotiateHeartbeat(headers.GetValueOrDefault("heart-beat"));
                    await SendStompRawAsync(
                        client,
                        $"CONNECTED\nversion:1.2\nheart-beat:{ServerHeartbeatMs},{ServerHeartbeatMs}\nuser-name:{client.Login}\n\n\0",
                        ct);
                    logger.LogInformation(
                        "LIME STOMP CONNECTED user-name={Login} (CharacterId={CharId}, Heartbeat={Heartbeat}).",
                        client.Login,
                        client.CharacterId ?? "?",
                        client.HeartbeatInterval);
                    break;

                case "SUBSCRIBE":
                    if (headers.TryGetValue("destination", out string? dest) && !string.IsNullOrWhiteSpace(dest))
                    {
                        client.TopicName = dest;
                    }

                    if (headers.TryGetValue("id", out string? subId) && !string.IsNullOrWhiteSpace(subId))
                    {
                        client.SubscriptionId = subId;
                    }

                    logger.LogInformation("LIME STOMP SUBSCRIBE dest={Dest}, sub={SubId}.", client.TopicName, client.SubscriptionId);
                    break;

                case "UNSUBSCRIBE":
                    logger.LogDebug("LIME STOMP UNSUBSCRIBE sub={SubId}.", headers.GetValueOrDefault("id"));
                    break;

                case "DISCONNECT":
                    // Verified [09:58:25.746 -> 09:58:25.940]: DISCONNECT receipt:dis-1 -> RECEIPT receipt-id:dis-1.
                    if (headers.TryGetValue("receipt", out string? receiptId) && !string.IsNullOrWhiteSpace(receiptId))
                    {
                        await SendStompRawAsync(client, $"RECEIPT\nreceipt-id:{receiptId}\n\n\0", ct);
                    }

                    return false;

                default:
                    // TODO: Unverified wire field — SEND to serverAppDest (/app/mchat-api) was never observed; chat
                    // publishes go through the REST sendMessage/sendWhisper endpoints.
                    logger.LogWarning(
                        "LIME STOMP unhandled frame {Command} ({Len} chars): {Frame}",
                        command,
                        trimmed.Length,
                        trimmed.Length > 256 ? trimmed[..256] : trimmed);
                    break;
            }

            return true;
        }

        /// <summary>STOMP heart-beat negotiation: the server sends every max(sx, cy) ms unless the client sent cy = 0.</summary>
        private static TimeSpan NegotiateHeartbeat(string? clientHeader)
        {
            if (string.IsNullOrWhiteSpace(clientHeader))
            {
                return TimeSpan.Zero;
            }

            string[] parts = clientHeader.Split(',');
            if (parts.Length != 2 || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int cy) || cy <= 0)
            {
                return TimeSpan.Zero;
            }

            return TimeSpan.FromMilliseconds(Math.Max(ServerHeartbeatMs, cy));
        }

        private LimeMessage NewMessage(LimeRoom room, LimeUser sender, MessageBody body, LimeUser? receiver) => new()
        {
            Guid = Interlocked.Increment(ref _guidSeq),
            DateCreatedMs = NowMs(),
            Room = room,
            Sender = sender,
            SenderName = body.UserName ?? sender.UserName,
            Body = body,
            Receiver = receiver
        };

        private async Task PushAsync(string traceId, LimeMessage message, IEnumerable<StompClient> targets, CancellationToken ct)
        {
            string bodyJson = JsonSerializer.Serialize(new
            {
                tid = traceId,
                type = "MESSAGE",
                method = "GAME",
                jsonData = message.ToPushData()
            });

            int bodyByteLen = Encoding.UTF8.GetByteCount(bodyJson);
            string messageId = $"{Guid.NewGuid():D}-{Interlocked.Increment(ref _msgIdSeq)}";

            foreach (StompClient client in targets)
            {
                if (client.Socket.State != WebSocketState.Open)
                {
                    continue;
                }

                string stompFrame =
                    "MESSAGE\n" +
                    $"destination:{client.TopicName}\n" +
                    "content-type:application/json\n" +
                    $"subscription:{client.SubscriptionId}\n" +
                    $"message-id:{messageId}\n" +
                    $"content-length:{bodyByteLen}\n\n" +
                    $"{bodyJson}\0";

                await SendStompRawAsync(client, stompFrame, ct);
            }
        }

        private static async Task SendStompRawAsync(StompClient client, string frame, CancellationToken ct)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(frame);
            await client.SendLock.WaitAsync(ct);
            try
            {
                if (client.Socket.State == WebSocketState.Open)
                {
                    await client.Socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, ct);
                }
            }
            catch (WebSocketException)
            {
                // Peer vanished mid-send; the receive loop observes the closed socket and cleans up.
            }
            finally
            {
                client.SendLock.Release();
            }
        }
    }

}
