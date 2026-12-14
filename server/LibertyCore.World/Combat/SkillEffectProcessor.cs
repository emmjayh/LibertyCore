using LibertyCore.Shared.Persistence;
using LibertyCore.World.Networking;

namespace LibertyCore.World.Combat;

/// <summary>
/// Applies structured non-damage <see cref="SkillEffectSpec"/> effects (Stun, Bind, Slow, Silence, Fear,
/// DefenseGuard, HpHeal, MpRestore, buffs) onto NPC targets or the player session, plus catalog-driven
/// effects resolved from embedded <c>skill_effects.json</c> descriptors and <c>abnormals.json</c> templates.
/// </summary>
public static class SkillEffectProcessor
{
    public const int DefaultCrowdControlDurationMs = 2000;
    public const int DefaultBuffDurationMs = 6000;
    public const int DefaultDotDurationMs = 4000;

    public static void ApplyCastEffects(
        WorldSessionState session,
        IReadOnlyList<SkillEffectSpec> effects,
        DateTimeOffset now)
    {
        for (int i = 0; i < effects.Count; i++)
        {
            SkillEffectSpec eff = effects[i];
            switch (eff.Kind)
            {
                case SkillEffectKind.DefenseGuard:
                    session.BlockActiveUntilUtc = now.AddMilliseconds(eff.DurationMs > 0 ? eff.DurationMs : 2500);
                    break;

                case SkillEffectKind.HpHeal when eff.Magnitude > 0:
                    int maxHp = session.MaxHp > 0 ? session.MaxHp : 5562;
                    session.CurrentHp = Math.Min(maxHp, session.CurrentHp + eff.Magnitude);
                    break;

                case SkillEffectKind.MpRestore when eff.Magnitude > 0:
                    int maxMp = session.MaxMp > 0 ? session.MaxMp : 450;
                    session.CurrentMp = Math.Min(maxMp, session.CurrentMp + eff.Magnitude);
                    break;
            }
        }
    }

    public static void ApplyTargetHitEffects(
        NpcRuntimeState targetNpc,
        IReadOnlyList<SkillEffectSpec> effects,
        DateTimeOffset now,
        Random? rng = null)
    {
        if (effects.Count == 0 || targetNpc.CurrentHp <= 0)
        {
            return;
        }

        Random random = rng ?? Random.Shared;
        for (int i = 0; i < effects.Count; i++)
        {
            SkillEffectSpec eff = effects[i];
            if (eff.Chance < 1.0 && random.NextDouble() >= eff.Chance)
            {
                continue;
            }

            int durationMs = eff.DurationMs > 0 ? eff.DurationMs : DefaultCrowdControlDurationMs;
            switch (eff.Kind)
            {
                case SkillEffectKind.Stun:
                case SkillEffectKind.Sleep:
                case SkillEffectKind.Petrify:
                case SkillEffectKind.Fear:
                case SkillEffectKind.Airborne:
                case SkillEffectKind.Knockback:
                {
                    DateTimeOffset until = now.AddMilliseconds(durationMs);
                    if (until > targetNpc.StunnedUntilUtc)
                    {
                        targetNpc.StunnedUntilUtc = until;
                        targetNpc.PendingHitAtUtc = null;
                    }
                    break;
                }

                case SkillEffectKind.Bind:
                case SkillEffectKind.Slow:
                {
                    DateTimeOffset until = now.AddMilliseconds(durationMs);
                    if (until > targetNpc.BoundUntilUtc)
                    {
                        targetNpc.BoundUntilUtc = until;
                    }
                    break;
                }

                case SkillEffectKind.Silence:
                case SkillEffectKind.Blind:
                {
                    // Silence/blind suppresses the target's pending skill cast without rooting it in place.
                    if (targetNpc.PendingHitAtUtc is not null && now.AddMilliseconds(durationMs) > now)
                    {
                        targetNpc.PendingHitAtUtc = null;
                    }
                    break;
                }
            }
        }
    }

    /// <summary>
    /// Applies catalog-driven hit effects for <paramref name="skillHash"/> (wire or half ID) using the
    /// authoritative <see cref="SkillEffectEntity.Effects"/> descriptors and <c>abnormals.json</c> templates.
    /// </summary>
    public static int ApplyCatalogHitEffects(
        NpcRuntimeState targetNpc,
        IGameDataRepository? gameDataRepository,
        uint skillHash,
        uint parentSkillId,
        DateTimeOffset now,
        Random? rng = null)
    {
        if (targetNpc.CurrentHp <= 0)
        {
            return 0;
        }

        WorldTemplateCatalog? catalog = gameDataRepository?.CachedCatalog;
        SkillEffectEntity? effect = LookupEffect(catalog, skillHash, parentSkillId);
        if (effect?.Effects is not { Count: > 0 } descriptors)
        {
            return 0;
        }

        int applied = 0;
        Random random = rng ?? Random.Shared;
        foreach (SkillEffectDescriptor descriptor in descriptors)
        {
            if (string.IsNullOrWhiteSpace(descriptor.Abnormal))
            {
                continue;
            }

            AbnormalTemplateRecord? abnormal = null;
            if (catalog?.AbnormalsByName is { Count: > 0 } byName)
            {
                byName.TryGetValue(descriptor.Abnormal, out abnormal);
            }
            if (abnormal is null || !abnormal.IsDebuff)
            {
                continue;
            }

            switch (abnormal.ModifyGroup)
            {
                case "kStun":
                case "kSleep":
                case "kPetrification":
                case "kCollide":
                case "kFear":
                case "kBlind":
                case "kSilence":
                    if (abnormal.ModifyGroup is "kSilence" or "kBlind")
                    {
                        targetNpc.PendingHitAtUtc = null;
                    }
                    else
                    {
                        DateTimeOffset stunUntil = now.AddMilliseconds(DefaultCrowdControlDurationMs);
                        if (stunUntil > targetNpc.StunnedUntilUtc)
                        {
                            targetNpc.StunnedUntilUtc = stunUntil;
                            targetNpc.PendingHitAtUtc = null;
                        }
                    }
                    applied++;
                    break;

                case "kBind":
                    DateTimeOffset bindUntil = now.AddMilliseconds(DefaultCrowdControlDurationMs);
                    if (bindUntil > targetNpc.BoundUntilUtc)
                    {
                        targetNpc.BoundUntilUtc = bindUntil;
                    }
                    applied++;
                    break;

                default:
                    if (abnormal.DisablesAttack && abnormal.DisablesMove)
                    {
                        DateTimeOffset hardUntil = now.AddMilliseconds(DefaultCrowdControlDurationMs);
                        if (hardUntil > targetNpc.StunnedUntilUtc)
                        {
                            targetNpc.StunnedUntilUtc = hardUntil;
                            targetNpc.PendingHitAtUtc = null;
                        }
                        applied++;
                    }
                    else if (abnormal.DisablesMove)
                    {
                        DateTimeOffset rootUntil = now.AddMilliseconds(DefaultCrowdControlDurationMs);
                        if (rootUntil > targetNpc.BoundUntilUtc)
                        {
                            targetNpc.BoundUntilUtc = rootUntil;
                        }
                        applied++;
                    }
                    else if (abnormal.DisablesAttack)
                    {
                        targetNpc.PendingHitAtUtc = null;
                        applied++;
                    }
                    break;
            }
        }

        return applied;
    }

    /// <summary>
    /// Applies catalog-driven self-cast effects (heals, shields, beneficial abnormal buffs) for
    /// <paramref name="skillHash"/> onto the casting player session.
    /// </summary>
    public static int ApplyCatalogCastEffects(
        WorldSessionState session,
        IGameDataRepository? gameDataRepository,
        uint skillHash,
        uint parentSkillId,
        DateTimeOffset now)
    {
        WorldTemplateCatalog? catalog = gameDataRepository?.CachedCatalog;
        SkillEffectEntity? effect = LookupEffect(catalog, skillHash, parentSkillId);
        if (effect?.Effects is not { Count: > 0 } descriptors)
        {
            return 0;
        }

        int applied = 0;
        int maxHp = session.MaxHp > 0 ? session.MaxHp : 5562;
        foreach (SkillEffectDescriptor descriptor in descriptors)
        {
            if (descriptor.IsHeal)
            {
                int heal = descriptor.FlatAmount > 0.0f
                    ? (int)MathF.Round(descriptor.FlatAmount)
                    : (descriptor.Potency > 0.0f ? (int)MathF.Round(descriptor.Potency * 100.0f) : 350);
                if (heal > 0)
                {
                    session.CurrentHp = Math.Min(maxHp, session.CurrentHp + heal);
                    applied++;
                }
                continue;
            }

            if (descriptor.IsStatEffect && !string.IsNullOrWhiteSpace(descriptor.Abnormal) &&
                catalog?.AbnormalsByName is { Count: > 0 } byName &&
                byName.TryGetValue(descriptor.Abnormal, out AbnormalTemplateRecord? abnormal) &&
                abnormal is { IsDebuff: false })
            {
                session.ApplyAbnormal(abnormal, DefaultBuffDurationMs, now);
                applied++;
            }
        }

        return applied;
    }

    private static SkillEffectEntity? LookupEffect(WorldTemplateCatalog? catalog, uint skillHash, uint parentSkillId)
    {
        IReadOnlyDictionary<int, SkillEffectEntity>? effects = catalog?.SkillEffects;
        if (effects is not { Count: > 0 })
        {
            return null;
        }

        if (effects.TryGetValue(unchecked((int)skillHash), out SkillEffectEntity? found))
        {
            return found;
        }

        if (parentSkillId != 0 && effects.TryGetValue(unchecked((int)parentSkillId), out found))
        {
            return found;
        }

        if (skillHash > 0 && (skillHash & 1u) == 0u && effects.TryGetValue(unchecked((int)(skillHash >> 1)), out found))
        {
            return found;
        }

        if (parentSkillId > 0 && (parentSkillId & 1u) == 0u && effects.TryGetValue(unchecked((int)(parentSkillId >> 1)), out found))
        {
            return found;
        }

        return null;
    }
}
