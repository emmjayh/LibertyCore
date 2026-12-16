namespace LibertyCore.Shared.Persistence;

/// <summary>
/// One linked <c>TLEffectProperty.json</c> row resolved into a skill's base-kit effect graph.
/// </summary>
public sealed record SkillEffectDescriptor(
    string Key,
    int Uid,
    string Group,
    string Abnormal,
    string FormulaKey,
    string FormulaType,
    float Potency,
    float FlatAmount,
    float Min,
    float Max,
    float Mul,
    float Mul2,
    float Tooltip1,
    float Tooltip2,
    float AreaRangeCm,
    float ProjectileSpeed)
{
    public bool IsDirectDamage => Group == "Direct_Damage";
    public bool IsContinuousDamage => Group == "Continuous_Damage";
    public bool IsHeal => Group == "Instant_Heal";
    public bool IsStatEffect => Group is "Adjust_Stat" or "Adjust_Dynamic_Stat";
}

/// <summary>
/// Data-driven skill execution &amp; movement/effect row loaded from the embedded <c>tools/data/skill_effects.json</c>
/// catalog (resolved from <c>TLSkill.json</c>, <c>TLSkillOptionalDataForPc.json</c>, <c>TLEffectProperty.json</c>).
/// </summary>
public sealed class SkillEffectEntity
{
    public long Id { get; set; }

    public int SkillId { get; set; }

    public string EffectType { get; set; } = "damage";

    public string TargetType { get; set; } = "single_enemy";

    public string WeaponType { get; set; } = string.Empty;

    public float DamageMultiplier { get; set; } = 1.0f;

    public int DashDistanceCm { get; set; }

    public int StopOffsetCm { get; set; } = 180;

    public int MpCost { get; set; }

    public int StaminaCost { get; set; }

    public int CooldownMs { get; set; } = 1000;

    public int CastTimeMs { get; set; }

    public int GlobalCooldownMs { get; set; } = 400;

    public int MinRangeCm { get; set; }

    public int MaxRangeCm { get; set; } = 350;

    public string DamageType { get; set; } = string.Empty;

    public string PrimaryEffectKey { get; set; } = string.Empty;

    public string PrimaryFormulaType { get; set; } = string.Empty;

    public string PrimaryFormulaKey { get; set; } = string.Empty;

    public string RawPropertiesJson { get; set; } = "{}";

    public IReadOnlyList<SkillEffectDescriptor> Effects { get; set; } = [];
}
