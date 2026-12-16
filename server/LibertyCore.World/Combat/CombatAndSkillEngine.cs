using System.Threading.Channels;
using Google.Protobuf;
using LibertyCore.Shared.Packets;
using LibertyCore.Shared.Persistence;
using LibertyCore.Shared.Protocol;
using LibertyCore.World.Combat;
using LibertyCore.World.Networking;
using Microsoft.Extensions.Logging;

namespace LibertyCore.World.Handlers;

/// <summary>
/// Modular combat &amp; skill impact engine: resolves delayed hit-frame impacts (0x1234446E / 0x12344A7F),
/// smooth montage lifecycle completion (0x12344A7C / 0x1234443B / 0x1234444A with Flag2=0),
/// and delegates tutorial boss HP-threshold interruption &amp; kill progression to <see cref="TutorialDirector"/>.
/// </summary>
public sealed class CombatAndSkillEngine(
    ILogger<CombatAndSkillEngine> logger,
    TutorialDirector tutorialDirector,
    IGameDataRepository? gameDataRepository = null)
{
    /// <summary>
    /// Verified from captures/tcp_10000-11000-11003_live_20261205_231357.pcapng ([755->840] +8301ms,
    /// [764->845] +8323ms, [772->846] +8282ms, [919] +8240ms): retail keeps a slain monster's actor
    /// alive for ~8.3s after 0x12346F6D before sending 0x12346F7B (ZoneEntityDespawnNotifyS2C) so UE4
    /// can play the full death animation, ragdoll collapse, and dissolve VFX.
    /// </summary>
    public static readonly TimeSpan RetailCorpseDespawnDelay = TimeSpan.FromMilliseconds(8300);

    public void StepPendingPlayerHits(
        WorldSessionState session,
        ChannelWriter<RawPacketFrame> outboundWriter,
        DateTimeOffset now)
    {
        StepPendingCorpseDespawns(session, outboundWriter, now);

        for (int i = 0; i < session.PendingPlayerHits.Count; i++)
        {
            PendingPlayerSkillImpact impact = session.PendingPlayerHits[i];
            if (!impact.IsDotTick && !impact.ExecSyncSent && now >= impact.ExecSyncDueAtUtc)
            {
                impact.ExecSyncSent = true;
                if (session.SpawnedNpcs.TryGetValue(impact.TargetEntityId, out NpcRuntimeState? syncNpc) && syncNpc.CurrentHp > 0)
                {
                    outboundWriter.TryWrite(new RawPacketFrame(
                        WorldOpcodes.ZoneSkillExecSyncNotifyS2C,
                        new ZoneSkillExecSyncNotify
                        {
                            EntityId = session.EntityId,
                            Sequence = impact.CastSequence,
                            SkillHash = impact.SkillHash,
                            Target = new ZoneSkillExecTarget
                            {
                                CasterEntityId = session.EntityId,
                                TargetEntityId = syncNpc.EntityId
                            },
                            TimerMs = Math.Clamp(impact.HitTimeMs + 320, 540, 1200)
                        }.ToByteArray()));
                }
            }

            if (now < impact.DueAtUtc)
            {
                continue;
            }

            session.PendingPlayerHits.RemoveAt(i--);

            if (!session.SpawnedNpcs.TryGetValue(impact.TargetEntityId, out NpcRuntimeState? targetNpc) || targetNpc.CurrentHp <= 0)
            {
                continue;
            }

            if (!targetNpc.IsAggroed)
            {
                targetNpc.IsAggroed = true;
                targetNpc.NextMoveUtc = now;
                targetNpc.NextAttackUtc = now.AddMilliseconds(1400);
                outboundWriter.TryWrite(new RawPacketFrame(
                    WorldOpcodes.ZoneTargetSelectNotifyS2C,
                    new ZoneTargetSelectNotify
                    {
                        SourceEntityId = targetNpc.EntityId,
                        TargetEntityId = session.EntityId,
                        Mode3 = 2,
                        OwnerEntityId = 1,
                        Mode5 = 2
                    }.ToByteArray()));
                outboundWriter.TryWrite(new RawPacketFrame(
                    WorldOpcodes.ZoneTargetRelationNotifyS2C,
                    new ZoneTargetRelationNotify
                    {
                        EntityId = targetNpc.EntityId,
                        Flag2 = 2
                    }.ToByteArray()));
            }

            bool isTutorialBoss = TutorialDirector.IsTutorialBoss(session, targetNpc);
            int bossHpFloor = isTutorialBoss ? (TutorialDirector.GetBossHpFloor(targetNpc) & ~1) : 0;
            // Verified 110200.pcapng [50]/[53]/[57]: 0x12344A7F RawDamage/AppliedDamage/RemainingHp use protobuf sint32
            // zigzag encoding on the wire (even = positive, odd = negative). Round damage to an even integer so UE4
            // never displays negative damage numbers and RemainingHp stays even.
            int rawDamage = impact.IsEvaded ? 0 : ((Math.Max(0, impact.RawDamage) + 1) & ~1);
            int appliedDamage = isTutorialBoss
                ? Math.Min(rawDamage, Math.Max(0, targetNpc.CurrentHp - bossHpFloor))
                : Math.Min(rawDamage, targetNpc.CurrentHp);
            appliedDamage &= ~1;
            if (appliedDamage == 0 && rawDamage > 0 && targetNpc.CurrentHp > bossHpFloor)
            {
                appliedDamage = Math.Min(2, targetNpc.CurrentHp - bossHpFloor);
            }

            targetNpc.CurrentHp = Math.Max(bossHpFloor, targetNpc.CurrentHp - appliedDamage);
            int wireRemainingHp = targetNpc.CurrentHp & ~1;
            bool bossThresholdReached = isTutorialBoss && targetNpc.CurrentHp <= bossHpFloor && session.TutorialStage < 4;
            bool killedTarget = !isTutorialBoss && targetNpc.CurrentHp <= 0;

            SkillDefinition? landedDef = SkillDefinitionRegistry.Default.TryGet(impact.SkillHash);
            if (!killedTarget && !impact.IsEvaded && !impact.IsDotTick && landedDef is { Effects.Count: > 0 } hitDef)
            {
                SkillEffectProcessor.ApplyTargetHitEffects(targetNpc, hitDef.Effects, now);
            }

            if (!killedTarget && !impact.IsEvaded && !impact.IsDotTick)
            {
                // Catalog-driven hit effects (TLEffectProperty.Abnormal -> abnormals.json ModifyGroup/flags).
                SkillEffectProcessor.ApplyCatalogHitEffects(targetNpc, gameDataRepository, impact.SkillHash, 0u, now);

                // Periodic damage from Continuous_Damage descriptors: schedule one tick per second for the spec duration.
                if (landedDef is { Effects.Count: > 0 } dotDef &&
                    dotDef.Effects.Any(e => e.Kind == SkillEffectKind.DamageOverTime && e.DurationMs > 0))
                {
                    ScheduleDotTicks(session, impact, targetNpc.EntityId, dotDef, now);
                }
            }

            var hitEffect = new ZoneSkillHitEffectNotify
            {
                EffectId = impact.EffectId,
                TargetEntityId = targetNpc.EntityId,
                AttackerEntityId = session.EntityId,
                CastSequence = impact.CastSequence,
                RawDamage = new ZoneStatIntValue { Value = rawDamage },
                HitCount = impact.HitCount > 0 ? impact.HitCount : 1,
                AppliedDamage = new ZoneStatIntValue { Value = appliedDamage },
                RemainingHp = new ZoneStatIntValue { Value = wireRemainingHp },
                ReactionFlags = impact.IsEvaded ? 0 : impact.ReactionFlags,
                SkillHash = impact.SkillHash,
                TargetTransform = new WorldTransform
                {
                    Position = new WorldVector3 { X = targetNpc.X, Y = targetNpc.Y, Z = targetNpc.Z },
                    Heading = targetNpc.Heading
                },
                HitTimeMs = impact.HitTimeMs,
                Flag21 = impact.IsEvaded ? 0 : impact.Flag21
            };
            logger.LogDebug(
                "[SkillTiming] HitFrame Skill=0x{SkillHash:X8} Target={TargetEntityId} HitTimeMs={HitTimeMs} AppliedDamage={AppliedDamage} Crit={Crit} Heavy={Heavy} Evaded={Evaded} RemainingHp={RemainingHp}",
                impact.SkillHash,
                targetNpc.EntityId,
                impact.HitTimeMs,
                appliedDamage,
                impact.IsCritical,
                impact.IsHeavyAttack,
                impact.IsEvaded,
                targetNpc.CurrentHp);
            if (!impact.IsEvaded && !impact.IsDotTick && (impact.IsCritical || impact.IsHeavyAttack || rawDamage >= 300))
            {
                hitEffect.IsCritical = 1;
            }

            List<RawPacketFrame> impactBatch = [];
            // Keep all 3 Valiant Brawl hits under Hit 1's single 0x12344474 montage (like Strafing's 4 hits) so a
            // mid-combo killing blow never orphans a secondary 0x12344474 root-motion montage and locks WASD.

            if (impact.IsFinalHitOfCast && !impact.ExecSyncSent)
            {
                impact.ExecSyncSent = true;
                impactBatch.Add(new RawPacketFrame(
                    WorldOpcodes.ZoneSkillExecSyncNotifyS2C,
                    new ZoneSkillExecSyncNotify
                    {
                        EntityId = session.EntityId,
                        Sequence = impact.CastSequence,
                        SkillHash = impact.SkillHash,
                        Target = new ZoneSkillExecTarget
                        {
                            CasterEntityId = session.EntityId,
                            TargetEntityId = targetNpc.EntityId
                        },
                        TimerMs = Math.Clamp(impact.HitTimeMs + 320, 540, 1200)
                    }.ToByteArray()));
            }

            impactBatch.Add(new RawPacketFrame(WorldOpcodes.ZoneSkillHitEffectNotifyS2C, hitEffect.ToByteArray()));

            if (!impact.IsDotTick && (impact.IsFinalHitOfCast || killedTarget))
            {
                impactBatch.Add(new RawPacketFrame(
                    WorldOpcodes.ZoneSkillCooldownNotifyS2C,
                    new ZoneSkillCooldownNotify
                    {
                        TargetEntityId = session.EntityId,
                        TriggerHash = impact.SkillHash,
                        ActionSlot3 = impact.ActionSlot3,
                        UnknownField5 = 804,
                        UnknownField7 = impact.CastSequence,
                        CasterEntityId = targetNpc.EntityId,
                        UnknownField12 = 2
                    }.ToByteArray()));
            }

            // Flush hit-frame damage, exec sync, and actor reaction atomically in one LZ4 batch with zero extra tick delay.
            outboundWriter.TryWrite(new RawPacketFrame(
                WorldOpcodes.Lz4BatchS2C,
                Lz4BlockCodec.EncodeBatchedFrames([.. impactBatch])));

            if (killedTarget)
            {
                targetNpc.HasDiedOnce = true;
                targetNpc.PendingHitAtUtc = null;
                targetNpc.IsAggroed = false;
                session.SpawnedNpcs.Remove(targetNpc.EntityId);

                bool isTutorialZone = session.ZoneId == WorldPacketRouter.TutorialZoneId;
                if (!isTutorialZone)
                {
                    targetNpc.RespawnAtUtc = now.AddSeconds(35);
                    session.RespawningNpcs.Add(targetNpc);

                    LootTemplateRecord? lootEntry = ResolveLootEntry(targetNpc.NpcTemplateId);
                    if (lootEntry is not null)
                    {
                        ItemTemplateEntity? itemTemplate = ResolveLootItemTemplate(lootEntry);
                        if (itemTemplate is not null)
                        {
                            int qty = Math.Max(1, lootEntry.MinQuantity);
                            CharacterInventoryEntity granted = session.GrantInventoryItem(itemTemplate.ItemId, qty);
                            logger.LogInformation(
                                "CombatAndSkillEngine: Granted loot ItemId={ItemId} ({NameKey}) x{Qty} in BagSlot={Slot} from LootId={LootId} (NPC Template={Template}) on session {SessionId}.",
                                itemTemplate.ItemId,
                                itemTemplate.NameKey,
                                qty,
                                granted.BagSlot,
                                lootEntry.LootId,
                                targetNpc.NpcTemplateId,
                                session.SessionId);
                        }
                        else
                        {
                            logger.LogInformation(
                                "CombatAndSkillEngine: Resolved loot table entry LootId={LootId} ({NameKey}, Item={ItemKey}, Qty={Min}-{Max}, Rate={Rate:0.##}) for non-tutorial NPC Template={Template} on session {SessionId}.",
                                lootEntry.LootId,
                                lootEntry.NameKey,
                                lootEntry.ItemKey,
                                lootEntry.MinQuantity,
                                lootEntry.MaxQuantity,
                                lootEntry.DropRate,
                                targetNpc.NpcTemplateId,
                                session.SessionId);
                        }
                    }

                    long expGain = Math.Max(150L, targetNpc.Level * 120L);
                    int prevLevel = session.Level;
                    int levelsGained = LibertyCore.World.OpenWorld.OpenWorldRpgService.ApplyExperienceAndLevelUp(
                        session,
                        gameDataRepository,
                        expGain,
                        outboundWriter);
                    if (levelsGained > 0)
                    {
                        logger.LogInformation(
                            "CombatAndSkillEngine: {Char} leveled up {Prev} -> {New} (Exp={Exp}, MaxHp={MaxHp}, MaxMp={MaxMp}) in Zone={ZoneId} on session {SessionId}.",
                            session.CharacterName,
                            prevLevel,
                            session.Level,
                            session.Experience,
                            session.MaxHp,
                            session.MaxMp,
                            session.ZoneId,
                            session.SessionId);
                    }

                    LibertyCore.World.OpenWorld.OpenWorldRpgService.AdvanceActiveQuestsOnOpenWorldKill(
                        session,
                        gameDataRepository,
                        outboundWriter);
                }
                else
                {
                    targetNpc.RespawnAtUtc = null;
                }

                if (session.CurrentTargetEntityId == targetNpc.EntityId)
                {
                    session.CurrentTargetEntityId = 0;
                }

                if (session.PrimaryCombatNpcEntityId == targetNpc.EntityId)
                {
                    float refX = session.HasPlaintextPosition ? session.X : session.AnchorX;
                    float refY = session.HasPlaintextPosition ? session.Y : session.AnchorY;
                    session.PrimaryCombatNpcEntityId = session.SpawnedNpcs.Values
                        .Where(n => n.CurrentHp > 0 && n.IsHostile && !n.HasDiedOnce &&
                                    (((n.X - refX) * (n.X - refX)) + ((n.Y - refY) * (n.Y - refY))) <= 1200.0f * 1200.0f)
                        .OrderBy(n => ((n.X - refX) * (n.X - refX)) + ((n.Y - refY) * (n.Y - refY)))
                        .FirstOrDefault()?.EntityId ?? 0UL;
                }

                outboundWriter.TryWrite(new RawPacketFrame(
                    WorldOpcodes.ZoneNpcDeathStateNotifyS2C,
                    new ZoneNpcDeathStateNotify
                    {
                        EntityId = targetNpc.EntityId,
                        Body = new ZoneNpcDeathStateBody
                        {
                            Sub4 = new ZoneNpcDeathSub4 { Flag1 = 2 },
                            Empty5 = ByteString.Empty
                        }
                    }.ToByteArray()));
                outboundWriter.TryWrite(new RawPacketFrame(
                    WorldOpcodes.ZoneEntityRemoveNotifyS2C,
                    new ZoneEntityRemoveNotify { EntityId = targetNpc.EntityId }.ToByteArray()));
                // Retail 231357.pcapng [271]: immediately remove combat-engagement actor state 1896908552u (seq=26)
                // bound to the slain target so UE4 never stays locked in post-kill combat/movement state.
                outboundWriter.TryWrite(new RawPacketFrame(
                    WorldOpcodes.ZoneActorStateRemoveNotifyS2C,
                    new ZoneActorStateRemoveNotify
                    {
                        StateHash = 1896908552u,
                        EntityId = session.EntityId,
                        SlotType = (uint)impact.CastSequence,
                        TargetEntityId = targetNpc.EntityId,
                        Sequence = 26,
                        Flag6 = 1
                    }.ToByteArray()));
                // Retail 231357.pcapng [757]/[921]: clear the slain monster's active hostile combat state (1905467286u)
                // while deferring 0x12346F7B (ZoneEntityDespawnNotifyS2C) by ~8.3s so UE4 plays the full death
                // animation, ragdoll fall, and dissolve death effect instead of popping the actor out on frame 0.
                outboundWriter.TryWrite(new RawPacketFrame(
                    WorldOpcodes.ZoneActorStateRemoveNotifyS2C,
                    new ZoneActorStateRemoveNotify
                    {
                        StateHash = 1905467286u,
                        EntityId = targetNpc.EntityId,
                        SlotType = 12u,
                        TargetEntityId = targetNpc.EntityId,
                        Sequence = 16,
                        Flag6 = 1
                    }.ToByteArray()));
                outboundWriter.TryWrite(new RawPacketFrame(
                    WorldOpcodes.ZoneNpcKillCreditNotifyS2C,
                    new ZoneNpcKillCreditNotify
                    {
                        TargetEntityId = targetNpc.EntityId,
                        KillerEntityId = session.EntityId,
                        CastSequence = impact.CastSequence,
                        EffectId = impact.EffectId
                    }.ToByteArray()));
                session.PendingCorpseDespawns.Add((targetNpc.EntityId, now + RetailCorpseDespawnDelay));

                // Immediately clear active cast montage (1881241310), dead target's remaining hits, action lock, and input lock
                // matching retail 231357.pcapng [290..293] (0x1234443B + 0x1234444A -> 0x12346F2E) so WASD unlocks immediately on kill,
                // while preserving in-flight cleave/multi-hit rows on surviving nearby targets. A damage-over-time tick
                // killing the target must never end or unlock a different cast the player started in the meantime.
                session.PendingPlayerHits.RemoveAll(h => h.TargetEntityId == targetNpc.EntityId);
                if (!impact.IsDotTick)
                {
                    session.CurrentTargetEntityId = 0;
                    session.AutoAttackEngaged = false;
                    EmitCastCompletePackets(
                        session,
                        outboundWriter,
                        impact.SkillHash,
                        EquipmentAndWeaponHandler.ResolveActivePrimeSkillId(session, gameDataRepository));

                    outboundWriter.TryWrite(new RawPacketFrame(
                        WorldOpcodes.ZoneTargetSelectNotifyS2C,
                        new ZoneTargetSelectNotify
                        {
                            SourceEntityId = session.EntityId,
                            TargetEntityId = 1UL,
                            Mode3 = 2,
                            OwnerEntityId = 1UL
                        }.ToByteArray()));
                }

                if (session.ZoneId == WorldPacketRouter.TutorialZoneId)
                {
                    tutorialDirector.AdvanceOnNpcDefeated(session, targetNpc, now, outboundWriter);
                }

                logger.LogInformation(
                    "CombatAndSkillEngine: SkillHit defeated Target={Target} (Template={Template}, Seq={Seq}, Skill=0x{Skill:X8}) on session {SessionId}.",
                    targetNpc.EntityId,
                    targetNpc.NpcTemplateId,
                    impact.CastSequence,
                    impact.SkillHash,
                    session.SessionId);
            }

            if (bossThresholdReached)
            {
                EmitCastCompletePackets(
                    session,
                    outboundWriter,
                    extraAutoBaseId: EquipmentAndWeaponHandler.ResolveActivePrimeSkillId(session, gameDataRepository));
                tutorialDirector.TriggerBossThresholdCutscene(session, targetNpc, now, outboundWriter);
                break;
            }
        }

        if (session.PendingCastEndAtUtc is { } endAt &&
            now >= endAt &&
            !session.HasPendingDirectHits)
        {
            EmitCastCompletePackets(
                session,
                outboundWriter,
                extraAutoBaseId: EquipmentAndWeaponHandler.ResolveActivePrimeSkillId(session, gameDataRepository));
        }
    }

    public static void StepPendingCorpseDespawns(
        WorldSessionState session,
        ChannelWriter<RawPacketFrame> outboundWriter,
        DateTimeOffset now)
    {
        if (session.PendingCorpseDespawns.Count == 0)
        {
            return;
        }

        for (int i = session.PendingCorpseDespawns.Count - 1; i >= 0; i--)
        {
            (ulong entityId, DateTimeOffset despawnAtUtc) = session.PendingCorpseDespawns[i];
            if (now < despawnAtUtc)
            {
                continue;
            }

            session.PendingCorpseDespawns.RemoveAt(i);
            outboundWriter.TryWrite(new RawPacketFrame(
                WorldOpcodes.ZoneEntityDespawnNotifyS2C,
                new ZoneEntityDespawnNotify
                {
                    EntityId = entityId,
                    Reason2 = 1,
                    Reason3 = 1
                }.ToByteArray()));
        }
    }

    /// <summary>
    /// Schedules periodic damage ticks for skills whose catalog descriptors include <c>Continuous_Damage</c>
    /// (e.g. Staff Frost Smokescreen DOTs). One tick per second for the longest DoT duration; damage uses the
    /// descriptor potency (potency * 100) and the DoT descriptor uid * 2 as effect id. TODO: verify tick damage
    /// scaling and effect id against a retail DoT capture.
    /// </summary>
    private void ScheduleDotTicks(
        WorldSessionState session,
        PendingPlayerSkillImpact sourceImpact,
        ulong targetEntityId,
        SkillDefinition dotDef,
        DateTimeOffset now)
    {
        SkillEffectSpec? dot = dotDef.Effects
            .Where(e => e.Kind == SkillEffectKind.DamageOverTime && e.DurationMs > 0)
            .OrderByDescending(e => e.DurationMs)
            .FirstOrDefault();
        if (dot is null)
        {
            return;
        }

        uint dotEffectId = ResolveDotEffectId(sourceImpact.SkillHash, sourceImpact.EffectId);
        int tickCount = Math.Clamp(dot.DurationMs / 1000, 1, 8);
        int tickDamage = Math.Max(20, dot.Magnitude);

        // Refresh rather than stack: drop older pending ticks of the same skill on the same target.
        session.PendingPlayerHits.RemoveAll(h => h.IsDotTick && h.TargetEntityId == targetEntityId && h.SkillHash == sourceImpact.SkillHash);
        for (int tick = 1; tick <= tickCount; tick++)
        {
            DateTimeOffset due = now.AddMilliseconds(tick * 1000);
            session.PendingPlayerHits.Add(new PendingPlayerSkillImpact
            {
                ExecSyncDueAtUtc = due,
                ExecSyncSent = true,
                DueAtUtc = due,
                TargetEntityId = targetEntityId,
                CastSequence = sourceImpact.CastSequence,
                ActionSlot3 = sourceImpact.ActionSlot3,
                SkillHash = sourceImpact.SkillHash,
                EffectId = dotEffectId,
                RawDamage = tickDamage,
                HitCount = 1,
                Flag21 = 1,
                HitTimeMs = 0,
                ReactionFlags = 0,
                CooldownFeatureId = 0,
                IsFinalHitOfCast = false,
                IsDotTick = true
            });
        }

        session.PendingPlayerHits.Sort((a, b) => a.DueAtUtc.CompareTo(b.DueAtUtc));
    }

    private uint ResolveDotEffectId(uint skillHash, uint fallbackEffectId)
    {
        WorldTemplateCatalog? catalog = gameDataRepository?.CachedCatalog;
        if (catalog is not null &&
            SkillCatalogResolver.TryResolveEffect(catalog, skillHash, 0u, out SkillEffectEntity? effect) &&
            effect?.Effects is { Count: > 0 } descriptors)
        {
            SkillEffectDescriptor? dotDescriptor = descriptors.FirstOrDefault(d => d.IsContinuousDamage && d.Uid > 0);
            if (dotDescriptor is not null)
            {
                return unchecked((uint)dotDescriptor.Uid * 2u);
            }
        }

        return fallbackEffectId;
    }

    private LootTemplateRecord? ResolveLootEntry(int npcTemplateId)
    {
        if (gameDataRepository is null || gameDataRepository.Loot.Count == 0)
        {
            return null;
        }

        if (gameDataRepository.Loot.TryGetValue(npcTemplateId, out LootTemplateRecord? direct))
        {
            return direct;
        }

        if (gameDataRepository.CachedCatalog?.Npcs.TryGetValue(npcTemplateId, out NpcTemplateEntity? npc) == true &&
            !string.IsNullOrWhiteSpace(npc.NameKey))
        {
            foreach (LootTemplateRecord entry in gameDataRepository.Loot.Values)
            {
                if (entry.NameKey.Contains(npc.NameKey, StringComparison.OrdinalIgnoreCase))
                {
                    return entry;
                }
            }
        }

        return null;
    }

    private ItemTemplateEntity? ResolveLootItemTemplate(LootTemplateRecord lootEntry)
    {
        IReadOnlyDictionary<int, ItemTemplateEntity>? items = gameDataRepository?.CachedCatalog?.Items;
        if (items is null || items.Count == 0)
        {
            return null;
        }

        string lookupKey = !string.IsNullOrWhiteSpace(lootEntry.ItemKey)
            ? lootEntry.ItemKey
            : lootEntry.NameKey;
        if (string.IsNullOrWhiteSpace(lookupKey))
        {
            return null;
        }

        foreach (ItemTemplateEntity item in items.Values)
        {
            if (string.Equals(item.NameKey, lookupKey, StringComparison.OrdinalIgnoreCase))
            {
                return item;
            }
        }

        return null;
    }

    public static void EmitCastCompletePackets(
        WorldSessionState session,
        ChannelWriter<RawPacketFrame> outboundWriter,
        uint extraEndingSkillHash = 0u,
        uint extraAutoBaseId = 0u)
    {
        uint activeAutoBaseId = session.ActiveWeaponSlot == 1
            ? EquipmentAndWeaponHandler.SecondaryAutoBaseId
            : EquipmentAndWeaponHandler.GreatswordAutoBaseId;
        session.PendingCastEndAtUtc = null;
        session.ActionLockUntilUtc = DateTimeOffset.MinValue;
        session.InCombatStance = false;

        if (session.ActiveCastMontageSeq > 0)
        {
            int montageSeq = session.ActiveCastMontageSeq;
            uint montageSlotType = session.ActiveCastMontageSlotType > 0 ? session.ActiveCastMontageSlotType : 44u;
            session.ActiveCastMontageSeq = 0;
            session.ActiveCastMontageSlotType = 0;
            outboundWriter.TryWrite(new RawPacketFrame(
                WorldOpcodes.ZoneActorStateRemoveNotifyS2C,
                new ZoneActorStateRemoveNotify
                {
                    StateHash = 1881241310u,
                    EntityId = session.EntityId,
                    SlotType = montageSlotType,
                    TargetEntityId = session.EntityId,
                    Sequence = montageSeq,
                    Flag6 = 1
                }.ToByteArray()));
        }

        // Verified 231357.pcapng [350..351], [897..898], [1155..1156] & 134548.log (+106696ms):
        // Emit 0x1234443B (Flag2=0) for every distinct active variant, multi-hit sub-stage (e.g. Valiant Brawl Hit 2/3),
        // parent hotbar skill ID (e.g. 1897769536u), and active auto-attack base ID so UE4 never remains stuck in
        // root-motion WASD lock or "Skill pending" after a multi-hit killing blow.
        uint activeSkillHash = session.ActiveCastSkillHash;
        uint activeParentSkillId = session.ActiveCastParentSkillId;
        session.ActiveCastSkillHash = 0;
        session.ActiveCastParentSkillId = 0;

        HashSet<uint> hashesToEnd = [];
        foreach (uint trackedHash in session.ActiveCastSkillHashes)
        {
            if (trackedHash != 0u) hashesToEnd.Add(trackedHash);
        }
        session.ActiveCastSkillHashes.Clear();
        if (activeSkillHash != 0u) hashesToEnd.Add(activeSkillHash);
        if (extraEndingSkillHash != 0u) hashesToEnd.Add(extraEndingSkillHash);
        if (activeParentSkillId != 0u) hashesToEnd.Add(activeParentSkillId);
        if (extraAutoBaseId != 0u) hashesToEnd.Add(extraAutoBaseId);
        hashesToEnd.Add(activeAutoBaseId);

        foreach (uint hash in hashesToEnd)
        {
            outboundWriter.TryWrite(new RawPacketFrame(
                WorldOpcodes.ZoneSkillInstanceEndNotifyS2C,
                new ZoneSkillInstanceEndNotify { InstanceHash = hash, Flag2 = 0 }.ToByteArray()));
        }

        outboundWriter.TryWrite(new RawPacketFrame(
            WorldOpcodes.ZoneSkillCastEndNotifyS2C,
            new ZoneSkillCastEndNotify { EntityId = session.EntityId, Flag2 = 0 }.ToByteArray()));
        outboundWriter.TryWrite(new RawPacketFrame(
            WorldOpcodes.ZoneInputControlNotifyS2C,
            new ZoneInputControlNotify { UnknownField2 = 1 }.ToByteArray()));
    }
}
