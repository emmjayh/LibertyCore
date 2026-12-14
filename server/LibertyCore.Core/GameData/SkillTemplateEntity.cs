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

    public string PrimaryDamageFormula { get; set; } = string.Empty;

    public float ConeAngleDeg { get; set; }

    public float ProjectileSpeed { get; set; }

    public int HeightMinCm { get; set; }

    public int HeightMaxCm { get; set; }

    public bool CanMoveDuringSkill { get; set; }

    public bool IsPcSkill { get; set; }

    public string RawPropertiesJson { get; set; } = "{}";
}
