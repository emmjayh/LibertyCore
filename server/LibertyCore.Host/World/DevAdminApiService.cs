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
    IGameDataRepository gameDataRepository) : BackgroundService
{
    private const string ListenerPrefix = "http://127.0.0.1:11099/";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private sealed record TeleportRequest(float X, float Y, float Z);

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

            if (method == "POST" && path.Equals("/dev/tp", StringComparison.OrdinalIgnoreCase))
            {
                await HandleTeleportAsync(context, cancellationToken).ConfigureAwait(false);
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

        List<RawPacketFrame> batch = [];
        lock (active.Session.SyncRoot)
        {
            ApplyWarpToSessionLocked(active.Session, req.X, req.Y, req.Z, batch);
        }

        active.OutboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.Lz4BatchS2C, Lz4BlockCodec.EncodeBatchedFrames([.. batch])));
        logger.LogInformation("DevAdmin: Teleported {Char} to ({X}, {Y}, {Z}).", active.Session.CharacterName, req.X, req.Y, req.Z);
        await WriteJsonAsync(context, 200, new { ok = true, message = $"Teleported to ({req.X:F1}, {req.Y:F1}, {req.Z:F1})" }, cancellationToken).ConfigureAwait(false);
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
                await packetRouter.TriggerMapTransitionAsync(s, WorldPacketRouter.OpenWorldZoneId, writer, cancellationToken).ConfigureAwait(false);
                await WriteJsonAsync(context, 200, new { ok = true, message = "Teleported to Open World (Zone 20000 / Kastleton)" }, cancellationToken).ConfigureAwait(false);
                return;

            default:
                await WriteJsonAsync(context, 400, new { ok = false, error = $"Unknown action '{action}'. Expected swapweapon|bosscutscene|exittoopenworld." }, cancellationToken).ConfigureAwait(false);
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
