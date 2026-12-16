using System.ComponentModel.DataAnnotations.Schema;

namespace LibertyCore.Shared.Persistence;

/// <summary>
/// Static skill/ability definition loaded from the embedded <c>tools/data/skills.json</c> catalog
/// (resolved from <c>TLSkill.json</c>, <c>TLSkillOptionalDataForPc.json</c>, and <c>TLFormula*</c> formulas).
/// </summary>
public sealed class SkillTemplateEntity
{
    public int SkillId { get; set; }

    public string NameKey { get; set; } = string.Empty;

    public string DisplayName { get; set; } = string.Empty;

    public string WeaponType { get; set; } = string.Empty;

    public int? SkillGroupId { get; set; }

    public int DefaultVariantId { get; set; } = 1;

    public int CooldownMs { get; set; }

    public int ManaCost { get; set; }

    public int StaminaCost { get; set; }

    public int GlobalCooldownMs { get; set; } = 400;

    public int RangeCm { get; set; }

    public int MinRangeCm { get; set; }

    public int AreaRangeCm { get; set; }

    public int CastTimeMs { get; set; }

    public int HitFrameMs { get; set; }

    public int AnimationDurationMs { get; set; }

    public int TimerAMs { get; set; }

    public int HitTimeMs { get; set; }

    public string SkillCategory { get; set; } = string.Empty;

    public string DamageType { get; set; } = string.Empty;

    public string AttackSide { get; set; } = string.Empty;

    public string TargetBase { get; set; } = string.Empty;

    /// <summary>Valid-range selector from <c>skills.json</c> (e.g. <c>CastRange_TargetAreaRange_Magic</c> marks a
    /// ground-targeted target-area cast, <c>Range_AttackRange_100p</c> a normal ranged/melee skill).</summary>
    [NotMapped]
    public string ValidRangeKey { get; set; } = string.Empty;

    /// <summary>Base effect/cast key from <c>skills.json</c> (<c>base_effect_key</c>), used as the first donor link
    /// when a variant row has no effect descriptors of its own.</summary>
    [NotMapped]
    public string BaseEffectKey { get; set; } = string.Empty;

    /// <summary>Target relation from <c>skills.json</c> (<c>kHostile</c>, <c>kFriendly</c>, <c>kAll</c>).
    /// Not persisted in the legacy Postgres schema, so it is excluded from the EF model.</summary>
    [NotMapped]
    public string TargetRelation { get; set; } = string.Empty;

    public string PrimaryDamageFormula { get; set; } = string.Empty;

    public float ConeAngleDeg { get; set; }

    public float ProjectileSpeed { get; set; }

    public int HeightMinCm { get; set; }

    public int HeightMaxCm { get; set; }

    public bool CanMoveDuringSkill { get; set; }

    public bool IsPcSkill { get; set; }

    public string RawPropertiesJson { get; set; } = "{}";
}
