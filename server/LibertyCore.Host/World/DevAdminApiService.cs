using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Google.Protobuf;
using LibertyCore.Shared.Packets;
using LibertyCore.Shared.Persistence;
using LibertyCore.Shared.Protocol;
using LibertyCore.Shared.World;
using LibertyCore.World.Handlers;
using LibertyCore.World.Networking;
using LibertyCore.World.OpenWorld;

namespace LibertyCore.World;

/// <summary>
/// Localhost-only Development/Debug GM Admin HTTP API (<c>http://127.0.0.1:11099/dev/...</c>)
/// powering the <c>tools/LibertyCore.GmTool</c> Solisium GM Console.
/// </summary>
public sealed class DevAdminApiService(
    ILogger<DevAdminApiService> logger,
    IHostEnvironment hostEnvironment,
    WorldSessionRegistry sessionRegistry,
    WorldPacketRouter packetRouter,
    EquipmentAndWeaponHandler equipmentHandler,
    TutorialDirector tutorialDirector,
    IGameDataRepository gameDataRepository,
    ICharacterRepository characterRepository) : BackgroundService
{
    private const string ListenerPrefix = "http://127.0.0.1:11099/";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private sealed record TeleportRequest(float X, float Y, float Z);
    private sealed record SpawnNpcRequest(int NpcId, float? OffsetX = null, float? OffsetY = null, float? OffsetZ = null, bool? Hostile = null);
    private sealed record ShopBuyRequest(int ShopId, int? Quantity = null);
    private sealed record QuestAcceptRequest(int QuestId, int? Goal = null);
    private sealed record QuestCompleteRequest(int QuestId);
    private sealed record CraftRequest(int CraftId, int? Count = null);
    private sealed record AchievementAdvanceRequest(int AchievementId, int? Delta = null);
    private sealed record SocialTriggerRequest(int SocialId);
    private sealed record EquipWeaponRequest(int Slot, int ItemId);
    private sealed record EquipWeaponByTypeRequest(int Slot, string WeaponType);
    private sealed record NpcInteractRequest(ulong? EntityId = null);
    private sealed record MorphEquipRequest(int MorphId);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
#if !DEBUG
        if (!hostEnvironment.IsDevelopment())
        {
            logger.LogInformation("DevAdminApiService disabled outside Development/Debug.");
            return;
        }
#else
        _ = hostEnvironment;
#endif

        using var listener = new HttpListener();
        listener.Prefixes.Add(ListenerPrefix);

        try
        {
            listener.Start();
            logger.LogInformation("LibertyCore.World Dev Admin API listening strictly on {Prefix}dev/...", ListenerPrefix);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not bind Dev Admin API on {Prefix}; GM Console will remain offline.", ListenerPrefix);
            return;
        }

        using CancellationTokenRegistration cancelReg = stoppingToken.Register(() =>
        {
            try
            {
                listener.Stop();
            }
            catch
            {
                // Ignore listener shutdown races.
            }
        });

        while (!stoppingToken.IsCancellationRequested)
        {
            HttpListenerContext context;
            try
            {
                context = await listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (HttpListenerException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Dev Admin API accept loop error.");
                continue;
            }

            _ = Task.Run(() => HandleRequestAsync(context, stoppingToken), stoppingToken);
        }
    }

    private async Task HandleRequestAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        try
        {
            string method = context.Request.HttpMethod.ToUpperInvariant();
            string path = (context.Request.Url?.AbsolutePath ?? "/").TrimEnd('/');

            if (method == "GET" && path.Equals("/dev/status", StringComparison.OrdinalIgnoreCase))
            {
                await WriteStatusAsync(context, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (method == "GET" && path.Equals("/dev/state", StringComparison.OrdinalIgnoreCase))
            {
                await HandleGetStateAsync(context, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (method == "POST" && path.StartsWith("/dev/tut/", StringComparison.OrdinalIgnoreCase))
            {
                string stepRaw = path["/dev/tut/".Length..];
                if (!int.TryParse(stepRaw, out int step) || step < 0 || step > 5)
                {
                    await WriteJsonAsync(context, 400, new { ok = false, error = "Tutorial step must be 0..5." }, cancellationToken).ConfigureAwait(false);
                    return;
                }

                await HandleTutorialJumpAsync(context, step, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (method == "GET" && path.Equals("/dev/teleports", StringComparison.OrdinalIgnoreCase))
            {
                await HandleListTeleportsAsync(context, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (method == "POST" && path.StartsWith("/dev/tp/named/", StringComparison.OrdinalIgnoreCase))
            {
                string nameKey = Uri.UnescapeDataString(path["/dev/tp/named/".Length..]).Trim();
                await HandleNamedTeleportAsync(context, nameKey, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (method == "POST" && path.Equals("/dev/tp", StringComparison.OrdinalIgnoreCase))
            {
                await HandleTeleportAsync(context, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (method == "POST" && path.Equals("/dev/spawn-npc", StringComparison.OrdinalIgnoreCase))
            {
                await HandleSpawnNpcAsync(context, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (method == "POST" && path.StartsWith("/dev/toggle/", StringComparison.OrdinalIgnoreCase))
            {
                string flag = path["/dev/toggle/".Length..].Trim().ToLowerInvariant();
                await HandleToggleAsync(context, flag, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (method == "POST" && path.Equals("/dev/reload-catalog", StringComparison.OrdinalIgnoreCase))
            {
                WorldTemplateCatalog reloaded = await gameDataRepository
                    .ReloadWorldCatalogAsync(cancellationToken)
                    .ConfigureAwait(false);
                foreach (WorldSessionRegistry.ActiveWorldSession active in sessionRegistry.GetActiveSessions())
                {
                    lock (active.Session.SyncRoot)
                    {
                        active.Session.SkillTemplates = reloaded.Skills;
                    }
                }

                await WriteJsonAsync(context, 200, new
                {
                    ok = true,
                    source = (gameDataRepository as EmbeddedJsonCatalogLoader)?.ActiveSourceMode ?? "Catalog",
                    elapsedMs = (gameDataRepository as EmbeddedJsonCatalogLoader)?.LastLoadElapsedMs ?? 0,
                    skills = reloaded.Skills.Count,
                    skillEffects = reloaded.SkillEffects?.Count ?? 0,
                    npcs = reloaded.Npcs.Count,
                    items = reloaded.Items.Count,
                    zones = reloaded.Zones?.Count ?? 0
                }, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (method == "POST" && path.StartsWith("/dev/action/", StringComparison.OrdinalIgnoreCase))
            {
                string action = path["/dev/action/".Length..].Trim().ToLowerInvariant();
                await HandleActionAsync(context, action, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (method == "GET" && path.Equals("/dev/shops", StringComparison.OrdinalIgnoreCase))
            {
                await HandleListShopsAsync(context, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (method == "POST" && path.Equals("/dev/shop/buy", StringComparison.OrdinalIgnoreCase))
            {
                await HandleShopBuyAsync(context, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (method == "GET" && path.Equals("/dev/quests", StringComparison.OrdinalIgnoreCase))
            {
                await HandleListQuestsAsync(context, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (method == "POST" && path.Equals("/dev/quest/accept", StringComparison.OrdinalIgnoreCase))
            {
                await HandleQuestAcceptAsync(context, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (method == "POST" && path.Equals("/dev/quest/complete", StringComparison.OrdinalIgnoreCase))
            {
                await HandleQuestCompleteAsync(context, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (method == "GET" && path.Equals("/dev/crafts", StringComparison.OrdinalIgnoreCase))
            {
                await HandleListCraftsAsync(context, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (method == "POST" && path.Equals("/dev/craft", StringComparison.OrdinalIgnoreCase))
            {
                await HandleCraftAsync(context, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (method == "POST" && path.Equals("/dev/kastleton/populate", StringComparison.OrdinalIgnoreCase))
            {
                await HandlePopulateKastletonAsync(context, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (method == "GET" && path.Equals("/dev/achievements", StringComparison.OrdinalIgnoreCase))
            {
                await HandleListAchievementsAsync(context, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (method == "POST" && path.Equals("/dev/achievement/advance", StringComparison.OrdinalIgnoreCase))
            {
                await HandleAchievementAdvanceAsync(context, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (method == "GET" && path.Equals("/dev/social", StringComparison.OrdinalIgnoreCase))
            {
                await HandleListSocialAsync(context, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (method == "POST" && path.Equals("/dev/social/trigger", StringComparison.OrdinalIgnoreCase))
            {
                await HandleSocialTriggerAsync(context, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (method == "GET" && path.Equals("/dev/weapons", StringComparison.OrdinalIgnoreCase))
            {
                await HandleListWeaponsAsync(context, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (method == "POST" && path.Equals("/dev/equip", StringComparison.OrdinalIgnoreCase))
            {
                await HandleEquipWeaponAsync(context, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (method == "POST" && path.Equals("/dev/equip/type", StringComparison.OrdinalIgnoreCase))
            {
                await HandleEquipWeaponByTypeAsync(context, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (method == "POST" && path.Equals("/dev/blackhowl/populate", StringComparison.OrdinalIgnoreCase))
            {
                await HandlePopulateBlackhowlAsync(context, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (method == "POST" && path.Equals("/dev/npc/interact", StringComparison.OrdinalIgnoreCase))
            {
                await HandleNpcInteractAsync(context, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (method == "GET" && path.Equals("/dev/morphs", StringComparison.OrdinalIgnoreCase))
            {
                await HandleListMorphsAsync(context, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (method == "POST" && path.Equals("/dev/morph/equip", StringComparison.OrdinalIgnoreCase))
            {
                await HandleEquipMorphAsync(context, cancellationToken).ConfigureAwait(false);
                return;
            }

            await WriteJsonAsync(context, 404, new { ok = false, error = $"Unknown endpoint: {method} {path}" }, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Dev Admin API request failed.");
            try
            {
                await WriteJsonAsync(context, 500, new { ok = false, error = ex.Message }, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // Ignore response write failures on aborted connections.
            }
        }
        finally
        {
            try
            {
                context.Response.Close();
            }
            catch
            {
                // Ignore close failures.
            }
        }
    }

    private WorldSessionRegistry.ActiveWorldSession? ResolvePrimarySession()
    {
        ICollection<WorldSessionRegistry.ActiveWorldSession> active = sessionRegistry.GetActiveSessions();
        if (active.Count == 0)
        {
            return null;
        }

        foreach (WorldSessionRegistry.ActiveWorldSession entry in active)
        {
            if (string.Equals(entry.Session.CharacterName, "Vaelor", StringComparison.OrdinalIgnoreCase))
            {
                return entry;
            }
        }

        return active.First();
    }

    private async Task WriteStatusAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        if (ResolvePrimarySession() is not { } active)
        {
            await WriteJsonAsync(context, 200, new
            {
                connected = false,
                charName = "(No Active Session)",
                level = 0,
                experience = 0L,
                zoneId = 0,
                x = 0.0f,
                y = 0.0f,
                z = 0.0f,
                hp = 0,
                maxHp = 0,
                mp = 0,
                maxMp = 0,
                stamina = 0,
                maxStamina = 0,
                activeWeaponSlot = 0,
                activeWeaponName = "Greatsword",
                tutorialStep = 0,
                godMode = false,
                noCooldown = false,
                infiniteMp = false,
                freezeAi = false,
                inventoryCount = 0,
                sollant = 0L,
                activeQuestCount = 0,
                nearbyNpcs = Array.Empty<object>()
            }, cancellationToken).ConfigureAwait(false);
            return;
        }

        WorldSessionState s = active.Session;
        object payload;
        lock (s.SyncRoot)
        {
            float px = s.HasPlaintextPosition ? s.X : s.AnchorX;
            float py = s.HasPlaintextPosition ? s.Y : s.AnchorY;
            float pz = s.HasPlaintextPosition ? s.Z : s.AnchorZ;
            var nearby = s.SpawnedNpcs.Values
                .Where(n => n.CurrentHp > 0)
                .Select(n =>
                {
                    float dx = n.X - px;
                    float dy = n.Y - py;
                    float dist = MathF.Sqrt((dx * dx) + (dy * dy));
                    return new
                    {
                        entityId = n.EntityId,
                        templateId = n.NpcTemplateId,
                        hp = n.CurrentHp,
                        maxHp = n.MaxHp,
                        x = n.X,
                        y = n.Y,
                        z = n.Z,
                        aiState = n.AiState.ToString(),
                        distCm = MathF.Round(dist, 1)
                    };
                })
                .OrderBy(n => n.distCm)
                .Take(10)
                .ToArray();

            payload = new
            {
                connected = true,
                charName = s.CharacterName,
                level = s.Level,
                experience = s.Experience,
                zoneId = s.ZoneId,
                x = px,
                y = py,
                z = pz,
                hp = s.CurrentHp,
                maxHp = s.MaxHp,
                mp = s.CurrentMp,
                maxMp = s.MaxMp,
                stamina = s.CurrentStamina,
                maxStamina = s.MaxStamina,
                activeWeaponSlot = s.ActiveWeaponSlot,
                activeWeaponName = equipmentHandler.ResolveEquippedWeaponCategory(s, s.ActiveWeaponSlot),
                tutorialStep = s.TutorialStage,
                godMode = s.GodMode,
                noCooldown = s.NoCooldown,
                infiniteMp = s.InfiniteMp,
                freezeAi = s.FreezeAi,
                inventoryCount = s.Inventory.Count,
                sollant = s.Sollant,
                activeQuestCount = s.ActiveQuests.Values.Count(q => !q.Completed),
                nearbyNpcs = nearby
            };
        }

        await WriteJsonAsync(context, 200, payload, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleTutorialJumpAsync(HttpListenerContext context, int step, CancellationToken cancellationToken)
    {
        if (ResolvePrimarySession() is not { } active)
        {
            await WriteJsonAsync(context, 404, new { ok = false, error = "No active player session connected." }, cancellationToken).ConfigureAwait(false);
            return;
        }

        WorldSessionState s = active.Session;
        ChannelWriter<RawPacketFrame> writer = active.OutboundWriter;

        // If the player previously exited to Open World (20212), transition back to Tutorial (20202) first.
        if (s.ZoneId != WorldPacketRouter.TutorialZoneId)
        {
            await packetRouter.TriggerMapTransitionAsync(s, WorldPacketRouter.TutorialZoneId, writer, cancellationToken).ConfigureAwait(false);
        }

        (float tx, float ty, float tz, int stage, string label) = step switch
        {
            0 => (-856133.625f, 630478.1875f, -51117.01f, 0, "Reset Tutorial (Room 1)"),
            1 => (-856133.625f, 630478.1875f, -51117.01f, 0, "Gate 1: Basic Combat"),
            2 => (-860313.4f, 634728.9f, -51045.8f, 1, "Gate 2: Q Block"),
            3 => (-865080.7f, 641670.2f, -50578.1f, 2, "Gate 3: Weapon Swap"),
            4 => (-870420.0f, 637200.0f, -50880.0f, 3, "Gate 4: Shift Dash Morph"),
            _ => (-874200.0f, 633200.0f, -51079.0f, 3, "Gate 5: Final Boss")
        };

        List<RawPacketFrame> batch = [];
        bool needRespawnNpcs;
        string previousCutscene;
        lock (s.SyncRoot)
        {
            previousCutscene = s.ActiveCutsceneName;
            needRespawnNpcs = step == 0 ||
                (step == 1 && !s.SpawnedNpcs.Values.Any(n => n.NpcTemplateId == 2020018 && n.CurrentHp > 0));
        }

        int respawnedNpcs = 0;
        if (needRespawnNpcs)
        {
            respawnedNpcs = await packetRouter.RespawnZoneNpcsAsync(s, batch, cancellationToken).ConfigureAwait(false);
        }

        lock (s.SyncRoot)
        {
            s.TutorialStage = stage;
            s.ActiveCutsceneName = string.Empty;
            s.CutsceneCompleted = true;
            s.PendingCastEndAtUtc = null;
            s.ActionLockUntilUtc = DateTimeOffset.MinValue;
            s.InCombatStance = false;
            if (stage < 2)
            {
                s.ActiveWeaponSlot = 0;
            }

            if (step == 0)
            {
                s.CurrentHp = s.MaxHp;
                s.CurrentMp = s.MaxMp;
                s.CurrentStamina = s.MaxStamina;
                s.SkillCooldownsUtc.Clear();
                s.ActiveFeatureCooldowns.Clear();
                s.GlobalCooldownUntilUtc = DateTimeOffset.MinValue;
            }

            if (!string.IsNullOrWhiteSpace(previousCutscene))
            {
                batch.Add(new RawPacketFrame(
                    WorldOpcodes.ZoneCutsceneStopNotifyS2C,
                    new ZoneCutsceneStopNotify { CutsceneName = previousCutscene }.ToByteArray()));
            }

            ApplyWarpToSessionLocked(s, tx, ty, tz, batch);

            batch.Add(new RawPacketFrame(
                WorldOpcodes.ZoneActiveSkillBarNotifyS2C,
                equipmentHandler.BuildActiveSkillBar(s, unlockAll: true, hotbarOnly: true).ToByteArray()));
            batch.Add(new RawPacketFrame(
                WorldOpcodes.ZoneFeatureUnlockNotifyS2C,
                EquipmentAndWeaponHandler.BuildFeatureCooldownSnapshot(s, EquipmentAndWeaponHandler.HotbarCooldownFeatureIds, DateTimeOffset.UtcNow).ToByteArray()));
            batch.Add(new RawPacketFrame(
                WorldOpcodes.ZonePlayerStatsUpdateS2C,
                new ZonePlayerStatsUpdate
                {
                    Delta = new ZonePlayerStatsDelta
                    {
                        HpStateOrCurrent = new ZoneStatIntValue { Value = s.CurrentHp },
                        CurrentHp = new ZoneStatIntValue { Value = s.CurrentHp },
                        CurrentMp = new ZoneStatIntValue { Value = s.CurrentMp },
                        CurrentStamina = new ZoneStatIntValue { Value = s.CurrentStamina }
                    },
                    UnknownField2 = ByteString.Empty
                }.ToByteArray()));

            if (step <= 1)
            {
                // Emit 2_Tutorial_FI_Move_00 (not 1_Tutorial_FI_Combat_00) so UE4 keeps WASD movement unlocked after GM reset/jump.
                batch.Add(new RawPacketFrame(
                    WorldOpcodes.ZoneTutorialStepNotifyS2C,
                    new ZoneTutorialStepNotify { StepName = "2_Tutorial_FI_Move_00" }.ToByteArray()));
            }
            else if (step == 2)
            {
                batch.Add(new RawPacketFrame(WorldOpcodes.ZonePropDespawnPrepareS2C, new ZonePropDespawnPrepareNotify { PropEntityId = 26250714UL }.ToByteArray()));
                batch.Add(new RawPacketFrame(WorldOpcodes.ZonePropDespawnNotifyS2C, new ZonePropDespawnNotify { PropEntityId = 26250714UL, Reason = 1 }.ToByteArray()));
                batch.Add(new RawPacketFrame(WorldOpcodes.ZoneCodexDialogNotifyS2C, new ZoneCodexDialogNotify { CodexId = "CD_Tutorial_DefenceAction_001" }.ToByteArray()));
            }
            else if (step == 3)
            {
                batch.Add(new RawPacketFrame(WorldOpcodes.ZonePropDespawnPrepareS2C, new ZonePropDespawnPrepareNotify { PropEntityId = 8247672UL }.ToByteArray()));
                batch.Add(new RawPacketFrame(WorldOpcodes.ZonePropDespawnNotifyS2C, new ZonePropDespawnNotify { PropEntityId = 8247672UL, Reason = 1 }.ToByteArray()));
                batch.Add(new RawPacketFrame(WorldOpcodes.ZoneTutorialStepNotifyS2C, new ZoneTutorialStepNotify { StepName = "45_Tutorial_FI_WeaponSwap_00" }.ToByteArray()));
            }
            else if (step >= 4)
            {
                batch.Add(new RawPacketFrame(WorldOpcodes.ZoneGlideMorphEquipAckS2C, new ZoneMorphAckNotify { MorphId = 1000402u }.ToByteArray()));
                batch.Add(new RawPacketFrame(WorldOpcodes.ZoneDashMorphEquipAckS2C, new ZoneMorphAckNotify { MorphId = 1000202u }.ToByteArray()));
                if (step == 4)
                {
                    batch.Add(new RawPacketFrame(WorldOpcodes.ZoneCodexDialogNotifyS2C, new ZoneCodexDialogNotify { CodexId = "CD_Tutorial_DashPolymorph_001" }.ToByteArray()));
                }
            }
        }

        writer.TryWrite(new RawPacketFrame(WorldOpcodes.Lz4BatchS2C, Lz4BlockCodec.EncodeBatchedFrames([.. batch])));
        logger.LogInformation("DevAdmin: Jumped {Char} to {Label} (Stage={Stage}, RespawnedNpcs={Respawned}, Pos=({X}, {Y}, {Z})).", s.CharacterName, label, stage, respawnedNpcs, tx, ty, tz);
        await WriteJsonAsync(context, 200, new { ok = true, message = $"Warped to {label}" + (respawnedNpcs > 0 ? $" ({respawnedNpcs} NPCs respawned)" : string.Empty), step, stage, respawnedNpcs, x = tx, y = ty, z = tz }, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleTeleportAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        if (ResolvePrimarySession() is not { } active)
        {
            await WriteJsonAsync(context, 404, new { ok = false, error = "No active player session connected." }, cancellationToken).ConfigureAwait(false);
            return;
        }

        TeleportRequest? req = await JsonSerializer.DeserializeAsync<TeleportRequest>(context.Request.InputStream, JsonOptions, cancellationToken).ConfigureAwait(false);
        if (req is null)
        {
            await WriteJsonAsync(context, 400, new { ok = false, error = "Invalid JSON body; expected { x, y, z }." }, cancellationToken).ConfigureAwait(false);
            return;
        }

        bool promotedToOpenWorld = active.Session.ZoneId == WorldPacketRouter.TutorialZoneId &&
            WorldPacketRouter.IsOpenWorldLaslanCoordinates(req.X, req.Y);
        float dx = req.X - (active.Session.HasPlaintextPosition ? active.Session.X : active.Session.AnchorX);
        float dy = req.Y - (active.Session.HasPlaintextPosition ? active.Session.Y : active.Session.AnchorY);
        bool longRangeTransition = ((dx * dx) + (dy * dy)) > (10_000.0f * 10_000.0f);

        if (promotedToOpenWorld || longRangeTransition)
        {
            uint targetZone = promotedToOpenWorld
                ? WorldPacketRouter.OpenWorldZoneId
                : active.Session.ZoneId;
            await packetRouter.TriggerMapTransitionAsync(
                active.Session,
                targetZone,
                active.OutboundWriter,
                cancellationToken,
                req.X,
                req.Y,
                req.Z).ConfigureAwait(false);
            logger.LogInformation(
                "DevAdmin: Transitioned {Char} to Zone={ZoneId} at ({X}, {Y}, {Z}) (promoted={Promoted}, longRange={LongRange}).",
                active.Session.CharacterName,
                active.Session.ZoneId,
                req.X,
                req.Y,
                req.Z,
                promotedToOpenWorld,
                longRangeTransition);
            await WriteJsonAsync(
                context,
                200,
                new
                {
                    ok = true,
                    transition = true,
                    message = $"Transitioned to Zone {active.Session.ZoneId} at ({req.X:F1}, {req.Y:F1}, {req.Z:F1})",
                    zoneId = active.Session.ZoneId,
                    x = req.X,
                    y = req.Y,
                    z = req.Z
                },
                cancellationToken).ConfigureAwait(false);
            return;
        }

        List<RawPacketFrame> batch = [];
        lock (active.Session.SyncRoot)
        {
            ApplyWarpToSessionLocked(active.Session, req.X, req.Y, req.Z, batch);
        }

        active.OutboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.Lz4BatchS2C, Lz4BlockCodec.EncodeBatchedFrames([.. batch])));
        int hubSpawned = await packetRouter
            .EnsureOpenWorldHubPopulatedAsync(active.Session, active.OutboundWriter, cancellationToken)
            .ConfigureAwait(false);
        await characterRepository
            .UpdateCharacterPositionAsync(active.Session.CharacterId, (int)active.Session.ZoneId, req.X, req.Y, req.Z, cancellationToken)
            .ConfigureAwait(false);
        logger.LogInformation("DevAdmin: Teleported {Char} to ({X}, {Y}, {Z}) in Zone={ZoneId} (hubSpawned={HubSpawned}).", active.Session.CharacterName, req.X, req.Y, req.Z, active.Session.ZoneId, hubSpawned);
        await WriteJsonAsync(context, 200, new { ok = true, message = $"Teleported to ({req.X:F1}, {req.Y:F1}, {req.Z:F1})", zoneId = active.Session.ZoneId, x = req.X, y = req.Y, z = req.Z, hubSpawned }, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleListTeleportsAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        string? q = context.Request.QueryString["q"];
        IEnumerable<TeleportTemplateRecord> query = gameDataRepository.Teleports.Values;
        if (!string.IsNullOrWhiteSpace(q))
        {
            string term = q.Trim();
            query = query.Where(t => t.NameKey.Contains(term, StringComparison.OrdinalIgnoreCase));
        }

        var items = query
            .OrderBy(t => t.NameKey, StringComparer.OrdinalIgnoreCase)
            .Take(50)
            .Select(t => new
            {
                teleportId = t.TeleportId,
                nameKey = t.NameKey,
                mapId = t.MapId,
                x = t.PosX,
                y = t.PosY,
                z = t.PosZ
            })
            .ToArray();

        await WriteJsonAsync(context, 200, new { ok = true, count = items.Length, teleports = items }, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleNamedTeleportAsync(HttpListenerContext context, string nameKey, CancellationToken cancellationToken)
    {
        if (ResolvePrimarySession() is not { } active)
        {
            await WriteJsonAsync(context, 404, new { ok = false, error = "No active player session connected." }, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (string.IsNullOrWhiteSpace(nameKey))
        {
            await WriteJsonAsync(context, 400, new { ok = false, error = "Teleport nameKey is required." }, cancellationToken).ConfigureAwait(false);
            return;
        }

        TeleportTemplateRecord? tp = gameDataRepository.Teleports.Values
            .FirstOrDefault(t => string.Equals(t.NameKey, nameKey, StringComparison.OrdinalIgnoreCase));
        if (tp is null)
        {
            await WriteJsonAsync(context, 404, new { ok = false, error = $"Unknown teleport '{nameKey}'." }, cancellationToken).ConfigureAwait(false);
            return;
        }

        WorldSessionState s = active.Session;
        ChannelWriter<RawPacketFrame> writer = active.OutboundWriter;
        uint targetZone = s.ZoneId == WorldPacketRouter.TutorialZoneId
            ? WorldPacketRouter.OpenWorldZoneId
            : s.ZoneId;
        await packetRouter.TriggerMapTransitionAsync(
            s,
            targetZone,
            writer,
            cancellationToken,
            tp.PosX,
            tp.PosY,
            tp.PosZ).ConfigureAwait(false);

        logger.LogInformation("DevAdmin: Transitioned {Char} to {NameKey} ({X}, {Y}, {Z}) in Zone={ZoneId}.", s.CharacterName, tp.NameKey, tp.PosX, tp.PosY, tp.PosZ, s.ZoneId);
        await WriteJsonAsync(context, 200, new { ok = true, transition = true, message = $"Transitioned to {tp.NameKey}", nameKey = tp.NameKey, zoneId = s.ZoneId, x = tp.PosX, y = tp.PosY, z = tp.PosZ }, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleSpawnNpcAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        if (ResolvePrimarySession() is not { } active)
        {
            await WriteJsonAsync(context, 404, new { ok = false, error = "No active player session connected." }, cancellationToken).ConfigureAwait(false);
            return;
        }

        SpawnNpcRequest? req = await JsonSerializer.DeserializeAsync<SpawnNpcRequest>(context.Request.InputStream, JsonOptions, cancellationToken).ConfigureAwait(false);
        if (req is null || req.NpcId <= 0)
        {
            await WriteJsonAsync(context, 400, new { ok = false, error = "Invalid JSON body; expected { npcId, offsetX?, offsetY?, offsetZ?, hostile? }." }, cancellationToken).ConfigureAwait(false);
            return;
        }

        WorldSessionState s = active.Session;
        float spawnX;
        float spawnY;
        float spawnZ;
        lock (s.SyncRoot)
        {
            float px = s.HasPlaintextPosition ? s.X : s.AnchorX;
            float py = s.HasPlaintextPosition ? s.Y : s.AnchorY;
            float pz = s.HasPlaintextPosition ? s.Z : s.AnchorZ;
            spawnX = px + (req.OffsetX ?? 250.0f);
            spawnY = py + (req.OffsetY ?? 0.0f);
            spawnZ = pz + (req.OffsetZ ?? 0.0f);
        }

        NpcRuntimeState? spawned = await packetRouter
            .SpawnCatalogNpcAsync(s, req.NpcId, spawnX, spawnY, spawnZ, req.Hostile, active.OutboundWriter, cancellationToken)
            .ConfigureAwait(false);
        if (spawned is null)
        {
            await WriteJsonAsync(context, 404, new { ok = false, error = $"NPC template {req.NpcId} not found in catalog." }, cancellationToken).ConfigureAwait(false);
            return;
        }

        logger.LogInformation("DevAdmin: Spawned catalog NPC {NpcId} (Entity={EntityId}, Hostile={Hostile}) at ({X}, {Y}, {Z}) for {Char}.",
            req.NpcId, spawned.EntityId, spawned.IsHostile, spawnX, spawnY, spawnZ, s.CharacterName);
        await WriteJsonAsync(context, 200, new
        {
            ok = true,
            entityId = spawned.EntityId,
            npcId = spawned.NpcTemplateId,
            hp = spawned.CurrentHp,
            maxHp = spawned.MaxHp,
            hostile = spawned.IsHostile,
            x = spawned.X,
            y = spawned.Y,
            z = spawned.Z
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleToggleAsync(HttpListenerContext context, string flag, CancellationToken cancellationToken)
    {
        if (ResolvePrimarySession() is not { } active)
        {
            await WriteJsonAsync(context, 404, new { ok = false, error = "No active player session connected." }, cancellationToken).ConfigureAwait(false);
            return;
        }

        WorldSessionState s = active.Session;
        bool newValue = false;
        bool emitVitals = false;
        bool unknownFlag = false;

        lock (s.SyncRoot)
        {
            switch (flag)
            {
                case "god":
                    s.GodMode = !s.GodMode;
                    newValue = s.GodMode;
                    if (newValue)
                    {
                        s.CurrentHp = s.MaxHp;
                        emitVitals = true;
                    }
                    break;
                case "nocd":
                    s.NoCooldown = !s.NoCooldown;
                    newValue = s.NoCooldown;
                    if (newValue)
                    {
                        s.SkillCooldownsUtc.Clear();
                        s.ActiveFeatureCooldowns.Clear();
                        s.GlobalCooldownUntilUtc = DateTimeOffset.MinValue;
                    }
                    break;
                case "infmp":
                    s.InfiniteMp = !s.InfiniteMp;
                    newValue = s.InfiniteMp;
                    if (newValue)
                    {
                        s.CurrentMp = s.MaxMp;
                        s.CurrentStamina = s.MaxStamina;
                        emitVitals = true;
                    }
                    break;
                case "freezeai":
                    s.FreezeAi = !s.FreezeAi;
                    newValue = s.FreezeAi;
                    break;
                default:
                    unknownFlag = true;
                    break;
            }
        }

        if (unknownFlag)
        {
            await WriteJsonAsync(context, 400, new { ok = false, error = $"Unknown flag '{flag}'. Expected god|nocd|infmp|freezeai." }, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (emitVitals)
        {
            var delta = new ZonePlayerStatsUpdate
            {
                Delta = new ZonePlayerStatsDelta
                {
                    HpStateOrCurrent = new ZoneStatIntValue { Value = s.CurrentHp },
                    CurrentHp = new ZoneStatIntValue { Value = s.CurrentHp },
                    CurrentMp = new ZoneStatIntValue { Value = s.CurrentMp },
                    CurrentStamina = new ZoneStatIntValue { Value = s.CurrentStamina }
                },
                UnknownField2 = ByteString.Empty
            };
            active.OutboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.ZonePlayerStatsUpdateS2C, delta.ToByteArray()));
        }

        logger.LogInformation("DevAdmin: Toggled {Flag}={Value} for {Char}.", flag, newValue, s.CharacterName);
        await WriteJsonAsync(context, 200, new { ok = true, flag, value = newValue }, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleActionAsync(HttpListenerContext context, string action, CancellationToken cancellationToken)
    {
        if (ResolvePrimarySession() is not { } active)
        {
            await WriteJsonAsync(context, 404, new { ok = false, error = "No active player session connected." }, cancellationToken).ConfigureAwait(false);
            return;
        }

        WorldSessionState s = active.Session;
        ChannelWriter<RawPacketFrame> writer = active.OutboundWriter;

        switch (action)
        {
            case "swapweapon":
                lock (s.SyncRoot)
                {
                    if (s.TutorialStage < 2)
                    {
                        s.TutorialStage = 2;
                    }
                }

                equipmentHandler.HandleWeaponSwap(s, writer, WorldOpcodes.ZoneWeaponSwapRequestC2S);
                await WriteJsonAsync(context, 200, new { ok = true, message = $"Swapped to {equipmentHandler.ResolveEquippedWeaponCategory(s, s.ActiveWeaponSlot)}" }, cancellationToken).ConfigureAwait(false);
                return;

            case "bosscutscene":
                lock (s.SyncRoot)
                {
                    NpcRuntimeState boss = s.SpawnedNpcs.Values.FirstOrDefault(n => TutorialDirector.IsTutorialBoss(s, n))
                        ?? new NpcRuntimeState
                        {
                            EntityId = 19019416UL,
                            NpcTemplateId = (int)TutorialDirector.BossNpcTemplatePrimary,
                            MaxHp = 2600,
                            CurrentHp = 24,
                            X = -874814.56f,
                            Y = 633016.0f,
                            Z = -51079.0f,
                            Heading = 65538u,
                            HomeX = -874814.56f,
                            HomeY = 633016.0f,
                            HomeZ = -51079.0f
                        };
                    boss.CurrentHp = TutorialDirector.GetBossHpFloor(boss);
                    tutorialDirector.TriggerBossThresholdCutscene(s, boss, DateTimeOffset.UtcNow, writer);
                }

                await WriteJsonAsync(context, 200, new { ok = true, message = "Triggered SNR_FI_CS_20_MeetYan boss cutscene" }, cancellationToken).ConfigureAwait(false);
                return;

            case "exittoopenworld":
                await packetRouter.TriggerMapTransitionAsync(
                    s,
                    WorldPacketRouter.OpenWorldZoneId,
                    writer,
                    cancellationToken,
                    WorldPacketRouter.KastletonTownHubCenter.X,
                    WorldPacketRouter.KastletonTownHubCenter.Y,
                    WorldPacketRouter.KastletonTownHubCenter.Z).ConfigureAwait(false);
                await WriteJsonAsync(
                    context,
                    200,
                    new
                    {
                        ok = true,
                        message = $"Teleported to Open World (Zone {s.ZoneId} / Kastleton)",
                        zoneId = s.ZoneId,
                        x = WorldPacketRouter.KastletonTownHubCenter.X,
                        y = WorldPacketRouter.KastletonTownHubCenter.Y,
                        z = WorldPacketRouter.KastletonTownHubCenter.Z
                    },
                    cancellationToken).ConfigureAwait(false);
                return;

            case "revive":
                await packetRouter.RespawnAtSafePlaceAsync(s, writer, cancellationToken).ConfigureAwait(false);
                await WriteJsonAsync(context, 200, new { ok = true, message = "Revived at safe place", hp = s.CurrentHp, maxHp = s.MaxHp, zoneId = s.ZoneId }, cancellationToken).ConfigureAwait(false);
                return;

            default:
                await WriteJsonAsync(context, 400, new { ok = false, error = $"Unknown action '{action}'. Expected swapweapon|bosscutscene|exittoopenworld|revive." }, cancellationToken).ConfigureAwait(false);
                return;
        }
    }

    private static void ApplyWarpToSessionLocked(
        WorldSessionState s,
        float x,
        float y,
        float z,
        List<RawPacketFrame> batch)
    {
        s.X = x;
        s.Y = y;
        s.Z = z;
        s.AnchorX = x;
        s.AnchorY = y;
        s.AnchorZ = z;
        s.HasPlaintextPosition = true;
        s.DashGraceUntilUtc = DateTimeOffset.UtcNow.AddSeconds(5);

        var pos = new WorldVector3 { X = x, Y = y, Z = z };
        var transform = new WorldTransform { Position = pos, Heading = s.Heading };

        // The client ignores a plain position notify for its own character. Use the verified ESC -> Escape
        // warp sequence instead (0x12344A7B state -> 0x12347A6C destination -> 0x12344432 trigger -> 0x12344A7C):
        // it is the only confirmed path that moves the local player in retail captures.
        batch.Add(new RawPacketFrame(
            WorldOpcodes.ZoneActorStateNotifyS2C,
            new ZoneActorStateNotify
            {
                StateHash = 1804019852u,
                EntityId = s.EntityId,
                SlotType = 52u,
                TargetEntityId = s.EntityId,
                StateFlagA = 1,
                StateFlagB = 1,
                LifeMode = 2,
                Transform = transform,
                Sequence = (int)++s.MoveSequence,
                ActorFlags = 2
            }.ToByteArray()));
        batch.Add(new RawPacketFrame(
            WorldOpcodes.ZoneEscapeWarpNotifyS2C,
            new ZoneEscapeWarpNotify
            {
                Destination = pos,
                ZoneGuid = 242411974899286249UL,
                SubZoneGuid = 242411974899286249UL,
                Reason = 13u,
                Flag7 = 1u
            }.ToByteArray()));
        batch.Add(new RawPacketFrame(WorldOpcodes.ZoneEscapeTeleportTriggerS2C, ReadOnlyMemory<byte>.Empty));
        batch.Add(new RawPacketFrame(
            WorldOpcodes.ZoneActorStateRemoveNotifyS2C,
            new ZoneActorStateRemoveNotify
            {
                StateHash = 1892989188u,
                EntityId = s.EntityId,
                SlotType = 50u,
                TargetEntityId = s.EntityId,
                Sequence = (int)++s.MoveSequence,
                Flag6 = 1
            }.ToByteArray()));
        batch.Add(new RawPacketFrame(
            WorldOpcodes.ZoneInputControlNotifyS2C,
            new ZoneInputControlNotify { UnknownField2 = 1 }.ToByteArray()));
        batch.Add(new RawPacketFrame(
            WorldOpcodes.ZoneActorStateRemoveNotifyS2C,
            new ZoneActorStateRemoveNotify
            {
                StateHash = 1891494238u,
                EntityId = s.EntityId,
                SlotType = 40u,
                TargetEntityId = s.EntityId,
                Sequence = 36,
                Flag6 = 1
            }.ToByteArray()));
        batch.Add(new RawPacketFrame(
            WorldOpcodes.ZoneActorStateRemoveNotifyS2C,
            new ZoneActorStateRemoveNotify
            {
                StateHash = 1901294888u,
                EntityId = s.EntityId,
                SlotType = 38u,
                TargetEntityId = s.EntityId,
                Sequence = 34,
                Flag6 = 1
            }.ToByteArray()));
    }

    private async Task HandleListShopsAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        string query = (context.Request.QueryString["q"] ?? string.Empty).Trim();
        bool matchedOnly = string.Equals(context.Request.QueryString["matchedOnly"], "true", StringComparison.OrdinalIgnoreCase);

        var rows = new List<object>();
        foreach (ShopTemplateRecord s in gameDataRepository.Shops.Values)
        {
            if (!string.IsNullOrEmpty(query) &&
                !s.NameKey.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !s.ShopId.ToString().Contains(query, StringComparison.Ordinal))
            {
                continue;
            }

            ItemTemplateEntity? item = OpenWorldRpgService.ResolveShopItemTemplate(gameDataRepository, s);
            if (matchedOnly && item is null)
            {
                continue;
            }

            rows.Add(new
            {
                shopId = s.ShopId,
                nameKey = s.NameKey,
                shopType = s.ShopType,
                price = s.Price > 0 ? s.Price : 100,
                itemId = item?.ItemId
            });

            if (rows.Count >= 25)
            {
                break;
            }
        }

        await WriteJsonAsync(context, 200, new { ok = true, count = rows.Count, shops = rows }, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleShopBuyAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        WorldSessionRegistry.ActiveWorldSession active = sessionRegistry.GetActiveSessions().FirstOrDefault();
        if (active.Session is null)
        {
            await WriteJsonAsync(context, 409, new { ok = false, error = "No active World client session." }, cancellationToken).ConfigureAwait(false);
            return;
        }

        using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
        string body = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        ShopBuyRequest? req = JsonSerializer.Deserialize<ShopBuyRequest>(body, JsonOptions);
        if (req is null || req.ShopId <= 0)
        {
            await WriteJsonAsync(context, 400, new { ok = false, error = "Expected JSON body: { shopId, quantity? }." }, cancellationToken).ConfigureAwait(false);
            return;
        }

        WorldSessionState s = active.Session;
        ShopPurchaseResult result;
        ulong charId;
        lock (s.SyncRoot)
        {
            result = OpenWorldRpgService.TryBuyShopItem(s, gameDataRepository, req.ShopId, req.Quantity ?? 1);
            charId = s.CharacterId;
        }

        if (!result.Ok)
        {
            await WriteJsonAsync(context, 400, new { ok = false, error = result.Message }, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (charId > 0 && result.GrantedEntity is { } inv)
        {
            await characterRepository.UpsertInventoryItemAsync(
                charId,
                inv.BagSlot,
                inv.ItemTemplateId,
                inv.Quantity,
                inv.ItemGuid,
                cancellationToken).ConfigureAwait(false);
        }

        await WriteJsonAsync(context, 200, new
        {
            ok = true,
            message = result.Message,
            shopId = result.ShopId,
            itemId = result.ItemTemplateId,
            bagSlot = result.BagSlot,
            quantity = result.Quantity,
            totalCost = result.TotalCost,
            sollant = result.RemainingSollant
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleListQuestsAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        string query = (context.Request.QueryString["q"] ?? string.Empty).Trim();
        IReadOnlyDictionary<int, QuestTemplateEntity> quests =
            gameDataRepository.CachedCatalog?.Quests ?? new Dictionary<int, QuestTemplateEntity>();

        var matches = quests.Values
            .Where(q => string.IsNullOrEmpty(query) ||
                        q.NameKey.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                        q.Chapter.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                        q.QuestId.ToString().Contains(query, StringComparison.Ordinal))
            .Take(25)
            .Select(q => new
            {
                questId = q.QuestId,
                nameKey = q.NameKey,
                chapter = q.Chapter
            })
            .ToArray();

        await WriteJsonAsync(context, 200, new { ok = true, count = matches.Length, quests = matches }, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleQuestAcceptAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        WorldSessionRegistry.ActiveWorldSession active = sessionRegistry.GetActiveSessions().FirstOrDefault();
        if (active.Session is null)
        {
            await WriteJsonAsync(context, 409, new { ok = false, error = "No active World client session." }, cancellationToken).ConfigureAwait(false);
            return;
        }

        using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
        string body = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        QuestAcceptRequest? req = JsonSerializer.Deserialize<QuestAcceptRequest>(body, JsonOptions);
        if (req is null || req.QuestId <= 0)
        {
            await WriteJsonAsync(context, 400, new { ok = false, error = "Expected JSON body: { questId, goal? }." }, cancellationToken).ConfigureAwait(false);
            return;
        }

        WorldSessionState s = active.Session;
        QuestActionResult result;
        lock (s.SyncRoot)
        {
            result = OpenWorldRpgService.AcceptQuest(s, gameDataRepository, req.QuestId, req.Goal ?? 1, active.OutboundWriter);
        }

        if (!result.Ok)
        {
            await WriteJsonAsync(context, 404, new { ok = false, error = result.Message }, cancellationToken).ConfigureAwait(false);
            return;
        }

        await WriteJsonAsync(context, 200, new
        {
            ok = true,
            message = result.Message,
            questId = result.QuestId,
            progress = result.Progress,
            goal = result.Goal,
            completed = result.Completed
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleQuestCompleteAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        WorldSessionRegistry.ActiveWorldSession active = sessionRegistry.GetActiveSessions().FirstOrDefault();
        if (active.Session is null)
        {
            await WriteJsonAsync(context, 409, new { ok = false, error = "No active World client session." }, cancellationToken).ConfigureAwait(false);
            return;
        }

        using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
        string body = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        QuestCompleteRequest? req = JsonSerializer.Deserialize<QuestCompleteRequest>(body, JsonOptions);
        if (req is null || req.QuestId <= 0)
        {
            await WriteJsonAsync(context, 400, new { ok = false, error = "Expected JSON body: { questId }." }, cancellationToken).ConfigureAwait(false);
            return;
        }

        WorldSessionState s = active.Session;
        QuestActionResult result;
        ulong charId;
        int level;
        long exp;
        int curHp;
        int maxHp;
        int curMp;
        int maxMp;
        lock (s.SyncRoot)
        {
            int delta = s.ActiveQuests.TryGetValue(req.QuestId, out ActiveQuestState? q)
                ? Math.Max(1, q.Goal - q.Progress)
                : 1;
            result = OpenWorldRpgService.AdvanceQuest(s, gameDataRepository, req.QuestId, delta, active.OutboundWriter);
            charId = s.CharacterId;
            level = s.Level;
            exp = s.Experience;
            curHp = s.CurrentHp;
            maxHp = s.MaxHp;
            curMp = s.CurrentMp;
            maxMp = s.MaxMp;
        }

        if (!result.Ok)
        {
            await WriteJsonAsync(context, 404, new { ok = false, error = result.Message }, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (charId > 0)
        {
            await characterRepository.UpdateCharacterProgressionAsync(charId, level, exp, cancellationToken).ConfigureAwait(false);
            if (result.Completed)
            {
                await characterRepository.UpdateCharacterVitalsAsync(charId, curHp, maxHp, curMp, maxMp, cancellationToken).ConfigureAwait(false);
            }
        }

        await WriteJsonAsync(context, 200, new
        {
            ok = true,
            message = result.Message,
            questId = result.QuestId,
            progress = result.Progress,
            goal = result.Goal,
            completed = result.Completed,
            expAwarded = result.ExpAwarded,
            sollantAwarded = result.SollantAwarded,
            level,
            experience = exp
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleListCraftsAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        string query = (context.Request.QueryString["q"] ?? string.Empty).Trim();
        bool matchedOnly = string.Equals(context.Request.QueryString["matchedOnly"], "true", StringComparison.OrdinalIgnoreCase);

        var rows = new List<object>();
        foreach (CraftRecipeRecord c in gameDataRepository.Crafts.Values)
        {
            if (!string.IsNullOrEmpty(query) &&
                !c.NameKey.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !c.CraftType.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !c.CraftId.ToString().Contains(query, StringComparison.Ordinal))
            {
                continue;
            }

            ItemTemplateEntity? item = OpenWorldRpgService.ResolveCraftResultItem(gameDataRepository, c);
            if (matchedOnly && item is null)
            {
                continue;
            }

            rows.Add(new
            {
                craftId = c.CraftId,
                nameKey = c.NameKey,
                craftType = c.CraftType,
                maxCount = c.MaxCount,
                itemId = item?.ItemId
            });

            if (rows.Count >= 25)
            {
                break;
            }
        }

        await WriteJsonAsync(context, 200, new { ok = true, count = rows.Count, crafts = rows }, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleCraftAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        WorldSessionRegistry.ActiveWorldSession active = sessionRegistry.GetActiveSessions().FirstOrDefault();
        if (active.Session is null)
        {
            await WriteJsonAsync(context, 409, new { ok = false, error = "No active World client session." }, cancellationToken).ConfigureAwait(false);
            return;
        }

        using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
        string body = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        CraftRequest? req = JsonSerializer.Deserialize<CraftRequest>(body, JsonOptions);
        if (req is null || req.CraftId <= 0)
        {
            await WriteJsonAsync(context, 400, new { ok = false, error = "Expected JSON body: { craftId, count? }." }, cancellationToken).ConfigureAwait(false);
            return;
        }

        WorldSessionState s = active.Session;
        CraftResult result;
        ulong charId;
        lock (s.SyncRoot)
        {
            result = OpenWorldRpgService.TryCraftRecipe(s, gameDataRepository, req.CraftId, req.Count ?? 1);
            charId = s.CharacterId;
        }

        if (!result.Ok)
        {
            await WriteJsonAsync(context, 400, new { ok = false, error = result.Message }, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (charId > 0 && result.GrantedEntity is { } inv)
        {
            await characterRepository.UpsertInventoryItemAsync(
                charId,
                inv.BagSlot,
                inv.ItemTemplateId,
                inv.Quantity,
                inv.ItemGuid,
                cancellationToken).ConfigureAwait(false);
        }

        await WriteJsonAsync(context, 200, new
        {
            ok = true,
            message = result.Message,
            craftId = result.CraftId,
            itemId = result.ItemTemplateId,
            bagSlot = result.BagSlot,
            count = result.Count,
            feeSollant = result.FeeSollant,
            sollant = result.RemainingSollant
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandlePopulateKastletonAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        WorldSessionRegistry.ActiveWorldSession active = sessionRegistry.GetActiveSessions().FirstOrDefault();
        if (active.Session is null)
        {
            await WriteJsonAsync(context, 409, new { ok = false, error = "No active World client session." }, cancellationToken).ConfigureAwait(false);
            return;
        }

        // Authentic FD_CT_ Kastleton town NPC templates shared with WorldPacketRouter auto-population
        // pending retail Kastleton PCAP coordinates.
        (int NpcId, float OffsetX, float OffsetY)[] townSpawns = WorldPacketRouter.KastletonTownHubSpawns;

        WorldSessionState s = active.Session;
        float baseX = WorldPacketRouter.KastletonTownHubCenter.X;
        float baseY = WorldPacketRouter.KastletonTownHubCenter.Y;
        float baseZ = WorldPacketRouter.KastletonTownHubCenter.Z;
        HashSet<int> existingTemplates;
        lock (s.SyncRoot)
        {
            if (s.ZoneId == WorldPacketRouter.OpenWorldZoneId && s.HasPlaintextPosition)
            {
                baseX = s.X;
                baseY = s.Y;
                baseZ = s.Z;
            }

            existingTemplates = s.SpawnedNpcs.Values
                .Where(n => n.CurrentHp > 0)
                .Select(n => n.NpcTemplateId)
                .ToHashSet();
        }

        var spawned = new List<object>();
        foreach ((int npcId, float ox, float oy) in townSpawns)
        {
            if (existingTemplates.Contains(npcId))
            {
                continue;
            }

            NpcRuntimeState? npc = await packetRouter.SpawnCatalogNpcAsync(
                s,
                npcId,
                baseX + ox,
                baseY + oy,
                baseZ,
                hostileOverride: false,
                active.OutboundWriter,
                cancellationToken).ConfigureAwait(false);
            if (npc is not null)
            {
                spawned.Add(new { entityId = npc.EntityId, npcId = npc.NpcTemplateId, x = npc.X, y = npc.Y, z = npc.Z });
            }
        }

        await WriteJsonAsync(context, 200, new
        {
            ok = true,
            message = spawned.Count > 0 ? $"Spawned {spawned.Count} Kastleton town NPC(s)." : "Kastleton town NPCs already present.",
            spawnedCount = spawned.Count,
            npcs = spawned
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleListAchievementsAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        string query = (context.Request.QueryString["q"] ?? string.Empty).Trim();
        var rows = gameDataRepository.Achievements.Values
            .Where(a => string.IsNullOrEmpty(query) ||
                        a.RewardKey.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                        a.AchievementType.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                        a.AchievementId.ToString().Contains(query, StringComparison.Ordinal))
            .Take(25)
            .Select(a => new
            {
                achievementId = a.AchievementId,
                rewardKey = a.RewardKey,
                achievementType = a.AchievementType,
                goalPoint = a.GoalPoint
            })
            .ToArray();

        await WriteJsonAsync(context, 200, new { ok = true, count = rows.Length, achievements = rows }, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleAchievementAdvanceAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        WorldSessionRegistry.ActiveWorldSession active = sessionRegistry.GetActiveSessions().FirstOrDefault();
        if (active.Session is null)
        {
            await WriteJsonAsync(context, 409, new { ok = false, error = "No active World client session." }, cancellationToken).ConfigureAwait(false);
            return;
        }

        using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
        string body = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        AchievementAdvanceRequest? req = JsonSerializer.Deserialize<AchievementAdvanceRequest>(body, JsonOptions);
        if (req is null || req.AchievementId <= 0)
        {
            await WriteJsonAsync(context, 400, new { ok = false, error = "Expected JSON body: { achievementId, delta? }." }, cancellationToken).ConfigureAwait(false);
            return;
        }

        WorldSessionState s = active.Session;
        AchievementActionResult result;
        ulong charId;
        int level;
        long exp;
        int curHp;
        int maxHp;
        int curMp;
        int maxMp;
        lock (s.SyncRoot)
        {
            result = OpenWorldRpgService.AdvanceAchievement(s, gameDataRepository, req.AchievementId, req.Delta ?? 1, active.OutboundWriter);
            charId = s.CharacterId;
            level = s.Level;
            exp = s.Experience;
            curHp = s.CurrentHp;
            maxHp = s.MaxHp;
            curMp = s.CurrentMp;
            maxMp = s.MaxMp;
        }

        if (!result.Ok)
        {
            await WriteJsonAsync(context, 404, new { ok = false, error = result.Message }, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (result.Completed && charId > 0)
        {
            await characterRepository.UpdateCharacterProgressionAsync(charId, level, exp, cancellationToken).ConfigureAwait(false);
            await characterRepository.UpdateCharacterVitalsAsync(charId, curHp, maxHp, curMp, maxMp, cancellationToken).ConfigureAwait(false);
        }

        await WriteJsonAsync(context, 200, new
        {
            ok = true,
            message = result.Message,
            achievementId = result.AchievementId,
            progress = result.Progress,
            goalPoint = result.GoalPoint,
            completed = result.Completed,
            expAwarded = result.ExpAwarded,
            sollantAwarded = result.SollantAwarded,
            level,
            experience = exp
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleListSocialAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        string query = (context.Request.QueryString["q"] ?? string.Empty).Trim();
        var rows = gameDataRepository.Social.Values
            .Where(s => string.IsNullOrEmpty(query) ||
                        s.NameKey.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                        s.Kind.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                        s.SocialId.ToString().Contains(query, StringComparison.Ordinal))
            .Take(25)
            .Select(s => new
            {
                socialId = s.SocialId,
                nameKey = s.NameKey,
                kind = s.Kind,
                durationMs = s.DurationMs
            })
            .ToArray();

        await WriteJsonAsync(context, 200, new { ok = true, count = rows.Length, social = rows }, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleSocialTriggerAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        WorldSessionRegistry.ActiveWorldSession active = sessionRegistry.GetActiveSessions().FirstOrDefault();
        if (active.Session is null)
        {
            await WriteJsonAsync(context, 409, new { ok = false, error = "No active World client session." }, cancellationToken).ConfigureAwait(false);
            return;
        }

        using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
        string body = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        SocialTriggerRequest? req = JsonSerializer.Deserialize<SocialTriggerRequest>(body, JsonOptions);
        if (req is null || req.SocialId <= 0)
        {
            await WriteJsonAsync(context, 400, new { ok = false, error = "Expected JSON body: { socialId }." }, cancellationToken).ConfigureAwait(false);
            return;
        }

        WorldSessionState s = active.Session;
        SocialActionResult result;
        lock (s.SyncRoot)
        {
            result = OpenWorldRpgService.TriggerSocialAction(s, gameDataRepository, req.SocialId, DateTimeOffset.UtcNow);
        }

        if (!result.Ok)
        {
            await WriteJsonAsync(context, 404, new { ok = false, error = result.Message }, cancellationToken).ConfigureAwait(false);
            return;
        }

        await WriteJsonAsync(context, 200, new
        {
            ok = true,
            message = result.Message,
            socialId = result.SocialId,
            nameKey = result.NameKey,
            durationMs = result.DurationMs
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleListWeaponsAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        string typeFilter = (context.Request.QueryString["type"] ?? string.Empty).Trim();
        string query = (context.Request.QueryString["q"] ?? string.Empty).Trim();
        IReadOnlyDictionary<int, ItemTemplateEntity> items =
            gameDataRepository.CachedCatalog?.Items ?? new Dictionary<int, ItemTemplateEntity>();

        var rows = items.Values
            .Where(i => !string.IsNullOrWhiteSpace(i.WeaponType) &&
                        (string.IsNullOrEmpty(typeFilter) || i.WeaponType.Equals(typeFilter, StringComparison.OrdinalIgnoreCase)) &&
                        (string.IsNullOrEmpty(query) || i.NameKey.Contains(query, StringComparison.OrdinalIgnoreCase) || i.ItemId.ToString().Contains(query, StringComparison.Ordinal)))
            .Take(25)
            .Select(i => new
            {
                itemId = i.ItemId,
                nameKey = i.NameKey,
                weaponType = i.WeaponType,
                grade = i.Grade
            })
            .ToArray();

        await WriteJsonAsync(context, 200, new { ok = true, count = rows.Length, weapons = rows }, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleEquipWeaponAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        WorldSessionRegistry.ActiveWorldSession active = sessionRegistry.GetActiveSessions().FirstOrDefault();
        if (active.Session is null)
        {
            await WriteJsonAsync(context, 409, new { ok = false, error = "No active World client session." }, cancellationToken).ConfigureAwait(false);
            return;
        }

        using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
        string body = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        EquipWeaponRequest? req = JsonSerializer.Deserialize<EquipWeaponRequest>(body, JsonOptions);
        if (req is null || req.ItemId <= 0)
        {
            await WriteJsonAsync(context, 400, new { ok = false, error = "Expected JSON body: { slot: 0|1, itemId }." }, cancellationToken).ConfigureAwait(false);
            return;
        }

        WorldSessionState s = active.Session;
        EquipWeaponResult result;
        ulong charId;
        byte[] loadoutBytes;
        byte[] skillBarBytes;
        byte[] statsBytes;
        byte[] skillListBytes;
        byte[] skillSummaryBytes;
        lock (s.SyncRoot)
        {
            result = OpenWorldRpgService.TryEquipWeapon(s, gameDataRepository, req.Slot, req.ItemId);
            if (result.Ok)
            {
                equipmentHandler.EnsureEquippedWeaponSkillsLearned(s);
            }
            charId = s.CharacterId;
            loadoutBytes = EquipmentAndWeaponHandler.BuildEquipmentLoadout(s).ToByteArray();
            skillBarBytes = equipmentHandler.BuildActiveSkillBar(s, unlockAll: s.CutsceneCompleted, hotbarOnly: true).ToByteArray();
            statsBytes = EquipmentAndWeaponHandler.BuildWeaponSwapStatsReply(s, s.ActiveWeaponSlot).ToByteArray();
            skillListBytes = WorldPacketRouter.BuildSkillList(s).ToByteArray();
            skillSummaryBytes = WorldPacketRouter.BuildSkillSummaryList(s).ToByteArray();
        }

        if (!result.Ok)
        {
            await WriteJsonAsync(context, 400, new { ok = false, error = result.Message }, cancellationToken).ConfigureAwait(false);
            return;
        }

        active.OutboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.ZoneEquipmentLoadoutNotifyS2C, loadoutBytes));
        active.OutboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.ZoneSkillListNotifyS2C, skillListBytes));
        active.OutboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.ZoneSkillSummaryListNotifyS2C, skillSummaryBytes));
        active.OutboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.ZoneActiveSkillBarNotifyS2C, skillBarBytes));
        active.OutboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.ZoneWeaponSwapStatsS2C, statsBytes));

        if (charId > 0 && result.EquippedEntity is { } eq)
        {
            await characterRepository.UpsertEquipmentItemAsync(
                charId,
                eq.EquipSlot,
                eq.ItemTemplateId,
                eq.ItemGuid,
                eq.EnhancementLevel,
                cancellationToken).ConfigureAwait(false);
        }

        await WriteJsonAsync(context, 200, new
        {
            ok = true,
            message = result.Message,
            slot = result.Slot,
            equipSlot = result.EquipSlot,
            itemId = result.ItemTemplateId,
            weaponType = result.WeaponType
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleEquipWeaponByTypeAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        WorldSessionRegistry.ActiveWorldSession active = sessionRegistry.GetActiveSessions().FirstOrDefault();
        if (active.Session is null)
        {
            await WriteJsonAsync(context, 409, new { ok = false, error = "No active World client session." }, cancellationToken).ConfigureAwait(false);
            return;
        }

        using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
        string body = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        EquipWeaponByTypeRequest? req = JsonSerializer.Deserialize<EquipWeaponByTypeRequest>(body, JsonOptions);
        if (req is null || string.IsNullOrWhiteSpace(req.WeaponType))
        {
            await WriteJsonAsync(context, 400, new { ok = false, error = "Expected JSON body: { slot: 0|1, weaponType }." }, cancellationToken).ConfigureAwait(false);
            return;
        }

        ItemTemplateEntity? match = gameDataRepository.CachedCatalog?.Items.Values
            .FirstOrDefault(i => i.WeaponType.Equals(req.WeaponType.Trim(), StringComparison.OrdinalIgnoreCase));
        if (match is null)
        {
            await WriteJsonAsync(context, 404, new { ok = false, error = $"No item found for weaponType '{req.WeaponType}'." }, cancellationToken).ConfigureAwait(false);
            return;
        }

        WorldSessionState s = active.Session;
        EquipWeaponResult result;
        ulong charId;
        byte[] loadoutBytes;
        byte[] skillBarBytes;
        byte[] statsBytes;
        byte[] skillListBytes;
        byte[] skillSummaryBytes;
        lock (s.SyncRoot)
        {
            result = OpenWorldRpgService.TryEquipWeapon(s, gameDataRepository, req.Slot, match.ItemId);
            if (result.Ok)
            {
                equipmentHandler.EnsureEquippedWeaponSkillsLearned(s);
            }
            charId = s.CharacterId;
            loadoutBytes = EquipmentAndWeaponHandler.BuildEquipmentLoadout(s).ToByteArray();
            skillBarBytes = equipmentHandler.BuildActiveSkillBar(s, unlockAll: s.CutsceneCompleted, hotbarOnly: true).ToByteArray();
            statsBytes = EquipmentAndWeaponHandler.BuildWeaponSwapStatsReply(s, s.ActiveWeaponSlot).ToByteArray();
            skillListBytes = WorldPacketRouter.BuildSkillList(s).ToByteArray();
            skillSummaryBytes = WorldPacketRouter.BuildSkillSummaryList(s).ToByteArray();
        }

        if (!result.Ok)
        {
            await WriteJsonAsync(context, 400, new { ok = false, error = result.Message }, cancellationToken).ConfigureAwait(false);
            return;
        }

        active.OutboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.ZoneEquipmentLoadoutNotifyS2C, loadoutBytes));
        active.OutboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.ZoneSkillListNotifyS2C, skillListBytes));
        active.OutboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.ZoneSkillSummaryListNotifyS2C, skillSummaryBytes));
        active.OutboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.ZoneActiveSkillBarNotifyS2C, skillBarBytes));
        active.OutboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.ZoneWeaponSwapStatsS2C, statsBytes));

        if (charId > 0 && result.EquippedEntity is { } eq)
        {
            await characterRepository.UpsertEquipmentItemAsync(
                charId,
                eq.EquipSlot,
                eq.ItemTemplateId,
                eq.ItemGuid,
                eq.EnhancementLevel,
                cancellationToken).ConfigureAwait(false);
        }

        await WriteJsonAsync(context, 200, new
        {
            ok = true,
            message = result.Message,
            slot = result.Slot,
            equipSlot = result.EquipSlot,
            itemId = result.ItemTemplateId,
            weaponType = result.WeaponType
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandlePopulateBlackhowlAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        WorldSessionRegistry.ActiveWorldSession active = sessionRegistry.GetActiveSessions().FirstOrDefault();
        if (active.Session is null)
        {
            await WriteJsonAsync(context, 409, new { ok = false, error = "No active World client session." }, cancellationToken).ConfigureAwait(false);
            return;
        }

        // Authentic hostile Blackhowl Plains wolf templates shared with WorldPacketRouter auto-population
        // pending retail Blackhowl Plains PCAP coordinates.
        (int NpcId, float OffsetX, float OffsetY)[] wolfSpawns = WorldPacketRouter.BlackhowlWolfCampSpawns;

        WorldSessionState s = active.Session;
        float baseX = WorldPacketRouter.BlackhowlWolfCampCenter.X;
        float baseY = WorldPacketRouter.BlackhowlWolfCampCenter.Y;
        float baseZ = WorldPacketRouter.BlackhowlWolfCampCenter.Z;
        HashSet<int> existingTemplates;
        lock (s.SyncRoot)
        {
            if (s.ZoneId == WorldPacketRouter.OpenWorldZoneId && s.HasPlaintextPosition)
            {
                baseX = s.X;
                baseY = s.Y;
                baseZ = s.Z;
            }

            existingTemplates = s.SpawnedNpcs.Values
                .Where(n => n.CurrentHp > 0)
                .Select(n => n.NpcTemplateId)
                .ToHashSet();
        }

        var spawned = new List<object>();
        foreach ((int npcId, float ox, float oy) in wolfSpawns)
        {
            if (existingTemplates.Contains(npcId))
            {
                continue;
            }

            NpcRuntimeState? npc = await packetRouter.SpawnCatalogNpcAsync(
                s,
                npcId,
                baseX + ox,
                baseY + oy,
                baseZ,
                hostileOverride: true,
                active.OutboundWriter,
                cancellationToken).ConfigureAwait(false);
            if (npc is not null)
            {
                spawned.Add(new { entityId = npc.EntityId, npcId = npc.NpcTemplateId, x = npc.X, y = npc.Y, z = npc.Z });
            }
        }

        await WriteJsonAsync(context, 200, new
        {
            ok = true,
            message = spawned.Count > 0 ? $"Spawned {spawned.Count} Blackhowl Plains wolf NPC(s)." : "Blackhowl Plains wolves already present.",
            spawnedCount = spawned.Count,
            npcs = spawned
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleGetStateAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        WorldSessionRegistry.ActiveWorldSession active = sessionRegistry.GetActiveSessions().FirstOrDefault();
        if (active.Session is null)
        {
            await WriteJsonAsync(context, 200, new { ok = true, connected = false }, cancellationToken).ConfigureAwait(false);
            return;
        }

        WorldSessionState s = active.Session;
        object payload;
        lock (s.SyncRoot)
        {
            payload = new
            {
                ok = true,
                connected = true,
                charName = s.CharacterName,
                zoneId = s.ZoneId,
                level = s.Level,
                experience = s.Experience,
                sollant = s.Sollant,
                activeWeaponSlot = s.ActiveWeaponSlot,
                equipment = s.Equipment.Select(eq => new
                {
                    equipSlot = eq.EquipSlot,
                    itemId = eq.ItemTemplateId,
                    weaponType = gameDataRepository.CachedCatalog?.Items.TryGetValue(eq.ItemTemplateId, out ItemTemplateEntity? it) == true ? it.WeaponType : string.Empty
                }).ToArray(),
                inventory = s.Inventory.Select(inv => new
                {
                    bagSlot = inv.BagSlot,
                    itemId = inv.ItemTemplateId,
                    quantity = inv.Quantity
                }).ToArray(),
                activeQuests = s.ActiveQuests.Values.Select(q => new
                {
                    questId = q.QuestId,
                    progress = q.Progress,
                    goal = q.Goal,
                    completed = q.Completed
                }).ToArray(),
                achievements = s.Achievements.Values.Select(a => new
                {
                    achievementId = a.AchievementId,
                    progress = a.Progress,
                    goalPoint = a.GoalPoint,
                    completed = a.Completed
                }).ToArray(),
                activeAbnormals = s.ActiveAbnormals.Values.Select(ab => new
                {
                    abnormalId = ab.AbnormalId,
                    nameKey = ab.NameKey,
                    stacks = ab.Stacks
                }).ToArray()
            };
        }

        await WriteJsonAsync(context, 200, payload, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleNpcInteractAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        WorldSessionRegistry.ActiveWorldSession active = sessionRegistry.GetActiveSessions().FirstOrDefault();
        if (active.Session is null)
        {
            await WriteJsonAsync(context, 409, new { ok = false, error = "No active World client session." }, cancellationToken).ConfigureAwait(false);
            return;
        }

        using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
        string body = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        NpcInteractRequest? req = string.IsNullOrWhiteSpace(body)
            ? new NpcInteractRequest()
            : JsonSerializer.Deserialize<NpcInteractRequest>(body, JsonOptions);

        WorldSessionState s = active.Session;
        NpcRuntimeState? target = null;
        int invCount;
        lock (s.SyncRoot)
        {
            invCount = s.Inventory.Count;
            if (req?.EntityId is ulong reqId && reqId > 0)
            {
                s.SpawnedNpcs.TryGetValue(reqId, out target);
            }
            else if (s.CurrentTargetEntityId > 0 && s.SpawnedNpcs.TryGetValue(s.CurrentTargetEntityId, out NpcRuntimeState? cur))
            {
                target = cur;
            }
            else
            {
                float px = s.HasPlaintextPosition ? s.X : s.AnchorX;
                float py = s.HasPlaintextPosition ? s.Y : s.AnchorY;
                target = s.SpawnedNpcs.Values
                    .Where(n => n.CurrentHp > 0 && !n.IsHostile)
                    .OrderBy(n => ((n.X - px) * (n.X - px)) + ((n.Y - py) * (n.Y - py)))
                    .FirstOrDefault();
            }
        }

        if (target is null || target.CurrentHp <= 0)
        {
            await WriteJsonAsync(context, 404, new { ok = false, error = "No nearby non-hostile NPC found to interact with." }, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (target.IsHostile)
        {
            await WriteJsonAsync(context, 400, new { ok = false, error = "Cannot talk to hostile NPC." }, cancellationToken).ConfigureAwait(false);
            return;
        }

        string nameKey = gameDataRepository.CachedCatalog?.Npcs.TryGetValue(target.NpcTemplateId, out NpcTemplateEntity? tpl) == true
            ? tpl.NameKey
            : $"Npc_{target.NpcTemplateId}";
        string role = OpenWorldRpgService.ResolveNpcRole(nameKey);

        int serviceCount = role switch
        {
            "Vendor" => gameDataRepository.Shops.Values.Count(sh => OpenWorldRpgService.ResolveShopItemTemplate(gameDataRepository, sh) is not null),
            "Crafter" => gameDataRepository.Crafts.Values.Count(cr => OpenWorldRpgService.ResolveCraftResultItem(gameDataRepository, cr) is not null),
            "QuestGiver" => gameDataRepository.CachedCatalog?.Quests.Values.Count(q => q.NameKey.Contains("Castler", StringComparison.OrdinalIgnoreCase)) ?? 0,
            "Storage" => invCount,
            _ => 0
        };

        string greeting = role switch
        {
            "Vendor" => "Welcome to Kastleton Goods! Browse our wares with /dev/shops.",
            "Crafter" => "Need gear forged or repaired? Check /dev/crafts.",
            "QuestGiver" => "Kastleton's Resistance needs aid against the Blackhowl packs. Check /dev/quests?q=Castler.",
            "Storage" => $"Your Kastleton storage vault is open ({invCount} bag item(s) tracked).",
            _ => $"Greetings, traveler ({nameKey})."
        };

        await WriteJsonAsync(context, 200, new
        {
            ok = true,
            entityId = target.EntityId,
            npcId = target.NpcTemplateId,
            nameKey,
            role,
            greeting,
            serviceCount
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleListMorphsAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        string query = (context.Request.QueryString["q"] ?? string.Empty).Trim();
        string typeFilter = (context.Request.QueryString["type"] ?? string.Empty).Trim();

        var rows = gameDataRepository.Morphs.Values
            .Where(m => (string.IsNullOrEmpty(typeFilter) || m.MorphType.Contains(typeFilter, StringComparison.OrdinalIgnoreCase)) &&
                        (string.IsNullOrEmpty(query) ||
                         m.NameKey.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                         m.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                         m.MorphId.ToString().Contains(query, StringComparison.Ordinal)))
            .Take(25)
            .Select(m => new
            {
                morphId = m.MorphId,
                nameKey = m.NameKey,
                displayName = m.DisplayName,
                morphType = m.MorphType,
                moveSpeed = m.MoveSpeed
            })
            .ToArray();

        await WriteJsonAsync(context, 200, new { ok = true, count = rows.Length, morphs = rows }, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleEquipMorphAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        WorldSessionRegistry.ActiveWorldSession active = sessionRegistry.GetActiveSessions().FirstOrDefault();
        if (active.Session is null)
        {
            await WriteJsonAsync(context, 409, new { ok = false, error = "No active World client session." }, cancellationToken).ConfigureAwait(false);
            return;
        }

        using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
        string body = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        MorphEquipRequest? req = JsonSerializer.Deserialize<MorphEquipRequest>(body, JsonOptions);
        if (req is null || req.MorphId <= 0)
        {
            await WriteJsonAsync(context, 400, new { ok = false, error = "Expected JSON body: { morphId }." }, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!gameDataRepository.Morphs.TryGetValue(req.MorphId, out MorphTemplateRecord? morph))
        {
            await WriteJsonAsync(context, 404, new { ok = false, error = $"Morph {req.MorphId} not found in morphs.json." }, cancellationToken).ConfigureAwait(false);
            return;
        }

        uint morphId = (uint)morph.MorphId;
        WorldSessionState s = active.Session;
        lock (s.SyncRoot)
        {
            s.ActiveMorphId = morphId;
        }

        var unlockList = new ZoneMorphUnlockListNotify
        {
            Entries = { new ZoneMorphUnlockEntry { MorphOrAreaId = morphId } }
        };
        uint ackOpcode = morph.MorphType.Contains("Glide", StringComparison.OrdinalIgnoreCase) ||
                         morph.MorphType.Contains("Fly", StringComparison.OrdinalIgnoreCase)
            ? WorldOpcodes.ZoneGlideMorphEquipAckS2C
            : WorldOpcodes.ZoneDashMorphEquipAckS2C;

        active.OutboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.ZoneMorphUnlockListNotifyS2C, unlockList.ToByteArray()));
        active.OutboundWriter.TryWrite(new RawPacketFrame(ackOpcode, new ZoneMorphAckNotify { MorphId = morphId }.ToByteArray()));

        await WriteJsonAsync(context, 200, new
        {
            ok = true,
            message = $"Equipped morph {morph.NameKey} ({morph.MorphId}).",
            morphId = morph.MorphId,
            nameKey = morph.NameKey,
            morphType = morph.MorphType,
            moveSpeed = morph.MoveSpeed
        }, cancellationToken).ConfigureAwait(false);
    }

    private static async Task WriteJsonAsync(
        HttpListenerContext context,
        int statusCode,
        object body,
        CancellationToken cancellationToken)
    {
        string json = JsonSerializer.Serialize(body, JsonOptions);
        byte[] bytes = Encoding.UTF8.GetBytes(json);
        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "application/json; charset=utf-8";
        context.Response.ContentLength64 = bytes.Length;
        await context.Response.OutputStream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
    }
}
