using System.Threading.Channels;
using Google.Protobuf;
using LibertyCore.Shared.Packets;
using LibertyCore.Shared.Persistence;
using LibertyCore.Shared.Protocol;
using LibertyCore.Shared.World;
using LibertyCore.World.Networking;
using LibertyCore.World.Simulation;

namespace LibertyCore.World.Handlers;

/// <summary>
/// Modular 5-state NPC AI &amp; physics engine (<c>Idle -> Aggro -> Chase -> Attack -> Evade</c>),
/// backed by <see cref="FloorElevationGrid"/> (<c>data/nav/zone_20212_floor.json</c>) for smooth
/// Z-clamped chase steps, fury/telegraph melee attacks, and clean evade resets.
/// </summary>
public sealed class NpcAiAndPhysicsEngine(IGameDataRepository? gameDataRepository = null)
{
    public void StepTutorialNpcAi(
        WorldSessionState session,
        FloorElevationGrid floorGrid,
        ChannelWriter<RawPacketFrame> outboundWriter,
        DateTimeOffset now)
    {
        if (session.SpawnedNpcs.Count == 0 || session.FreezeAi || !string.IsNullOrEmpty(session.ActiveCutsceneName))
        {
            return;
        }

        var timestamp = new GateTimestamp
        {
            Seconds = now.ToUnixTimeSeconds(),
            Nanos = (int)((now.Ticks % TimeSpan.TicksPerSecond) * 100)
        };

        float refX = session.HasPlaintextPosition ? session.X : session.AnchorX;
        float refY = session.HasPlaintextPosition ? session.Y : session.AnchorY;
        float refZ = session.HasPlaintextPosition ? session.Z : session.AnchorZ;
        float patrolAoiRadiusCm = session.HasPlaintextPosition ? 25_000.0f : 60_000.0f;
        float patrolAoiRadiusSq = patrolAoiRadiusCm * patrolAoiRadiusCm;
        List<RawPacketFrame>? patrolBatch = null;

        foreach (NpcRuntimeState npc in session.SpawnedNpcs.Values)
        {
            if (npc.CurrentHp <= 0 || now < npc.StunnedUntilUtc)
            {
                continue;
            }

            if (!npc.IsHostile)
            {
                // Friendly NPCs (townsfolk, guards, vendors, training dummies) never aggro or attack;
                // those with verified retail patrol paths walk smoothly along their routes within 150m AoI.
                npc.IsAggroed = false;
                npc.AiState = NpcAiState.Idle;
                npc.PendingHitAtUtc = null;
                if (npc.PatrolWaypoints.Count >= 2)
                {
                    float pdx = refX - npc.X;
                    float pdy = refY - npc.Y;
                    if (((pdx * pdx) + (pdy * pdy)) <= patrolAoiRadiusSq)
                    {
                        patrolBatch ??= [];
                        StepNpcPatrol(session, npc, floorGrid, patrolBatch, now);
                    }
                }

                continue;
            }

            if (!session.IsAlive)
            {
                npc.IsAggroed = false;
                npc.AiState = NpcAiState.Idle;
                npc.PendingHitAtUtc = null;
                continue;
            }

            if (TutorialDirector.IsTutorialBoss(session, npc) &&
                (session.TutorialStage >= 4 || npc.CurrentHp <= TutorialDirector.GetBossHpFloor(npc)))
            {
                npc.IsAggroed = false;
                npc.AiState = NpcAiState.Idle;
                npc.PendingHitAtUtc = null;
                continue;
            }

            float dx = refX - npc.X;
            float dy = refY - npc.Y;
            float dz = refZ - npc.Z;
            float distSq2D = (dx * dx) + (dy * dy);
            float dist2D = MathF.Sqrt(distSq2D);

            // 1. Resolve scheduled wind-up attack hit only while the player remains within strict 240cm horizontal melee reach
            // and within the same cave corridor elevation (|dz| <= 250cm) to prevent phantom wall/floor/ranged melee damage.
            // When C2S walking is encrypted (!HasPlaintextPosition), once the player has walked away without attacking
            // (EncryptedStepsWithoutCast >= 2 or >= 350cm walked), AnchorX/Y is stale even after the player stops moving.
            const float MaxCorridorDeltaZ = 250.0f;
            const float MaxMeleeImpactRangeCm = 240.0f;
            bool playerWalkedAwayEncrypted = !session.HasPlaintextPosition &&
                                             (session.EncryptedStepsWithoutCast >= 2 || session.EncryptedMoveCreditCm >= 350.0f);
            bool playerLeashedAwayEncrypted = !session.HasPlaintextPosition &&
                                              session.ZoneId != WorldPacketRouter.TutorialZoneId &&
                                              (session.EncryptedStepsWithoutCast >= 4 || session.EncryptedMoveCreditCm >= 1200.0f);
            if (npc.PendingHitAtUtc is { } pendingHitAt && now >= pendingHitAt)
            {
                npc.PendingHitAtUtc = null;
                int postSwingRecoveryMs = ResolvePostSwingRecoveryMs(npc.PendingSkillHash);
                npc.NextAttackUtc = now.AddMilliseconds(postSwingRecoveryMs);
                if (dist2D > MaxMeleeImpactRangeCm || MathF.Abs(dz) > MaxCorridorDeltaZ || playerWalkedAwayEncrypted)
                {
                    npc.NextMoveUtc = now.AddMilliseconds(250);
                    continue;
                }

                bool blockedByQ = now <= session.BlockActiveUntilUtc;
                WorldTemplateCatalog? catalog = gameDataRepository?.CachedCatalog;
                NpcTemplateEntity? npcTpl = null;
                SkillTemplateEntity? npcSkillTpl = null;
                SkillEffectEntity? npcSkillEff = null;
                if (catalog is not null)
                {
                    catalog.Npcs.TryGetValue(npc.NpcTemplateId, out npcTpl);
                    int npcSkillKey = unchecked((int)npc.PendingSkillHash);
                    catalog.Skills.TryGetValue(npcSkillKey, out npcSkillTpl);
                    catalog.SkillEffects?.TryGetValue(npcSkillKey, out npcSkillEff);
                }

                CombatantStats npcAttackerStats = CombatantStats.ForNpc(npc, npcTpl);
                CombatantStats playerDefenderStats = CombatantStats.ForPlayer(session, DamageType.Melee);
                SkillPotency npcSkillPotency = CombatDamageCalculator.ResolveSkillPotency(
                    npcSkillTpl,
                    npcSkillEff,
                    npc.PendingDamage,
                    DamageType.Melee,
                    (npcAttackerStats.MinDamage + npcAttackerStats.MaxDamage) * 0.5f);

                DamageCalculationResult npcHit = CombatDamageCalculator.CalculateHit(
                    new DamageRollInput(
                        Attacker: npcAttackerStats,
                        Defender: playerDefenderStats,
                        Skill: npcSkillPotency,
                        IsDefenderBlocking: blockedByQ,
                        IsFullParry: blockedByQ,
                        DefaultReactionFlags: 70,
                        DefaultEffectId: npc.PendingEffectId,
                        DefaultSkillHash: npc.PendingSkillHash,
                        DefenderCurrentHp: session.CurrentHp,
                        EnforceNonLethalFloor: session.ZoneId == WorldPacketRouter.TutorialZoneId));

                int appliedDamage = session.GodMode ? 0 : ((Math.Max(0, npcHit.AppliedDamage) + 1) & ~1);
                bool playerDied = false;
                if (appliedDamage > 0)
                {
                    int minHp = session.ZoneId == WorldPacketRouter.TutorialZoneId ? 2 : 0;
                    session.CurrentHp = Math.Max(minHp, (session.CurrentHp - appliedDamage) & ~1);
                    session.LastDamageTakenUtc = now;
                    playerDied = session.ZoneId != WorldPacketRouter.TutorialZoneId && session.CurrentHp <= 0;
                }
                int wirePlayerHp = session.CurrentHp & ~1;

                // Flush damage event (0x12344A7F), player HP vital update (0x12346E77), and attack cooldown (0x12344479)
                // atomically in a single LZ4 batch at HitFrameMs with zero extra tick delay.
                List<RawPacketFrame> hitBatch =
                [
                    new RawPacketFrame(
                        WorldOpcodes.ZoneSkillHitEffectNotifyS2C,
                        new ZoneSkillHitEffectNotify
                        {
                            EffectId = npcHit.EffectId,
                            TargetEntityId = session.EntityId,
                            AttackerEntityId = npc.EntityId,
                            CastSequence = npc.NpcCastSequence,
                            RawDamage = new ZoneStatIntValue { Value = session.GodMode ? 0 : ((Math.Max(0, npcHit.RawDamage) + 1) & ~1) },
                            HitCount = npcHit.HitCount,
                            AppliedDamage = new ZoneStatIntValue { Value = appliedDamage & ~1 },
                            RemainingHp = new ZoneStatIntValue { Value = wirePlayerHp },
                            ReactionFlags = npcHit.ReactionFlags,
                            SkillHash = npcHit.SkillHash,
                            TargetTransform = new WorldTransform
                            {
                                Position = new WorldVector3 { X = refX, Y = refY, Z = refZ },
                                Heading = session.Heading
                            },
                            HitTimeMs = npcHit.IsFullParry ? 4000 : npc.PendingHitTimeMs,
                            Flag21 = session.GodMode ? 0 : npcHit.Flag21
                        }.ToByteArray()),
                    new RawPacketFrame(
                        WorldOpcodes.ZonePlayerStatsUpdateS2C,
                        new ZonePlayerStatsUpdate
                        {
                            Delta = new ZonePlayerStatsDelta
                            {
                                HpStateOrCurrent = new ZoneStatIntValue { Value = wirePlayerHp },
                                CurrentHp = new ZoneStatIntValue { Value = wirePlayerHp },
                                LevelSummary = new ZonePlayerLevelSummary
                                {
                                    Summary = new ZonePlayerLevelValue { Id = 12, Value = session.ActiveWeaponSlot == 1 ? 804 : 3344 },
                                    Tier = session.ActiveWeaponSlot == 1 ? 3 : 5
                                }
                            },
                            UnknownField2 = ByteString.Empty
                        }.ToByteArray()),
                    new RawPacketFrame(
                        WorldOpcodes.ZoneSkillCooldownNotifyS2C,
                        new ZoneSkillCooldownNotify
                        {
                            TargetEntityId = npc.EntityId,
                            TriggerHash = npc.PendingSkillHash,
                            UnknownField7 = npc.NpcCastSequence,
                            CasterEntityId = session.EntityId,
                            UnknownField12 = 9
                        }.ToByteArray())
                ];

                if (blockedByQ)
                {
                    // Retail 110200.pcapng [672] & 231357.pcapng [693]: swap Q Defense slot to Counterattack variant on perfect parry.
                    uint parrySkillId = session.ZoneId == WorldPacketRouter.TutorialZoneId
                        ? EquipmentAndWeaponHandler.GreatswordDefenseBaseId
                        : EquipmentAndWeaponHandler.ResolveActiveDefenseSkillId(session, gameDataRepository);
                    var parryBar = new ZoneActiveSkillBarNotify { PresetId = 1 };
                    parryBar.Entries.Add(new ZoneActiveSkillEntry
                    {
                        SkillId = parrySkillId,
                        EquippedVariantOrFlag = parrySkillId == EquipmentAndWeaponHandler.GreatswordDefenseBaseId ? 1933593884u : parrySkillId
                    });
                    hitBatch.Add(new RawPacketFrame(WorldOpcodes.ZoneActiveSkillBarNotifyS2C, parryBar.ToByteArray()));

                    if (session.ZoneId == WorldPacketRouter.TutorialZoneId && session.TutorialStage <= 2)
                    {
                        hitBatch.Add(new RawPacketFrame(
                            WorldOpcodes.ZoneCodexDialogNotifyS2C,
                            new ZoneCodexDialogNotify { CodexId = "CD_Tutorial_DefenceAction_001" }.ToByteArray()));
                        // Retail 110200.pcapng [526..529]: unlock CO_Skill (Skills Tab 'K') upon blocking Boss 2's Fury Attack.
                        TutorialDirector.AppendSkillsTabUnlock(hitBatch, now);
                    }
                }

                if (playerDied)
                {
                    session.PendingPlayerHits.Clear();
                    session.PendingCastEndAtUtc = null;
                    session.ActionLockUntilUtc = DateTimeOffset.MinValue;
                    session.AutoAttackEngaged = false;
                    session.AutoAttackBlockedUntilUtc = DateTimeOffset.MinValue;
                    session.CurrentTargetEntityId = 0;
                    session.InCombatStance = false;
                    WorldPacketRouter.AppendMorphCleanupFramesLocked(session, hitBatch);
                    foreach (NpcRuntimeState other in session.SpawnedNpcs.Values)
                    {
                        if (other.IsHostile)
                        {
                            other.IsAggroed = false;
                            other.PendingHitAtUtc = null;
                            other.AiState = NpcAiState.Evade;
                        }
                    }

                    hitBatch.Add(new RawPacketFrame(
                        WorldOpcodes.ZoneSkillCastEndNotifyS2C,
                        new ZoneSkillCastEndNotify { EntityId = session.EntityId, Flag2 = 0 }.ToByteArray()));
                    hitBatch.Add(new RawPacketFrame(
                        WorldOpcodes.ZoneNpcDeathStateNotifyS2C,
                        new ZoneNpcDeathStateNotify
                        {
                            EntityId = session.EntityId,
                            Body = new ZoneNpcDeathStateBody
                            {
                                Sub4 = new ZoneNpcDeathSub4 { Flag1 = 2 },
                                Empty5 = ByteString.Empty
                            }
                        }.ToByteArray()));
                }

                outboundWriter.TryWrite(new RawPacketFrame(
                    WorldOpcodes.Lz4BatchS2C,
                    Lz4BlockCodec.EncodeBatchedFrames([.. hitBatch])));

                if (playerDied)
                {
                    break;
                }
            }

            float npcHomeDx = npc.X - npc.HomeX;
            float npcHomeDy = npc.Y - npc.HomeY;
            float npcHomeDistSq = (npcHomeDx * npcHomeDx) + (npcHomeDy * npcHomeDy);
            float aggroRadius = npc.AggroRangeCm > 0.0f ? npc.AggroRangeCm : 1200.0f;
            float aggroRadiusSq = aggroRadius * aggroRadius;
            float meleeReachCm = 180.0f + npc.CollisionRadiusCm;
            const float LeashRangeCm = 2500.0f;
            const float LeashRangeSq = LeashRangeCm * LeashRangeCm;
            bool isDamaged = npc.CurrentHp < npc.MaxHp;
            bool withinCorridorZ = MathF.Abs(dz) <= MaxCorridorDeltaZ;
            bool withinAggroRadius = distSq2D <= aggroRadiusSq && withinCorridorZ;
            bool isEngagedTarget = session.CurrentTargetEntityId == npc.EntityId ||
                                   session.PrimaryCombatNpcEntityId == npc.EntityId;

            if (npc.AiState == NpcAiState.Evade)
            {
                StepNpcReturnHome(session, npc, floorGrid, outboundWriter, now);
                continue;
            }

            if (!npc.IsAggroed || npc.AiState == NpcAiState.Idle)
            {
                bool withinLeashHysteresis = npcHomeDistSq <= (LeashRangeCm - 300.0f) * (LeashRangeCm - 300.0f);
                bool withinEngageRange = withinCorridorZ && distSq2D <= (LeashRangeCm - 300.0f) * (LeashRangeCm - 300.0f);
                // Do not proximity-aggro onto a stale encrypted AnchorX/Y after the player has walked away in Open World.
                bool suppressStaleAnchorAggro = playerWalkedAwayEncrypted && session.ZoneId != WorldPacketRouter.TutorialZoneId;
                bool allowProximityAggro = !suppressStaleAnchorAggro && withinAggroRadius && withinLeashHysteresis;
                bool allowEngagedAggro = !suppressStaleAnchorAggro && isEngagedTarget && withinLeashHysteresis && withinEngageRange && (withinAggroRadius || isDamaged);
                if (!allowProximityAggro && !allowEngagedAggro)
                {
                    if (npc.PatrolWaypoints.Count >= 2)
                    {
                        if (distSq2D <= patrolAoiRadiusSq)
                        {
                            patrolBatch ??= [];
                            StepNpcPatrol(session, npc, floorGrid, patrolBatch, now);
                        }
                    }
                    else
                    {
                        StepNpcReturnHome(session, npc, floorGrid, outboundWriter, now);
                    }

                    continue;
                }

                npc.IsAggroed = true;
                npc.AiState = NpcAiState.Aggro;
                npc.NextMoveUtc = now;
                npc.NextAttackUtc = now.AddMilliseconds(1400);

                outboundWriter.TryWrite(new RawPacketFrame(
                    WorldOpcodes.ZoneTargetSelectNotifyS2C,
                    new ZoneTargetSelectNotify
                    {
                        SourceEntityId = npc.EntityId,
                        TargetEntityId = session.EntityId,
                        Mode3 = 2,
                        OwnerEntityId = 1,
                        Mode5 = 2
                    }.ToByteArray()));
                outboundWriter.TryWrite(new RawPacketFrame(
                    WorldOpcodes.ZoneTargetRelationNotifyS2C,
                    new ZoneTargetRelationNotify
                    {
                        EntityId = npc.EntityId,
                        Flag2 = 2
                    }.ToByteArray()));
            }
            else if (npcHomeDistSq > LeashRangeSq ||
                     distSq2D > (LeashRangeCm + 300.0f) * (LeashRangeCm + 300.0f) ||
                     playerLeashedAwayEncrypted)
            {
                npc.IsAggroed = false;
                npc.AiState = NpcAiState.Evade;
                npc.PendingHitAtUtc = null;
                StepNpcReturnHome(session, npc, floorGrid, outboundWriter, now);
                continue;
            }

            if (!isEngagedTarget && distSq2D > aggroRadiusSq)
            {
                continue;
            }

            uint faceHeading = dist2D > 1.0f ? WorldPacketRouter.ComputeWireHeading(dx, dy) : npc.Heading;
            if (npc.PendingHitAtUtc is not null)
            {
                npc.AiState = NpcAiState.Attack;
                continue;
            }

            if (dist2D > meleeReachCm)
            {
                if (now < npc.BoundUntilUtc)
                {
                    continue;
                }

                npc.AiState = NpcAiState.Chase;
                if (now >= npc.NextMoveUtc)
                {
                    npc.NextMoveUtc = now.AddMilliseconds(250);
                    float moveSpeed = npc.RunSpeed > 0.0f
                        ? npc.RunSpeed
                        : (npc.MoveSpeed > 0.0f ? npc.MoveSpeed : 400.0f);
                    float step = MathF.Min(MathF.Max(0.0f, dist2D - (meleeReachCm - 30.0f)), MathF.Max(60.0f, moveSpeed * 0.25f));
                    if (dist2D > 1.0f && step > 1.0f)
                    {
                        float nextX = npc.X;
                        float nextY = npc.Y;
                        float nextZ = npc.Z;
                        bool npcOnNav = floorGrid.HasZone(session.ZoneId) &&
                            floorGrid.IsOnWalkableFloor(session.ZoneId, npc.X, npc.Y, maxDistCm: 300.0f, out _);
                        bool steppedOnNav = floorGrid.HasZone(session.ZoneId) &&
                            floorGrid.TryStepAlongWalkableFloor(
                                session.ZoneId,
                                npc.X,
                                npc.Y,
                                npc.Z,
                                refX,
                                refY,
                                step,
                                maxNodeDistCm: 280.0f,
                                out nextX,
                                out nextY,
                                out nextZ) &&
                            (((refX - nextX) * (refX - nextX)) + ((refY - nextY) * (refY - nextY))) < (dist2D - 5.0f) * (dist2D - 5.0f);
                        if (!steppedOnNav)
                        {
                            float dirX = dx / dist2D;
                            float dirY = dy / dist2D;
                            float candX = npc.X + (dirX * step);
                            float candY = npc.Y + (dirY * step);
                            if (npcOnNav)
                            {
                                // NPC is on a mapped navmesh (e.g. Boss 2 in Room 2): never allow a straight-line
                                // fallback to walk off the navmesh through cave rocks / below the map.
                                if (floorGrid.IsOnWalkableFloor(session.ZoneId, candX, candY, maxDistCm: 280.0f, out float candZ))
                                {
                                    nextX = candX;
                                    nextY = candY;
                                    nextZ = candZ;
                                }
                                else
                                {
                                    nextX = npc.X;
                                    nextY = npc.Y;
                                    nextZ = npc.Z;
                                }
                            }
                            else
                            {
                                // Unmapped region (e.g. Room 4): step directly toward target using safe floor Z.
                                nextX = candX;
                                nextY = candY;
                                nextZ = ComputeSafeNpcFloorZ(session, npc, floorGrid, nextX, nextY, refX, refY, refZ);
                            }
                        }

                        float nextHomeDx = nextX - npc.HomeX;
                        float nextHomeDy = nextY - npc.HomeY;
                        float nextHomeDist = MathF.Sqrt((nextHomeDx * nextHomeDx) + (nextHomeDy * nextHomeDy));
                        if (nextHomeDist > LeashRangeCm)
                        {
                            npc.IsAggroed = false;
                            npc.AiState = NpcAiState.Evade;
                            npc.PendingHitAtUtc = null;
                            StepNpcReturnHome(session, npc, floorGrid, outboundWriter, now);
                            continue;
                        }

                        npc.X = nextX;
                        npc.Y = nextY;
                        npc.Z = MathF.Max(nextZ, MathF.Min(npc.HomeZ, refZ) - 25.0f);
                    }
                    else
                    {
                        npc.Z = ComputeSafeNpcFloorZ(session, npc, floorGrid, npc.X, npc.Y, refX, refY, refZ);
                    }

                    npc.Heading = faceHeading;

                    outboundWriter.TryWrite(new RawPacketFrame(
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

                    float postDx = refX - npc.X;
                    float postDy = refY - npc.Y;
                    if (((postDx * postDx) + (postDy * postDy)) <= meleeReachCm * meleeReachCm)
                    {
                        npc.AiState = NpcAiState.Attack;
                        outboundWriter.TryWrite(new RawPacketFrame(
                            WorldOpcodes.ZoneEntityStopS2C,
                            new ZoneEntityStopBroadcast
                            {
                                EntityId = npc.EntityId,
                                Sequence = 1u,
                                Transform = new WorldTransform
                                {
                                    Position = new WorldVector3 { X = npc.X, Y = npc.Y, Z = npc.Z },
                                    Heading = npc.Heading
                                }
                            }.ToByteArray()));
                    }
                }

                continue;
            }

            npc.AiState = NpcAiState.Attack;
            if (npc.PendingHitAtUtc is null && now >= npc.NextAttackUtc && withinCorridorZ && dist2D <= meleeReachCm && !playerWalkedAwayEncrypted)
            {
                npc.Heading = faceHeading;
                npc.NpcCastSequence += 6;
                (uint skillHash, uint effectId, int damage, int timerA, int timerB, int hitTimeMs, int windupMs) = SelectNpcAttack(npc);

                outboundWriter.TryWrite(new RawPacketFrame(
                    WorldOpcodes.ZoneEntityCombatStateNotifyS2C,
                    new ZoneEntityCombatStateNotify
                    {
                        EntityId = npc.EntityId,
                        Sequence = npc.NpcCastSequence,
                        ActionSlot3 = 1,
                        StateHash = skillHash,
                        TimerA = timerA,
                        TimerB = timerB,
                        Transform = new WorldTransform
                        {
                            Position = new WorldVector3 { X = npc.X, Y = npc.Y, Z = npc.Z },
                            Heading = npc.Heading
                        },
                        PositionOnly = new WorldTransform
                        {
                            Position = new WorldVector3 { X = refX, Y = refY, Z = refZ }
                        },
                        OwnerOrFlag = session.EntityId,
                        ServerTime = timestamp
                    }.ToByteArray()));

                npc.PendingSkillHash = skillHash;
                npc.PendingEffectId = effectId;
                npc.PendingDamage = damage;
                npc.PendingHitTimeMs = hitTimeMs;
                npc.PendingHitAtUtc = now.AddMilliseconds(windupMs);
                // Enforce retail 110200.pcapng boss cadence (~3.1-3.6s between swings: windup 950-1150ms + recovery 2250-2500ms).
                int postSwingRecoveryMs = ResolvePostSwingRecoveryMs(skillHash);
                npc.NextAttackUtc = now.AddMilliseconds(windupMs + postSwingRecoveryMs);
            }
        }

        if (patrolBatch is { Count: > 0 })
        {
            outboundWriter.TryWrite(new RawPacketFrame(
                WorldOpcodes.Lz4BatchS2C,
                Lz4BlockCodec.EncodeBatchedFrames(patrolBatch.ToArray())));
        }
    }

    private int ResolvePostSwingRecoveryMs(uint skillHash)
    {
        if (gameDataRepository?.CachedCatalog is { Skills.Count: > 0 } catalog &&
            catalog.Skills.TryGetValue(unchecked((int)skillHash), out SkillTemplateEntity? tmpl) &&
            tmpl.CooldownMs > 0)
        {
            return Math.Clamp(tmpl.CooldownMs, 2200, 5000);
        }

        return 2500;
    }

    private static void StepNpcPatrol(
        WorldSessionState session,
        NpcRuntimeState npc,
        FloorElevationGrid floorGrid,
        List<RawPacketFrame> patrolBatch,
        DateTimeOffset now)
    {
        if (npc.PatrolWaypoints.Count < 2 || now < npc.NextMoveUtc || now < npc.PatrolPauseUntilUtc)
        {
            return;
        }

        int count = npc.PatrolWaypoints.Count;
        int targetIdx = Math.Clamp(npc.PatrolWaypointIndex, 0, count - 1);
        NpcPatrolWaypoint wp = npc.PatrolWaypoints[targetIdx];
        float dx = wp.X - npc.X;
        float dy = wp.Y - npc.Y;
        float dist2D = MathF.Sqrt((dx * dx) + (dy * dy));

        if (dist2D <= 50.0f)
        {
            // Closed loops wrap around (N-1 -> 0); open linear street/guard paths reverse cleanly (ping-pong)
            // so Kastleton NPCs never cut straight through buildings back to waypoint 0.
            NpcPatrolWaypoint first = npc.PatrolWaypoints[0];
            NpcPatrolWaypoint last = npc.PatrolWaypoints[count - 1];
            float loopDx = last.X - first.X;
            float loopDy = last.Y - first.Y;
            bool isClosedLoop = count >= 3 && ((loopDx * loopDx) + (loopDy * loopDy)) <= 400.0f * 400.0f;

            if (isClosedLoop)
            {
                npc.PatrolWaypointIndex = (targetIdx + 1) % count;
            }
            else
            {
                int dir = npc.PatrolDirection >= 0 ? 1 : -1;
                int nextIdx = targetIdx + dir;
                if (nextIdx >= count || nextIdx < 0)
                {
                    dir = -dir;
                    npc.PatrolDirection = dir;
                    nextIdx = Math.Clamp(targetIdx + dir, 0, count - 1);
                }

                npc.PatrolWaypointIndex = nextIdx;
            }

            npc.PatrolPauseUntilUtc = now.AddMilliseconds(npc.IsHostile ? 600 : 1200);
            patrolBatch.Add(new RawPacketFrame(
                WorldOpcodes.ZoneEntityStopS2C,
                new ZoneEntityStopBroadcast
                {
                    EntityId = npc.EntityId,
                    Sequence = 4u,
                    Transform = new WorldTransform
                    {
                        Position = new WorldVector3 { X = npc.X, Y = npc.Y, Z = npc.Z },
                        Heading = npc.Heading
                    }
                }.ToByteArray()));
            return;
        }

        // Verified from captures/kastleton.pcapng ([7222..7300], [7596..7714], [7668..8150]):
        // Retail patrolling NPCs emit ONLY ZoneMoveSyncBroadcast (0x12347A78) at ~500ms cadence
        // (never 0x12347A53), with ZigZag-encoded even Speed (actual_cm_s << 1), Velocity magnitude
        // |V| ~= 0.70 * actual_cm_s, and ZigZag-encoded even Heading (angle16 << 1).
        const float StepSeconds = 0.50f;
        npc.NextMoveUtc = now.AddMilliseconds(500);
        float rawSpeed = npc.WalkSpeed > 0.0f ? npc.WalkSpeed : 200.0f;
        float actualCmPerSec = npc.IsHostile
            ? Math.Clamp(rawSpeed * 0.5f, 90.0f, 180.0f)
            : Math.Clamp(rawSpeed * 0.5f, 70.0f, 110.0f);
        float step = MathF.Min(dist2D, actualCmPerSec * StepSeconds);
        float ratio = dist2D > 1.0f ? Math.Clamp(step / dist2D, 0.0f, 1.0f) : 1.0f;
        float nextX = npc.X + (dx * ratio);
        float nextY = npc.Y + (dy * ratio);
        // Smoothly interpolate Z along the verified retail patrol waypoint segment; only refine from FloorElevationGrid
        // if a same-level cell is within +-60cm so lower cave layers never pull patrolling NPCs underground.
        float interpZ = npc.Z + ((wp.Z - npc.Z) * ratio);
        float nextZ = floorGrid.TryResolveFloorZ(session.ZoneId, nextX, nextY, interpZ, maxDeltaZ: 60.0f, out float gridFloorZ)
            ? gridFloorZ
            : interpZ;
        float minPatrolZ = MathF.Min(npc.HomeZ, MathF.Min(npc.Z, wp.Z)) - 20.0f;
        float maxPatrolZ = MathF.Max(npc.HomeZ, MathF.Max(npc.Z, wp.Z)) + 40.0f;
        nextZ = Math.Clamp(nextZ, minPatrolZ, maxPatrolZ);
        uint heading = WorldPacketRouter.ComputeWireHeading(dx, dy);

        float dzStep = nextZ - npc.Z;
        npc.X = nextX;
        npc.Y = nextY;
        npc.Z = nextZ;
        npc.Heading = heading;

        float velScale = actualCmPerSec * 0.70f;
        int qVx = dist2D > 1.0f ? (int)MathF.Round((dx / dist2D) * velScale) : 0;
        int qVy = dist2D > 1.0f ? (int)MathF.Round((dy / dist2D) * velScale) : 0;
        int qVz = dist2D > 1.0f ? (int)MathF.Round((dzStep / MathF.Max(step, 1.0f)) * velScale) : 0;
        uint wireSpeed = unchecked((uint)Math.Clamp((int)MathF.Round(actualCmPerSec), 60, 200) << 1);
        patrolBatch.Add(new RawPacketFrame(
            WorldOpcodes.ZoneMoveSyncS2C,
            new ZoneMoveSyncBroadcast
            {
                EntityId = npc.EntityId,
                State = new ZoneMoveState
                {
                    Position = new WorldVector3 { X = npc.X, Y = npc.Y, Z = npc.Z },
                    Velocity = new ZoneMoveVector { X = qVx, Y = qVy, Z = qVz },
                    Heading = heading
                },
                Speed = wireSpeed,
                MoveMode = 0,
                UnknownField6 = 2
            }.ToByteArray()));
    }

    private void StepNpcReturnHome(
        WorldSessionState session,
        NpcRuntimeState npc,
        FloorElevationGrid floorGrid,
        ChannelWriter<RawPacketFrame> outboundWriter,
        DateTimeOffset now)
    {
        float hx = npc.HomeX - npc.X;
        float hy = npc.HomeY - npc.Y;
        float homeDist2D = MathF.Sqrt((hx * hx) + (hy * hy));
        if (homeDist2D <= 15.0f && MathF.Abs(npc.Z - npc.HomeZ) <= 10.0f)
        {
            if (session.ZoneId != WorldPacketRouter.TutorialZoneId && npc.AiState == NpcAiState.Evade)
            {
                npc.CurrentHp = npc.MaxHp;
            }

            npc.AiState = NpcAiState.Idle;
            return;
        }

        if (now < npc.NextMoveUtc)
        {
            return;
        }

        npc.NextMoveUtc = now.AddMilliseconds(250);
        if (homeDist2D <= 90.0f)
        {
            if (session.ZoneId != WorldPacketRouter.TutorialZoneId && npc.AiState == NpcAiState.Evade)
            {
                npc.CurrentHp = npc.MaxHp;
            }

            npc.X = npc.HomeX;
            npc.Y = npc.HomeY;
            npc.Z = npc.HomeZ;
            npc.Heading = npc.HomeHeading;
            npc.AiState = NpcAiState.Idle;
            outboundWriter.TryWrite(new RawPacketFrame(
                WorldOpcodes.ZoneEntityStopS2C,
                new ZoneEntityStopBroadcast
                {
                    EntityId = npc.EntityId,
                    Sequence = 5,
                    Transform = new WorldTransform
                    {
                        Position = new WorldVector3 { X = npc.X, Y = npc.Y, Z = npc.Z },
                        Heading = npc.Heading
                    }
                }.ToByteArray()));
            return;
        }

        float step = MathF.Min(homeDist2D, MathF.Max(80.0f, npc.MoveSpeed * 0.30f));
        float nextX = npc.X + ((hx / homeDist2D) * step);
        float nextY = npc.Y + ((hy / homeDist2D) * step);
        npc.X = nextX;
        npc.Y = nextY;
        npc.Z = ComputeSafeNpcFloorZ(session, npc, floorGrid, nextX, nextY, npc.HomeX, npc.HomeY, npc.HomeZ);
        npc.Heading = WorldPacketRouter.ComputeWireHeading(hx, hy);

        outboundWriter.TryWrite(new RawPacketFrame(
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
    }

    private float ComputeSafeNpcFloorZ(
        WorldSessionState session,
        NpcRuntimeState npc,
        FloorElevationGrid floorGrid,
        float nextX,
        float nextY,
        float refX,
        float refY,
        float refZ)
    {
        float floorLowerBound = MathF.Min(npc.HomeZ, refZ) - 30.0f;
        float floorUpperBound = MathF.Max(npc.HomeZ, refZ) + 120.0f;
        if (floorGrid.TryResolveFloorZ(session.ZoneId, nextX, nextY, npc.Z, maxDeltaZ: 180.0f, out float gridFloorZ))
        {
            float clampedGrid = Math.Clamp(gridFloorZ, floorLowerBound, floorUpperBound);
            return npc.Z + Math.Clamp(clampedGrid - npc.Z, -35.0f, 35.0f);
        }

        float terrainFloorZ = EstimateLocalFloorZ(session, nextX, nextY, npc.HomeZ);
        float playerFloorZ = session.HasPlaintextPosition
            ? refZ
            : EstimateLocalFloorZ(session, refX, refY, npc.HomeZ);

        float totalDx = refX - npc.HomeX;
        float totalDy = refY - npc.HomeY;
        float totalDist = MathF.Sqrt((totalDx * totalDx) + (totalDy * totalDy));
        float stepDx = nextX - npc.HomeX;
        float stepDy = nextY - npc.HomeY;
        float stepDist = MathF.Sqrt((stepDx * stepDx) + (stepDy * stepDy));
        float progress = totalDist > 10.0f ? Math.Clamp(stepDist / totalDist, 0.0f, 1.0f) : 0.0f;

        float blendedZ = npc.HomeZ + ((playerFloorZ - npc.HomeZ) * progress);
        float desiredZ = (terrainFloorZ * 0.55f) + (blendedZ * 0.45f);
        float deltaZ = Math.Clamp(desiredZ - npc.Z, -45.0f, 45.0f);
        float smoothedZ = npc.Z + deltaZ;

        float minFloorZ = MathF.Min(npc.HomeZ, MathF.Min(terrainFloorZ, playerFloorZ)) - 50.0f;
        float maxCeilingZ = MathF.Max(npc.HomeZ, MathF.Max(terrainFloorZ, playerFloorZ)) + 80.0f;
        return Math.Clamp(smoothedZ, minFloorZ, maxCeilingZ);
    }

    private float EstimateLocalFloorZ(WorldSessionState session, float x, float y, float fallbackZ)
    {
        double weightedSum = 0.0;
        double weightTotal = 0.0;

        if (gameDataRepository?.CachedCatalog is { StaticNpcSpawns.Count: > 0 } catalog)
        {
            foreach (StaticNpcSpawnEntity sp in catalog.StaticNpcSpawns)
            {
                if (sp.ZoneId != (int)session.ZoneId)
                {
                    continue;
                }

                float dx = sp.PosX - x;
                float dy = sp.PosY - y;
                float distSq = (dx * dx) + (dy * dy);
                if (distSq > 2500.0f * 2500.0f)
                {
                    continue;
                }

                double w = 1.0 / (distSq + 10_000.0);
                weightedSum += sp.PosZ * w;
                weightTotal += w;
            }
        }

        if (weightTotal <= 0.0)
        {
            foreach (NpcRuntimeState spawned in session.SpawnedNpcs.Values)
            {
                float dx = spawned.HomeX - x;
                float dy = spawned.HomeY - y;
                float distSq = (dx * dx) + (dy * dy);
                if (distSq > 2500.0f * 2500.0f)
                {
                    continue;
                }

                double w = 1.0 / (distSq + 10_000.0);
                weightedSum += spawned.HomeZ * w;
                weightTotal += w;
            }
        }

        return weightTotal > 0.0 ? (float)(weightedSum / weightTotal) : fallbackZ;
    }

    private static (uint SkillHash, uint EffectId, int Damage, int TimerA, int TimerB, int HitTimeMs, int WindupMs) SelectNpcAttack(NpcRuntimeState npc) =>
        npc.NpcTemplateId switch
        {
            // Verified 110200.pcapng [225]/[239]/[246]/[262]/[287]: Boss 1 TimerA=5140/6340, TimerB=4000 (~3.15s swing cadence)
            2020018 => (npc.NpcCastSequence % 4 == 0)
                ? (1895214766u, 1894885580u, 64, 5140, 4000, 1800, 950)
                : (1895278796u, 1894885580u, 74, 6340, 4000, 1800, 1050),
            // Verified 110200.pcapng [558]/[568]/[599]/[644]/[713]: Boss 2 TimerA=6340/7400, TimerB=4000 (~3.4s cadence, 1.15s fury windup)
            2020020 => (npc.NpcCastSequence % 4 == 0)
                ? (1909207624u, 1909076552u, 96, 7400, 4000, 1800, 1150)
                : (1895278796u, 1894885580u, 112, 6340, 4000, 1800, 1050),
            // Verified 110200.pcapng [856]/[880]/[890]: Mob 3 TimerA=3600/6000, TimerB=4000
            20060008 => (npc.NpcCastSequence % 6 == 0)
                ? (1898227510u, 1897965366u, 92, 6000, 4000, 2000, 1000)
                : (1896126352u, 1894887656u, 78, 3600, 4000, 1800, 900),
            // Verified 110200.pcapng [1068]/[1081]/[1089]/[1122]: Boss 4 TimerA=5940, TimerB=4000 (~3.0s swing cadence)
            _ => (npc.NpcCastSequence % 6 == 0)
                ? (1898227510u, 1897965366u, 92, 6000, 4000, 2000, 1000)
                : (1895280872u, 1894887656u, 78, 5940, 4000, 2000, 1000)
        };
}
