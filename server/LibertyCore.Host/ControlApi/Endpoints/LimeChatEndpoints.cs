using System.Collections.Concurrent;
using System.Globalization;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace LibertyCore.ControlApi.Endpoints;

/// <summary>
/// Implements NCSoft LIME Chat REST endpoints (lime-tl-api.plaync.com) and STOMP-over-WebSocket
/// pub/sub push (wss://lime-tl-pub.plaync.com/stomp) verified from captures/live_https_20261216_095607.log.
/// </summary>
public static class LimeChatEndpoints
{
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
            string serverKey = GetJsonString(doc, "serverKey") ?? "992";

            LimeUserSession session = Hub.GetOrCreateSession(characterId, serverKey);

            ILogger logger = loggerFactory.CreateLogger("LibertyCore.ControlApi.LimeChat");
            logger.LogInformation(
                "LIME Chat getSubscriptionInfo CharacterId={CharId}, ServerKey={ServerKey} -> Login={Login}, Topic={Topic}.",
                characterId,
                serverKey,
                session.Login,
                session.TopicName);

            return Results.Ok(new
            {
                mtalkToken = session.MtalkToken,
                characterId = session.CharacterId,
                subscriptionInfo = new
                {
                    topicName = session.TopicName,
                    subscribeUrl = "wss://lime-tl-pub.plaync.com/stomp",
                    login = session.Login,
                    passcode = session.Passcode,
                    serverAppDest = "/app/mchat-api"
                },
                gameRoomInfoList = Array.Empty<object>()
            });
        });

        // Verified [09:57:49.410 -> 09:57:49.639]:
        // POST https://lime-tl-api.plaync.com/gameClient/getJoinedRoomList
        app.MapPost("/gameClient/getJoinedRoomList", (HttpContext ctx) =>
        {
            ApplyLimeHeaders(ctx);
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            return Results.Ok(new
            {
                gameRoomInfoList = new object[]
                {
                    new
                    {
                        gameRoomKeyInfo = new { type = "WORLD", serverKey = "992", roomKey = "992" },
                        gameCode = "tl",
                        name = "tl.WORLD.992",
                        memberCount = Math.Max(1, Hub.ConnectedClientCount),
                        maxMemberCount = int.MaxValue,
                        voiceMemberCount = 0,
                        lastMessageContent = Hub.GetLastRoomMessage("WORLD", "992"),
                        dateLastMessagePublished = nowMs,
                        lastMessageGuid = Hub.LastMessageGuid.ToString(CultureInfo.InvariantCulture),
                        dateCreated = 1793771782264L,
                        deleted = false,
                        gameRoomId = 1435281525037962240L,
                        adminGameUserId = 0L
                    },
                    new
                    {
                        gameRoomKeyInfo = new { type = "MATCH_MAKING", serverKey = "992", roomKey = "992" },
                        gameCode = "tl",
                        name = "tl.MATCH_MAKING.992",
                        memberCount = Math.Max(1, Hub.ConnectedClientCount),
                        maxMemberCount = int.MaxValue,
                        voiceMemberCount = 0,
                        lastMessageContent = "",
                        dateLastMessagePublished = nowMs,
                        lastMessageGuid = Hub.LastMessageGuid.ToString(CultureInfo.InvariantCulture),
                        dateCreated = 1793771782264L,
                        deleted = false,
                        gameRoomId = 1435281526942176256L,
                        adminGameUserId = 0L
                    }
                }
            });
        });

        // Verified [09:57:49.443 -> 09:57:49.652]:
        app.MapPost("/gameClient/getBlockUserList", (HttpContext ctx) =>
        {
            ApplyLimeHeaders(ctx);
            return Results.Ok(new { blockedUserList = Array.Empty<object>() });
        });

        // Verified [09:57:49.688 -> 09:57:49.870]:
        app.MapPost("/gameClient/getInvitationList", (HttpContext ctx) =>
        {
            ApplyLimeHeaders(ctx);
            return Results.Ok(new { count = 0, invitationInfoList = Array.Empty<object>() });
        });

        // Verified [09:57:49.986]:
        app.MapPost("/gameClient/getMessagesBackward", (HttpContext ctx) =>
        {
            ApplyLimeHeaders(ctx);
            return Results.Ok(new { messageList = Array.Empty<object>() });
        });

        // Verified [09:58:01.084], [09:58:04.961], [09:58:09.849]:
        // POST https://lime-tl-api.plaync.com/gameClient/sendMessage
        app.MapPost("/gameClient/sendMessage", async (
            HttpContext ctx,
            ILoggerFactory loggerFactory,
            CancellationToken ct) =>
        {
            ApplyLimeHeaders(ctx);
            using JsonDocument? doc = await TryReadJsonAsync(ctx.Request.Body, ct);
            string traceId = ctx.Request.Headers["Lime-Trace-Id"].FirstOrDefault() ?? Guid.NewGuid().ToString("N");

            string roomType = "REGION";
            string serverKey = "992";
            string roomKey = "992";
            if (doc is not null && doc.RootElement.TryGetProperty("gameRoomKeyInfo", out JsonElement rk))
            {
                roomType = GetString(rk, "type") ?? roomType;
                serverKey = GetString(rk, "serverKey") ?? serverKey;
                roomKey = GetString(rk, "roomKey") ?? roomKey;
            }

            string userName = "Adventurer";
            string msgType = "PUBLISH";
            string subType = "NORMAL";
            string content = "";
            string optional = "{\"PlatformType\":\"PC\"}";
            if (doc is not null && doc.RootElement.TryGetProperty("gameMessageInfo", out JsonElement mi))
            {
                userName = GetString(mi, "userName") ?? userName;
                msgType = GetString(mi, "type") ?? msgType;
                subType = GetString(mi, "subType") ?? subType;
                content = GetString(mi, "content") ?? GetString(mi, "originalContent") ?? "";
                optional = GetString(mi, "optional") ?? optional;
            }

            string guid = await Hub.BroadcastMessageAsync(
                traceId,
                roomType,
                serverKey,
                roomKey,
                userName,
                msgType,
                subType,
                content,
                optional,
                receiverCharacterId: null,
                receiverUserName: null,
                ct);

            ILogger logger = loggerFactory.CreateLogger("LibertyCore.ControlApi.LimeChat");
            logger.LogInformation(
                "LIME Chat sendMessage [{RoomType}:{RoomKey}] <{UserName}>: {Content} (Guid={Guid}, Clients={Clients}).",
                roomType,
                roomKey,
                userName,
                content,
                guid,
                Hub.ConnectedClientCount);

            return Results.Ok(new { guid });
        });

        // Verified [09:58:22.366 -> 09:58:22.628]:
        // POST https://lime-tl-api.plaync.com/gameClient/sendWhisper
        app.MapPost("/gameClient/sendWhisper", async (
            HttpContext ctx,
            ILoggerFactory loggerFactory,
            CancellationToken ct) =>
        {
            ApplyLimeHeaders(ctx);
            using JsonDocument? doc = await TryReadJsonAsync(ctx.Request.Body, ct);
            string traceId = ctx.Request.Headers["Lime-Trace-Id"].FirstOrDefault() ?? Guid.NewGuid().ToString("N");

            string userName = "Adventurer";
            string content = "";
            string optional = "{\"PlatformType\":\"PC\"}";
            string receiverCharId = "0";
            string receiverUserName = "";
            string serverKey = "992";

            if (doc is not null)
            {
                JsonElement root = doc.RootElement;
                receiverCharId = GetString(root, "receiverCharacterId") ?? receiverCharId;
                receiverUserName = GetString(root, "receiverUserName") ?? receiverUserName;
                serverKey = GetString(root, "receiverServerId") ?? GetString(root, "serverKey") ?? serverKey;
                if (root.TryGetProperty("gameMessageInfo", out JsonElement mi))
                {
                    userName = GetString(mi, "userName") ?? userName;
                    content = GetString(mi, "content") ?? GetString(mi, "originalContent") ?? "";
                    optional = GetString(mi, "optional") ?? optional;
                }
            }

            string guid = await Hub.BroadcastMessageAsync(
                traceId,
                roomType: "ONE_ON_ONE",
                serverKey: "PURPLE",
                roomKey: $"{receiverCharId}_{userName}",
                userName: userName,
                msgType: "PUBLISH",
                subType: "NORMAL",
                content: content,
                optional: optional,
                receiverCharacterId: receiverCharId,
                receiverUserName: receiverUserName,
                ct);

            ILogger logger = loggerFactory.CreateLogger("LibertyCore.ControlApi.LimeChat");
            logger.LogInformation(
                "LIME Chat sendWhisper <{UserName}> -> <{Target}>: {Content} (Guid={Guid}).",
                userName,
                receiverUserName,
                content,
                guid);

            return Results.Ok(new { guid });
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
        string traceId = ctx.Request.Headers["Lime-Trace-Id"].FirstOrDefault() ?? Guid.NewGuid().ToString("N");
        ctx.Response.Headers["Lime-Trace-Id"] = traceId;
        ctx.Response.Headers["Lime-API-Version"] = "130";
    }

    private static async Task<JsonDocument?> TryReadJsonAsync(Stream body, CancellationToken ct)
    {
        try
        {
            return await JsonDocument.ParseAsync(body, cancellationToken: ct);
        }
        catch
        {
            return null;
        }
    }

    private static string? GetJsonString(JsonDocument? doc, string prop) =>
        doc is not null ? GetString(doc.RootElement, prop) : null;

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

    private sealed record LimeUserSession(
        string CharacterId,
        string ServerKey,
        string Login,
        string Passcode,
        string TopicName,
        string MtalkToken);

    private sealed class StompClient
    {
        public required WebSocket Socket { get; init; }
        public SemaphoreSlim SendLock { get; } = new(1, 1);
        public string Login { get; set; } = "LibertyCoreUser";
        public string TopicName { get; set; } = "/mchat/LibertyCoreUser";
        public string SubscriptionId { get; set; } = "sub-0";
        public string CharacterId { get; set; } = "1";
    }

    private sealed class LimeChatHub
    {
        private readonly ConcurrentDictionary<string, LimeUserSession> _sessionsByChar = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, LimeUserSession> _sessionsByLogin = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<Guid, StompClient> _clients = new();
        private readonly ConcurrentDictionary<string, string> _lastRoomMessages = new(StringComparer.OrdinalIgnoreCase);
        private long _guidSeq = 1450400000000000000L;
        private long _msgIdSeq = 42681600L;

        public int ConnectedClientCount => _clients.Count;
        public long LastMessageGuid => Volatile.Read(ref _guidSeq);

        public string GetLastRoomMessage(string roomType, string roomKey) =>
            _lastRoomMessages.TryGetValue($"{roomType}:{roomKey}", out string? msg) ? msg : "";

        public LimeUserSession GetOrCreateSession(string characterId, string serverKey)
        {
            return _sessionsByChar.GetOrAdd(characterId, cid =>
            {
                string login = $"LC_{cid}_{Guid.NewGuid().ToString("N")[..10]}";
                string passcode = Guid.NewGuid().ToString("N")[..20];
                string topicName = $"/mchat/{login}";
                string payload = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{{\"exp\":{DateTimeOffset.UtcNow.AddDays(30).ToUnixTimeSeconds()},\"token\":\"{passcode}\"}}"));
                string mtalkToken = $"Bearer eyJ0eXAiOiJKV1QiLCJhbGciOiJIUzI1NiJ9.{payload}.LibertyCoreLocalSig";
                var s = new LimeUserSession(cid, serverKey, login, passcode, topicName, mtalkToken);
                _sessionsByLogin[login] = s;
                return s;
            });
        }

        public async Task HandleStompConnectionAsync(WebSocket socket, ILogger logger, CancellationToken ct)
        {
            Guid clientId = Guid.NewGuid();
            var client = new StompClient { Socket = socket };
            _clients[clientId] = client;

            byte[] buffer = new byte[16384];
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

                    string chunk = Encoding.UTF8.GetString(buffer, 0, result.Count);
                    frameBuf.Append(chunk);

                    // STOMP frames terminate with NUL (\0); heartbeats are bare '\n'
                    while (true)
                    {
                        string current = frameBuf.ToString();
                        int nulIdx = current.IndexOf('\0');
                        if (nulIdx < 0)
                        {
                            if (current.Trim().Length == 0 && current.Length > 0)
                            {
                                frameBuf.Clear();
                            }
                            break;
                        }

                        string rawFrame = current[..nulIdx];
                        frameBuf.Remove(0, nulIdx + 1);
                        await ProcessStompFrameAsync(client, rawFrame, logger, ct);
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (WebSocketException)
            {
            }
            finally
            {
                _clients.TryRemove(clientId, out _);
                logger.LogInformation("LIME STOMP WebSocket disconnected ({ClientId}).", clientId);
                if (socket.State == WebSocketState.Open)
                {
                    try { await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "closed", CancellationToken.None); } catch { }
                }
            }
        }

        private async Task ProcessStompFrameAsync(StompClient client, string rawFrame, ILogger logger, CancellationToken ct)
        {
            string trimmed = rawFrame.TrimStart('\r', '\n');
            if (string.IsNullOrWhiteSpace(trimmed))
            {
                return;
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
                    headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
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
                        if (_sessionsByLogin.TryGetValue(login, out LimeUserSession? sess))
                        {
                            client.CharacterId = sess.CharacterId;
                        }
                    }

                    string connected = $"CONNECTED\nversion:1.2\nheart-beat:30000,30000\nuser-name:{client.Login}\n\n\0";
                    await SendStompRawAsync(client, connected, ct);
                    logger.LogInformation("LIME STOMP CONNECTED user-name={Login}.", client.Login);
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

                case "DISCONNECT":
                    if (headers.TryGetValue("receipt", out string? receiptId) && !string.IsNullOrWhiteSpace(receiptId))
                    {
                        await SendStompRawAsync(client, $"RECEIPT\nreceipt-id:{receiptId}\n\n\0", ct);
                    }
                    break;
            }
        }

        public async Task<string> BroadcastMessageAsync(
            string traceId,
            string roomType,
            string serverKey,
            string roomKey,
            string userName,
            string msgType,
            string subType,
            string content,
            string optional,
            string? receiverCharacterId,
            string? receiverUserName,
            CancellationToken ct)
        {
            long guidNum = Interlocked.Increment(ref _guidSeq);
            string guid = guidNum.ToString(CultureInfo.InvariantCulture);
            long msgSeq = Interlocked.Increment(ref _msgIdSeq);
            string nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);

            _lastRoomMessages[$"{roomType}:{roomKey}"] = content;

            string roomId = roomType.Equals("WORLD", StringComparison.OrdinalIgnoreCase)
                ? "1435281525037962240"
                : roomType.Equals("MATCH_MAKING", StringComparison.OrdinalIgnoreCase)
                    ? "1435281526942176256"
                    : "-1";

            string senderCharId = _clients.Values.FirstOrDefault()?.CharacterId ?? "1";
            object jsonData = receiverCharacterId is not null
                ? new
                {
                    guid,
                    dateCreated = nowMs,
                    gameCode = "TL",
                    gameUserId = "1449867344280589312",
                    roomId,
                    playNcCharId = senderCharId,
                    userName,
                    receiverCharacterId,
                    receiverUserName = receiverUserName ?? "",
                    serverId = "992",
                    receiverServerId = "992",
                    alias = userName,
                    hasCastle = false,
                    type = msgType,
                    subType,
                    content,
                    initialContent = content,
                    attribute = "BINARY",
                    optional,
                    gameRoomKeyInfo = new { type = roomType, serverKey, roomKey },
                    isFromGame = true,
                    senderGameCode = "TL",
                    guildId = "0",
                    receiverGameCode = "TL",
                    receiverGameUserId = "1437921269244008448",
                    hasReplacedContent = false,
                    replacedMessageInfoList = Array.Empty<object>(),
                    language = "en",
                    country = "AU",
                    locale = "en-US",
                    externalAccounts = Array.Empty<object>()
                }
                : new
                {
                    guid,
                    dateCreated = nowMs,
                    gameCode = "TL",
                    gameUserId = "1449867344280589312",
                    roomId,
                    playNcCharId = senderCharId,
                    userName,
                    serverId = serverKey,
                    alias = userName,
                    hasCastle = false,
                    type = msgType,
                    subType,
                    content,
                    initialContent = content,
                    attribute = "BINARY",
                    optional,
                    gameRoomKeyInfo = new { type = roomType, serverKey, roomKey },
                    role = "JOINER",
                    isFromGame = true,
                    senderGameCode = "TL",
                    guildId = "0",
                    receiverGameUserId = "null",
                    hasReplacedContent = false,
                    replacedMessageInfoList = Array.Empty<object>(),
                    language = "en",
                    country = "AU",
                    locale = "en-US",
                    externalAccounts = Array.Empty<object>()
                };

            string bodyJson = JsonSerializer.Serialize(new
            {
                tid = traceId,
                type = "MESSAGE",
                method = "GAME",
                jsonData
            });

            int bodyByteLen = Encoding.UTF8.GetByteCount(bodyJson);
            string messageId = $"{Guid.NewGuid():D}-{msgSeq}";

            foreach (StompClient client in _clients.Values)
            {
                if (client.Socket.State != WebSocketState.Open)
                {
                    continue;
                }

                string stompFrame =
                    $"MESSAGE\n" +
                    $"destination:{client.TopicName}\n" +
                    $"content-type:application/json\n" +
                    $"subscription:{client.SubscriptionId}\n" +
                    $"message-id:{messageId}\n" +
                    $"content-length:{bodyByteLen}\n\n" +
                    $"{bodyJson}\0";

                await SendStompRawAsync(client, stompFrame, ct);
            }

            return guid;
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
            catch
            {
            }
            finally
            {
                client.SendLock.Release();
            }
        }
    }
}
