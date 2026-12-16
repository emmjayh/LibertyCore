using System.Text.Json;
using LibertyCore.Shared.Persistence;
using LibertyCore.World.Networking;

namespace LibertyCore.Shared.World;

public enum DamageType
{
    Melee = 0,
    Ranged = 1,
    Magic = 2
}

/// <summary>
/// Combatant offensive and defensive ratings used by <see cref="CombatDamageCalculator"/>.
/// </summary>
public readonly record struct CombatantStats(
    int Level,
    float MinDamage,
    float MaxDamage,
    float Hit,
    float Evasion,
    float CriticalHit,
    float Endurance,
    float CriticalDamagePct = 0.35f,
    float CriticalDamageResistPct = 0.0f,
    float SkillDamageBoost = 0.0f,
    float SkillDamageResistance = 0.0f,
    float HeavyAttackChance = 0.0f,
    float HeavyAttackEvasion = 0.0f,
    float BonusDamage = 0.0f,
    float Defense = 0.0f,
    float DamageReduction = 0.0f)
{
    public static CombatantStats ForPlayer(WorldSessionState session, DamageType damageType)
    {
        int level = Math.Max(1, session.MaxHp >= 3000 ? 1 : 1);
        bool isSecondaryRanged = session.ActiveWeaponSlot == 1 || damageType == DamageType.Ranged;
        float minDamage = isSecondaryRanged ? 98.0f : 86.0f;
        float maxDamage = isSecondaryRanged ? 142.0f : 124.0f;

        return new CombatantStats(
            Level: level,
            MinDamage: minDamage,
            MaxDamage: maxDamage,
            Hit: 420.0f,
            Evasion: 160.0f,
            CriticalHit: 260.0f,
            Endurance: 160.0f,
            CriticalDamagePct: 0.35f,
            CriticalDamageResistPct: 0.0f,
            SkillDamageBoost: 80.0f,
            SkillDamageResistance: 50.0f,
            HeavyAttackChance: 100.0f,
            HeavyAttackEvasion: 40.0f,
            BonusDamage: 8.0f,
            Defense: 420.0f,
            DamageReduction: 6.0f);
    }

    public static CombatantStats ForNpc(NpcRuntimeState npc, NpcTemplateEntity? template = null)
    {
        int level = Math.Max(1, template is { Level: > 0 } ? template.Level : npc.Level);
        bool isTutorialMob = npc.NpcTemplateId is 2020018 or 2020020 or 20060008 or 2020046 or 2020048 or 20060004 or 2020050 or 2020016 or 20060016;
        int effectiveLevel = isTutorialMob ? Math.Min(level, 5) : level;

        float minDamage = npc.NpcTemplateId switch
        {
            2020018 => 68.0f,
            2020020 => 92.0f,
            20060008 => 82.0f,
            _ => 58.0f + (effectiveLevel * 4.5f)
        };
        float maxDamage = minDamage * 1.25f;

        return new CombatantStats(
            Level: effectiveLevel,
            MinDamage: minDamage,
            MaxDamage: maxDamage,
            Hit: 320.0f + (effectiveLevel * 12.0f),
            Evasion: isTutorialMob ? 110.0f : 150.0f + (effectiveLevel * 10.0f),
            CriticalHit: 120.0f + (effectiveLevel * 8.0f),
            Endurance: isTutorialMob ? 100.0f : 140.0f + (effectiveLevel * 8.0f),
            CriticalDamagePct: 0.25f,
            CriticalDamageResistPct: 0.0f,
            SkillDamageBoost: 0.0f,
            SkillDamageResistance: isTutorialMob ? 0.0f : 40.0f,
            HeavyAttackChance: isTutorialMob ? 0.0f : 50.0f,
            HeavyAttackEvasion: 0.0f,
            BonusDamage: 0.0f,
            Defense: isTutorialMob ? 300.0f : 350.0f + (effectiveLevel * 25.0f),
            DamageReduction: isTutorialMob ? 0.0f : 4.0f);
    }
}

/// <summary>
/// Skill potency multiplier and flat damage extracted from <c>skills.json</c> / <c>skill_effects.json</c>.
/// </summary>
public readonly record struct SkillPotency(
    float PotencyMultiplier,
    float FlatSkillDamage,
    DamageType DamageType);

/// <summary>
/// Complete per-hit input context for <see cref="CombatDamageCalculator.CalculateHit"/>.
/// </summary>
public readonly record struct DamageRollInput(
    CombatantStats Attacker,
    CombatantStats Defender,
    SkillPotency Skill,
    bool IsDefenderBlocking = false,
    bool IsFullParry = false,
    int DefaultReactionFlags = 30,
    uint DefaultEffectId = 0,
    uint DefaultSkillHash = 0,
    int DefenderCurrentHp = 1000,
    bool EnforceNonLethalFloor = false,
    int MinRemainingHpFloor = 0);

/// <summary>
/// Retail per-hit combat resolution result ready for <c>ZoneSkillHitEffectNotify</c> (<c>0x12344A7F</c>).
/// </summary>
public readonly record struct DamageCalculationResult(
    int RawDamage,
    int AppliedDamage,
    bool IsEvaded,
    bool IsCritical,
    bool IsGlancing,
    bool IsHeavyAttack,
    bool IsBlocked,
    bool IsFullParry,
    int HitCount,
    int ReactionFlags,
    uint EffectId,
    uint SkillHash,
    int Flag21);

/// <summary>
/// Stateless, deterministic-testable retail Throne and Liberty per-hit combat damage calculator:
/// 1) Hit vs. Evasion, 2) Base Weapon Damage + Crit/Glance, 3) Skill Potency + Flat Skill Damage,
/// 4) Skill Damage Boost vs. Resistance + Block/Parry Mitigation, 5) Heavy Attack (2x),
/// 6) Flat Bonus Damage, Defense Mitigation (2500 / (2500 + Def)), Flat Damage Reduction, and HP Floor Clamping.
/// </summary>
public static class CombatDamageCalculator
{
    public const float DiminishingReturnsK = 1000.0f;
    public const float DefenseMitigationK = 2500.0f;
    public const float PartialBlockMitigationFactor = 0.60f; // 40% reduction on partial block
    public const float HeavyAttackMultiplier = 2.0f;

    public const uint FullParryEffectId = 1909076552u;
    public const uint FullParrySkillHash = 1909207624u;
    public const int BlockReactionFlags = 70;
    public const int FullParryHitCount = 14;

    public static DamageType InferDamageType(string? weaponType, int weaponSlot)
    {
        if (!string.IsNullOrWhiteSpace(weaponType))
        {
            if (weaponType.Contains("Staff", StringComparison.OrdinalIgnoreCase) ||
                weaponType.Contains("Wand", StringComparison.OrdinalIgnoreCase) ||
                weaponType.Contains("Orb", StringComparison.OrdinalIgnoreCase))
            {
                return DamageType.Magic;
            }

            if (weaponType.Contains("Bow", StringComparison.OrdinalIgnoreCase) ||
                weaponType.Contains("Crossbow", StringComparison.OrdinalIgnoreCase))
            {
                return DamageType.Ranged;
            }

            if (weaponType.Contains("Sword", StringComparison.OrdinalIgnoreCase) ||
                weaponType.Contains("Dagger", StringComparison.OrdinalIgnoreCase) ||
                weaponType.Contains("Spear", StringComparison.OrdinalIgnoreCase) ||
                weaponType.Contains("Gauntlet", StringComparison.OrdinalIgnoreCase))
            {
                return DamageType.Melee;
            }
        }

        return weaponSlot == 1 ? DamageType.Ranged : DamageType.Melee;
    }

    /// <summary>
    /// Extracts skill potency multiplier and flat skill damage from embedded JSON catalog entities
    /// (<c>skills.json</c> / <c>skill_effects.json</c>), falling back to <paramref name="fallbackPerHitDamage"/>.
    /// </summary>
    public static SkillPotency ResolveSkillPotency(
        SkillTemplateEntity? template,
        SkillEffectEntity? effect,
        int fallbackPerHitDamage,
        DamageType damageType,
        float referenceBaseWeaponDamage = 100.0f)
    {
        float potency = effect is { DamageMultiplier: > 0.05f } ? effect.DamageMultiplier : 0.0f;
        float flatDamage = 0.0f;
        bool hasCatalogDescriptor = false;

        // Prefer the linked TLEffectProperty -> TLFormulaParameterNew damage descriptor (real formula_type/potency).
        if (effect?.Effects is { Count: > 0 } descriptors)
        {
            SkillEffectDescriptor? primary = null;
            foreach (SkillEffectDescriptor descriptor in descriptors)
            {
                if (!descriptor.IsDirectDamage || string.IsNullOrEmpty(descriptor.FormulaType) || descriptor.Potency <= 0.0f)
                {
                    continue;
                }

                if (primary is null || descriptor.Key.EndsWith("_DD", StringComparison.OrdinalIgnoreCase))
                {
                    primary = descriptor;
                    if (descriptor.Key.EndsWith("_DD", StringComparison.OrdinalIgnoreCase))
                    {
                        break;
                    }
                }
            }

            if (primary is not null)
            {
                potency = primary.Potency;
                flatDamage = MathF.Max(0.0f, primary.FlatAmount);
                hasCatalogDescriptor = true;
            }
        }

        if (!hasCatalogDescriptor)
        {
            TryReadPotencyFromJson(effect?.RawPropertiesJson, ref potency, ref flatDamage);
            TryReadPotencyFromJson(template?.RawPropertiesJson, ref potency, ref flatDamage);

            // Normalize percentage-encoded potencies (e.g. 150 -> 1.50x, 450 -> 4.50x).
            if (potency > 15.0f)
            {
                potency /= 100.0f;
            }

            if (potency <= 0.05f || (potency == 1.0f && flatDamage <= 0.0f && fallbackPerHitDamage > 0 && Math.Abs(fallbackPerHitDamage - referenceBaseWeaponDamage) > 15.0f))
            {
                // Scale cleanly from verified retail per-hit baseline when raw JSON lacks explicit potency.
                float baseline = MathF.Max(1.0f, referenceBaseWeaponDamage);
                potency = fallbackPerHitDamage > 0
                    ? Math.Clamp(fallbackPerHitDamage / baseline, 0.50f, 6.0f)
                    : 1.0f;
            }
        }

        return new SkillPotency(potency, MathF.Max(0.0f, flatDamage), damageType);
    }

    public static DamageCalculationResult CalculateHit(
        in DamageRollInput input,
        Random? rng = null,
        Func<double>? nextDouble = null)
    {
        Func<double> roll = nextDouble ?? (rng ?? Random.Shared).NextDouble;

        // 1. Hit vs. Evasion Check: excess / (excess + 1000)
        float excessEvasion = MathF.Max(0.0f, input.Defender.Evasion - input.Attacker.Hit);
        if (excessEvasion > 0.0f)
        {
            float evadeChance = DiminishingReturns(excessEvasion);
            if (roll() < evadeChance)
            {
                return new DamageCalculationResult(
                    RawDamage: 0,
                    AppliedDamage: 0,
                    IsEvaded: true,
                    IsCritical: false,
                    IsGlancing: false,
                    IsHeavyAttack: false,
                    IsBlocked: false,
                    IsFullParry: false,
                    HitCount: 1,
                    ReactionFlags: 0,
                    EffectId: input.DefaultEffectId,
                    SkillHash: input.DefaultSkillHash,
                    Flag21: 0);
            }
        }

        // 2. Base Weapon Damage, Crit (MaxDamage lock + CritDamage mult), and Glance (MinDamage lock)
        float minDmg = MathF.Max(1.0f, input.Attacker.MinDamage);
        float maxDmg = MathF.Max(minDmg, input.Attacker.MaxDamage);
        float baseRoll;
        bool isCritical = false;
        bool isGlancing = false;
        float critMultiplier = 1.0f;

        if (input.Attacker.CriticalHit > input.Defender.Endurance)
        {
            float critChance = DiminishingReturns(input.Attacker.CriticalHit - input.Defender.Endurance);
            if (roll() < critChance)
            {
                isCritical = true;
                baseRoll = maxDmg;
                float netCritBonus = MathF.Max(0.0f, input.Attacker.CriticalDamagePct - input.Defender.CriticalDamageResistPct);
                critMultiplier = 1.0f + netCritBonus;
            }
            else
            {
                baseRoll = minDmg + ((maxDmg - minDmg) * (float)Math.Clamp(roll(), 0.0, 1.0));
            }
        }
        else if (input.Defender.Endurance > input.Attacker.CriticalHit)
        {
            float glanceChance = DiminishingReturns(input.Defender.Endurance - input.Attacker.CriticalHit);
            if (roll() < glanceChance)
            {
                isGlancing = true;
                baseRoll = minDmg;
            }
            else
            {
                baseRoll = minDmg + ((maxDmg - minDmg) * (float)Math.Clamp(roll(), 0.0, 1.0));
            }
        }
        else
        {
            baseRoll = minDmg + ((maxDmg - minDmg) * (float)Math.Clamp(roll(), 0.0, 1.0));
        }

        // 3. Skill Potency & Flat Skill Damage
        float potency = input.Skill.PotencyMultiplier > 0.05f ? input.Skill.PotencyMultiplier : 1.0f;
        float damage = ((baseRoll * potency) + MathF.Max(0.0f, input.Skill.FlatSkillDamage)) * critMultiplier;

        // 4. Skill Damage Boost vs. Resistance & Block Mitigation
        float netSkillBoost = input.Attacker.SkillDamageBoost - input.Defender.SkillDamageResistance;
        float skillBoostMod = netSkillBoost >= 0.0f
            ? 1.0f + DiminishingReturns(netSkillBoost)
            : 1.0f - DiminishingReturns(-netSkillBoost);
        damage *= MathF.Max(0.10f, skillBoostMod);

        bool isBlocked = false;
        int reactionFlags = input.DefaultReactionFlags;
        uint effectId = input.DefaultEffectId;
        uint skillHash = input.DefaultSkillHash;
        int hitCount = 1;
        int flag21 = 1;

        if (input.IsDefenderBlocking)
        {
            isBlocked = true;
            reactionFlags = BlockReactionFlags;
            if (input.IsFullParry)
            {
                return new DamageCalculationResult(
                    RawDamage: 0,
                    AppliedDamage: 0,
                    IsEvaded: false,
                    IsCritical: false,
                    IsGlancing: false,
                    IsHeavyAttack: false,
                    IsBlocked: true,
                    IsFullParry: true,
                    HitCount: FullParryHitCount,
                    ReactionFlags: BlockReactionFlags,
                    EffectId: FullParryEffectId,
                    SkillHash: FullParrySkillHash,
                    Flag21: 0);
            }

            damage *= PartialBlockMitigationFactor;
        }

        // 5. Heavy Attack (2x Multiplier)
        bool isHeavyAttack = false;
        float netHeavy = MathF.Max(0.0f, input.Attacker.HeavyAttackChance - input.Defender.HeavyAttackEvasion);
        if (netHeavy > 0.0f)
        {
            float heavyChance = DiminishingReturns(netHeavy);
            if (roll() < heavyChance)
            {
                isHeavyAttack = true;
                damage *= HeavyAttackMultiplier;
            }
        }

        // 6. Flat Bonus Damage, Defense Mitigation (2500 / (2500 + Def)), Flat Damage Reduction & HP Floor
        damage += MathF.Max(0.0f, input.Attacker.BonusDamage);
        float effectiveDefense = MathF.Max(0.0f, input.Defender.Defense);
        damage *= DefenseMitigationK / (DefenseMitigationK + effectiveDefense);
        damage -= MathF.Max(0.0f, input.Defender.DamageReduction);

        int rawDamage = Math.Max(0, (int)MathF.Round(damage));
        int effectiveHpFloor = Math.Max(input.MinRemainingHpFloor, input.EnforceNonLethalFloor ? 1 : 0);
        int maxAllowedDamage = Math.Max(0, input.DefenderCurrentHp - effectiveHpFloor);
        int appliedDamage = Math.Min(rawDamage, maxAllowedDamage);

        return new DamageCalculationResult(
            RawDamage: rawDamage,
            AppliedDamage: appliedDamage,
            IsEvaded: false,
            IsCritical: isCritical,
            IsGlancing: isGlancing,
            IsHeavyAttack: isHeavyAttack,
            IsBlocked: isBlocked,
            IsFullParry: false,
            HitCount: hitCount,
            ReactionFlags: reactionFlags,
            EffectId: effectId,
            SkillHash: skillHash,
            Flag21: flag21);
    }

    public static float DiminishingReturns(float value) =>
        value <= 0.0f ? 0.0f : value / (value + DiminishingReturnsK);

    private static void TryReadPotencyFromJson(string? rawJson, ref float potency, ref float flatDamage)
    {
        if (string.IsNullOrWhiteSpace(rawJson) || rawJson == "{}")
        {
            return;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(rawJson);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            if (potency <= 0.05f &&
                TryReadPositiveFloat(root, out float parsedPotency, "potency_pct", "potency", "damage_rate", "damage_multiplier", "DamageMultiplier"))
            {
                potency = parsedPotency;
            }

            if (flatDamage <= 0.0f &&
                TryReadPositiveFloat(root, out float parsedFlat, "flat_damage", "flat_skill_damage", "base_damage", "bonus_damage", "FlatDamage"))
            {
                flatDamage = parsedFlat;
            }
        }
        catch (JsonException)
        {
            // Ignore malformed JSON property blobs and fall back cleanly.
        }
    }

    private static bool TryReadPositiveFloat(JsonElement obj, out float value, params string[] names)
    {
        for (int i = 0; i < names.Length; i++)
        {
            if (obj.TryGetProperty(names[i], out JsonElement el) &&
                el.ValueKind == JsonValueKind.Number &&
                el.TryGetSingle(out float parsed) &&
                parsed > 0.0f)
            {
                value = parsed;
                return true;
            }
        }

        value = 0.0f;
        return false;
    }
}
