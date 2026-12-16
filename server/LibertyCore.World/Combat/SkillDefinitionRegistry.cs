using System.Collections.Concurrent;
using System.Text.Json;
using LibertyCore.Shared.Persistence;

namespace LibertyCore.World.Combat;

public enum SkillCategory
{
    BasicAttack = 0,
    ActiveSkill = 1,
    DefenseBlock = 2,
    DashGapCloser = 3,
    Projectile = 4,
    AoECleave = 5
}

public enum SkillAreaShape
{
    SingleTarget = 0,
    Circle = 1,
    Arc = 2,
    Rectangle = 3
}

public enum SkillEffectKind
{
    Damage = 0,
    Stun = 1,
    Bind = 2,
    Dash = 3,
    DefenseGuard = 4,
    HpHeal = 5,
    MpRestore = 6,
    Slow = 7,
    Silence = 8,
    Fear = 9,
    Airborne = 10,
    Knockback = 11,
    AttackUp = 12,
    DefenseUp = 13,
    DefenseDown = 14,
    DamageOverTime = 15,
    Shield = 16,
    Dispel = 17,
    Sleep = 18,
    Petrify = 19,
    Blind = 20
}

/// <summary>
/// Geometric targeting area and optional projectile flight speed for a skill.
/// </summary>
public sealed record SkillAreaSpec(
    SkillAreaShape Shape = SkillAreaShape.SingleTarget,
    float RadiusOrLengthCm = 350.0f,
    float WidthOrAngle = 120.0f,
    int MaxTargets = 1,
    bool OnTarget = false,
    float ProjectileSpeedCmPerSec = 0.0f,
    bool GroundTargeted = false)
{
    public bool IsArea => Shape != SkillAreaShape.SingleTarget && MaxTargets > 1;
    public bool IsProjectile => ProjectileSpeedCmPerSec > 0.0f;

    public int FlightMs(float distanceCm) =>
        IsProjectile ? Math.Clamp((int)MathF.Round((distanceCm * 1000.0f) / ProjectileSpeedCmPerSec), 40, 2000) : 0;
}

/// <summary>
/// Structured non-damage or crowd-control effect attached to a skill hit or cast.
/// </summary>
public sealed record SkillEffectSpec(
    SkillEffectKind Kind,
    int Magnitude = 0,
    int DurationMs = 0,
    double Chance = 1.0);

/// <summary>
/// Unified declarative skill definition covering tutorial skills and extensible for future weapon/class skills.
/// </summary>
public sealed record SkillDefinition(
    string Name,
    uint SkillHash,
    uint ParentSkillId,
    uint EffectId,
    int WeaponSlot,
    SkillCategory Category,
    int RangeCm,
    int MpCost,
    int StaminaCost,
    int CooldownMs,
    int CooldownFeatureId,
    int HitCount,
    int PerHitDamage,
    int ImpactDelayMs,
    int HitTimeMs,
    int TimerA,
    int TimerB,
    int ReactionFlags,
    int AnimationLockMs,
    SkillAreaSpec Area,
    IReadOnlyList<SkillEffectSpec> Effects,
    uint ChainPrevHash = 0u,
    int ChainWindowMs = 3000)
{
    public bool IsBasicAttack => Category == SkillCategory.BasicAttack;
    public bool IsDefenseBlock => Category == SkillCategory.DefenseBlock;
    public bool IsDash => Category == SkillCategory.DashGapCloser;
}

/// <summary>
/// Central registry of all wired weapon/class skills. Pre-populated with every verified Tutorial
/// Greatsword &amp; Longbow/Secondary skill and open to runtime registration of new skills via <see cref="Register"/>.
/// </summary>
public sealed class SkillDefinitionRegistry
{
    public static SkillDefinitionRegistry Default { get; } = CreateDefault();

    private readonly ConcurrentDictionary<uint, SkillDefinition> _byHash = new();
    private readonly ConcurrentDictionary<string, SkillDefinition> _byNameKey = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, List<SkillDefinition>> _byWeapon = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<uint, List<uint>> _chainFollowUps = new();
    private readonly List<SkillDefinition> _greatswordBasicChain = [];
    private readonly List<SkillDefinition> _secondaryBasicChain = [];
    private readonly List<SkillDefinition> _hotbarSkills = [];
    private int _hydratedCatalogSkills;
    private int _hydratedWeaponBindings;
    private int _hydratedComboLinks;

    public IReadOnlyList<SkillDefinition> GreatswordBasicChain => _greatswordBasicChain;
    public IReadOnlyList<SkillDefinition> SecondaryBasicChain => _secondaryBasicChain;
    public IReadOnlyList<SkillDefinition> HotbarSkills => _hotbarSkills;
    public int Count => _byHash.Count;
    public int HydratedCatalogSkillCount => _hydratedCatalogSkills;
    public int HydratedWeaponBindingCount => _hydratedWeaponBindings;
    public int HydratedComboLinkCount => _hydratedComboLinks;

    public SkillDefinition? TryGet(uint skillHash)
    {
        if (_byHash.TryGetValue(skillHash, out SkillDefinition? exact))
        {
            return exact;
        }

        if (skillHash > 0 && (skillHash & 1u) == 0u && _byHash.TryGetValue(skillHash / 2u, out SkillDefinition? half))
        {
            return half;
        }

        return null;
    }

    public SkillDefinition? TryGetByNameKey(string nameKey) =>
        !string.IsNullOrWhiteSpace(nameKey) && _byNameKey.TryGetValue(nameKey, out SkillDefinition? def) ? def : null;

    public IReadOnlyList<SkillDefinition> GetWeaponSkills(string weaponCategory) =>
        !string.IsNullOrWhiteSpace(weaponCategory) && _byWeapon.TryGetValue(NormalizeWeaponName(weaponCategory), out List<SkillDefinition>? list)
            ? list
            : [];

    public IReadOnlyList<SkillDefinition> GetChainFollowUps(uint parentHash)
    {
        var results = new List<SkillDefinition>();
        if (_chainFollowUps.TryGetValue(parentHash, out List<uint>? childHashes))
        {
            foreach (uint childHash in childHashes)
            {
                if (_byHash.TryGetValue(childHash, out SkillDefinition? child))
                {
                    results.Add(child);
                }
            }
        }

        foreach (SkillDefinition def in _byHash.Values)
        {
            if (def.ChainPrevHash == parentHash && results.All(r => r.SkillHash != def.SkillHash))
            {
                results.Add(def);
            }
        }

        return results;
    }

    public void Register(SkillDefinition definition, bool addToHotbar = false)
    {
        _byHash[definition.SkillHash] = definition;
        if (!string.IsNullOrWhiteSpace(definition.Name))
        {
            _byNameKey.TryAdd(definition.Name, definition);
        }

        if (definition.ChainPrevHash != 0u)
        {
            List<uint> list = _chainFollowUps.GetOrAdd(definition.ChainPrevHash, _ => []);
            lock (list)
            {
                if (!list.Contains(definition.SkillHash))
                {
                    list.Add(definition.SkillHash);
                }
            }
        }

        if (definition.IsBasicAttack)
        {
            List<SkillDefinition> list = definition.WeaponSlot == 1 ? _secondaryBasicChain : _greatswordBasicChain;
            if (list.All(x => x.SkillHash != definition.SkillHash))
            {
                list.Add(definition);
            }
        }
        else if (addToHotbar && _hotbarSkills.All(x => x.SkillHash != definition.SkillHash))
        {
            _hotbarSkills.Add(definition);
        }
    }

    /// <summary>
    /// Hydrates all client-probe skills (<c>skills.json</c>, <c>skill_effects.json</c>, <c>skill_sets.json</c>,
    /// and <c>skillset_combos.json</c>) from <paramref name="catalog"/> into this registry while preserving
    /// verified tutorial wire profiles.
    /// </summary>
    public (int CatalogSkills, int WeaponBindings, int ComboLinks) HydrateFromCatalog(WorldTemplateCatalog catalog)
    {
        if (_hydratedCatalogSkills > 0)
        {
            return (_hydratedCatalogSkills, _hydratedWeaponBindings, _hydratedComboLinks);
        }

        int hydratedSkills = 0;
        int hydratedBindings = 0;
        int hydratedCombos = 0;

        bool TryGetDefinitionByNameKey(string? key, out SkillDefinition? definition)
        {
            definition = null;
            if (string.IsNullOrWhiteSpace(key))
            {
                return false;
            }

            foreach (string candidate in SkillCatalogResolver.EnumerateSkillKeyCandidates(key))
            {
                if (_byNameKey.TryGetValue(candidate, out definition))
                {
                    return true;
                }
            }

            return false;
        }

        // Index SkillSet rows by SkillIdKey (raw and normalized, e.g. SkillSet_WP_CR_CR_S_RapidShot -> WP_CR_CR_S_RapidShot)
        var skillSetByKey = new Dictionary<string, SkillSetEntity>(StringComparer.OrdinalIgnoreCase);
        if (catalog.SkillSets is not null)
        {
            foreach (SkillSetEntity ss in catalog.SkillSets)
            {
                if (!string.IsNullOrWhiteSpace(ss.SkillIdKey))
                {
                    foreach (string candidate in SkillCatalogResolver.EnumerateSkillKeyCandidates(ss.SkillIdKey))
                    {
                        skillSetByKey.TryAdd(candidate, ss);
                    }
                }
            }
        }

        // 1. Hydrate all 17,017 skills + effects from tools/data/skills.json & skill_effects.json
        foreach (KeyValuePair<int, SkillTemplateEntity> kv in catalog.Skills)
        {
            int skillId = kv.Key;
            SkillTemplateEntity tmpl = kv.Value;
            if (skillId <= 0)
            {
                continue;
            }

            uint wireHash = unchecked((uint)skillId);
            // TryResolveEffect also borrows descriptors from the closest named ancestor when a catalog row has none
            // (e.g. WP_ST_S_WideAreaAttack_Hero_1 -> WP_ST_S_WideAreaAttack).
            SkillCatalogResolver.TryResolveEffect(catalog, wireHash, 0u, out SkillEffectEntity? eff);
            SkillSetEntity? setRow = null;
            if (!string.IsNullOrWhiteSpace(tmpl.NameKey))
            {
                foreach (string candidate in SkillCatalogResolver.EnumerateSkillKeyCandidates(tmpl.NameKey))
                {
                    if (skillSetByKey.TryGetValue(candidate, out setRow))
                    {
                        break;
                    }
                }
            }

            (int castMs, int hitFrameMs, int animMs, int timerAMs, int hitTimeMs) = ReadTimings(tmpl.RawPropertiesJson, eff?.RawPropertiesJson);

            // Preserve verified tutorial wire definitions, enriching their JSON timings only where non-zero
            if (_byHash.TryGetValue(wireHash, out SkillDefinition? existing))
            {
                if (animMs > 0 || hitFrameMs > 0 || timerAMs > 0)
                {
                    _byHash[wireHash] = existing with
                    {
                        AnimationLockMs = animMs > 0 ? animMs : existing.AnimationLockMs,
                        ImpactDelayMs = hitFrameMs > 0 ? hitFrameMs : existing.ImpactDelayMs,
                        TimerA = timerAMs > 0 ? timerAMs : existing.TimerA,
                        HitTimeMs = hitTimeMs > 0 ? hitTimeMs : existing.HitTimeMs,
                        CooldownMs = tmpl.CooldownMs > 0 ? tmpl.CooldownMs : existing.CooldownMs
                    };
                }

                if (!string.IsNullOrWhiteSpace(tmpl.NameKey))
                {
                    _byNameKey[tmpl.NameKey] = _byHash[wireHash];
                }

                continue;
            }

            string weapon = NormalizeWeaponName(!string.IsNullOrWhiteSpace(setRow?.WeaponCategory) ? setRow.WeaponCategory : tmpl.WeaponType);
            bool isRanged = IsRangedWeapon(weapon);
            string effectType = eff?.EffectType ?? "damage";
            string lowerNameKey = (tmpl.NameKey ?? string.Empty).ToLowerInvariant();
            bool isDefense = string.Equals(setRow?.SlotAffinity, "kDefenseAction", StringComparison.OrdinalIgnoreCase) ||
                             (string.Equals(effectType, "defense", StringComparison.OrdinalIgnoreCase) &&
                              (lowerNameKey.Contains("defenceaction") || lowerNameKey.Contains("parry") || lowerNameKey.Contains("block") || lowerNameKey.Contains("guard")));
            bool isDash = string.Equals(effectType, "dash", StringComparison.OrdinalIgnoreCase) || (eff?.DashDistanceCm ?? 0) > 0;
            bool isHeal = string.Equals(effectType, "heal", StringComparison.OrdinalIgnoreCase) || eff?.Effects.Any(e => e.IsHeal) == true;
            bool isBasic = setRow is { IsBasicAttack: true } || string.Equals(setRow?.SlotAffinity, "kPrimeSkill", StringComparison.OrdinalIgnoreCase);

            SkillCategory category = isDefense ? SkillCategory.DefenseBlock
                : isDash ? SkillCategory.DashGapCloser
                : isBasic ? SkillCategory.BasicAttack
                : isRanged ? SkillCategory.Projectile
                : IsCleaveWeapon(weapon) ? SkillCategory.AoECleave
                : SkillCategory.ActiveSkill;

            int rangeCm = Math.Max(tmpl.RangeCm, eff?.MaxRangeCm ?? 0);
            if (rangeCm <= 0)
            {
                rangeCm = isRanged ? 1450 : 350;
            }

            // Cursor ground-targeted (target-area) skills: the client sends the ground aim point in cast #8 and the
            // skill must hit around that point, never snap to a mob. Narrowed to positional bases or real Call_Area
            // descriptors so melee/targeted TargetAreaRange rows keep normal target-centered handling.
            bool isGroundTargeted = !isDefense && !isBasic && !isDash &&
                SkillCatalogResolver.IsCursorGroundTargeted(tmpl, eff);
            float descriptorAreaCm = eff?.Effects is { Count: > 0 } areaDescriptors
                ? areaDescriptors.Where(d => d.AreaRangeCm > 0f).Select(d => d.AreaRangeCm).DefaultIfEmpty(0f).Max()
                : 0f;
            float groundRadiusCm = Math.Clamp(
                descriptorAreaCm > 0f ? descriptorAreaCm : (tmpl.AreaRangeCm > 0 ? tmpl.AreaRangeCm : 350f),
                150f,
                1200f);

            SkillAreaSpec area;
            if (category == SkillCategory.DefenseBlock)
            {
                area = new SkillAreaSpec(SkillAreaShape.SingleTarget, 0f, 0f, 1);
            }
            else if (isGroundTargeted)
            {
                area = new SkillAreaSpec(SkillAreaShape.Circle, groundRadiusCm, 0f, 6, OnTarget: false, GroundTargeted: true);
            }
            else if (category == SkillCategory.Projectile)
            {
                area = descriptorAreaCm > 0f
                    ? new SkillAreaSpec(SkillAreaShape.Circle, Math.Clamp(descriptorAreaCm, 150f, 1200f), 0f, 5, OnTarget: true,
                        ProjectileSpeedCmPerSec: tmpl.ProjectileSpeed > 0f ? tmpl.ProjectileSpeed : 3600f)
                    : new SkillAreaSpec(SkillAreaShape.SingleTarget, rangeCm, 0f, 1, ProjectileSpeedCmPerSec: tmpl.ProjectileSpeed > 0f ? tmpl.ProjectileSpeed : 3600f);
            }
            else if (!isRanged && !isDash && tmpl.ConeAngleDeg > 0f &&
                     (category is SkillCategory.AoECleave or SkillCategory.BasicAttack or SkillCategory.ActiveSkill))
            {
                // Melee cone geometry from skills.json area_range_cm + cone_angle_deg
                // (e.g. Greatsword basics 300cm/160deg, Valiant Brawl 250cm/180deg). Melee rows without
                // cone_angle_deg (bare area_range_cm often mirrors range) stay single-target / default cleave.
                float meleeAreaCm = Math.Min(tmpl.AreaRangeCm > 0 ? tmpl.AreaRangeCm : rangeCm, Math.Max(250, rangeCm + 100));
                area = new SkillAreaSpec(SkillAreaShape.Arc, meleeAreaCm, Math.Clamp(tmpl.ConeAngleDeg, 30f, 360f), 3);
            }
            else if (category == SkillCategory.AoECleave)
            {
                area = new SkillAreaSpec(SkillAreaShape.Arc, Math.Min(rangeCm, 450), 150f, 3);
            }
            else
            {
                area = new SkillAreaSpec(SkillAreaShape.SingleTarget, rangeCm, 0f, 1, ProjectileSpeedCmPerSec: tmpl.ProjectileSpeed > 0f ? tmpl.ProjectileSpeed : 0f);
            }

            List<SkillEffectSpec> effects = BuildHydratedEffects(eff, isDefense, isDash, isHeal, catalog);

            // Numbered Call_Child chains (e.g. Staff Firecombo CallChild1..10) land one hit per bomb after the
            // initial direct hit, staggered by CombatMath.MultiHitStaggerMs. TODO: verify multi-hit count live.
            int serialChildHits = SkillCatalogResolver.CountSerialChildHits(eff);
            int hitCount = isDefense ? 0 : (serialChildHits > 0 ? 1 + serialChildHits : 1);

            int baseDmg = Math.Max(40, (int)MathF.Round(100f * (eff is { DamageMultiplier: > 0.1f } ? eff.DamageMultiplier : 1.0f)));
            var def = new SkillDefinition(
                Name: !string.IsNullOrWhiteSpace(tmpl.DisplayName) ? tmpl.DisplayName : (tmpl.NameKey ?? $"Skill_{skillId}"),
                SkillHash: wireHash,
                ParentSkillId: setRow is { WireSkillHash: > 0 } ? unchecked((uint)setRow.WireSkillHash) : wireHash,
                EffectId: ResolvePrimaryEffectId(eff, wireHash),
                WeaponSlot: isRanged ? 1 : 0,
                Category: category,
                RangeCm: rangeCm,
                MpCost: Math.Max(tmpl.ManaCost, eff?.MpCost ?? 0),
                StaminaCost: eff?.StaminaCost ?? (isDefense ? 60 : 0),
                CooldownMs: Math.Max(tmpl.CooldownMs, eff?.CooldownMs ?? 0),
                CooldownFeatureId: 0,
                HitCount: hitCount,
                PerHitDamage: isDefense || isHeal ? 0 : baseDmg,
                ImpactDelayMs: hitFrameMs > 0 ? hitFrameMs : 200,
                HitTimeMs: hitTimeMs > 0 ? hitTimeMs : 450,
                TimerA: timerAMs > 0 ? timerAMs : (castMs > 0 ? castMs : 900),
                TimerB: 1350,
                ReactionFlags: 118,
                AnimationLockMs: animMs > 0 ? animMs : 800,
                Area: area,
                Effects: effects);

            _byHash[wireHash] = def;
            if (!string.IsNullOrWhiteSpace(tmpl.NameKey))
            {
                _byNameKey[tmpl.NameKey] = def;
            }

            if (!string.IsNullOrWhiteSpace(weapon))
            {
                List<SkillDefinition> weaponList = _byWeapon.GetOrAdd(weapon, _ => []);
                lock (weaponList)
                {
                    weaponList.Add(def);
                }
            }

            hydratedSkills++;
        }

        // 2. Link SkillSet weapon bindings (1,171 rows across all 10 weapons) & next_skill_id combo chains
        if (catalog.SkillSets is not null)
        {
            foreach (SkillSetEntity ss in catalog.SkillSets)
            {
                if (ss.WireSkillHash <= 0)
                {
                    continue;
                }

                uint setWireHash = unchecked((uint)ss.WireSkillHash);
                if (TryGetDefinitionByNameKey(ss.SkillIdKey, out SkillDefinition? matched) && matched is not null)
                {
                    _byHash.TryAdd(setWireHash, matched);
                    string weapon = NormalizeWeaponName(ss.WeaponCategory);
                    if (!string.IsNullOrWhiteSpace(weapon))
                    {
                        List<SkillDefinition> weaponList = _byWeapon.GetOrAdd(weapon, _ => []);
                        lock (weaponList)
                        {
                            if (weaponList.All(x => x.SkillHash != matched.SkillHash))
                            {
                                weaponList.Add(matched);
                            }
                        }
                    }

                    if (TryGetDefinitionByNameKey(ss.NextSkillId, out SkillDefinition? nextDef) &&
                        nextDef is not null &&
                        nextDef.SkillHash != matched.SkillHash)
                    {
                        AddChainLink(matched.SkillHash, nextDef.SkillHash);
                        hydratedCombos++;
                    }

                    hydratedBindings++;
                }
            }
        }

        // 3. Link SkillSetCombos (960 combo chains from ClientXml/SkillSet)
        if (catalog.SkillSetCombos is not null)
        {
            foreach (SkillSetComboMetadata combo in catalog.SkillSetCombos.Values)
            {
                if (combo.ComboSkillIds.Count < 2)
                {
                    continue;
                }

                for (int i = 0; i < combo.ComboSkillIds.Count - 1; i++)
                {
                    if (TryGetDefinitionByNameKey(combo.ComboSkillIds[i], out SkillDefinition? prevDef) && prevDef is not null &&
                        TryGetDefinitionByNameKey(combo.ComboSkillIds[i + 1], out SkillDefinition? nextDef) && nextDef is not null &&
                        prevDef.SkillHash != nextDef.SkillHash)
                    {
                        AddChainLink(prevDef.SkillHash, nextDef.SkillHash);
                        hydratedCombos++;
                    }
                }
            }
        }

        _hydratedCatalogSkills = hydratedSkills;
        _hydratedWeaponBindings = hydratedBindings;
        _hydratedComboLinks = hydratedCombos;
        return (hydratedSkills, hydratedBindings, hydratedCombos);
    }

    private void AddChainLink(uint prevHash, uint nextHash)
    {
        List<uint> list = _chainFollowUps.GetOrAdd(prevHash, _ => []);
        lock (list)
        {
            if (!list.Contains(nextHash))
            {
                list.Add(nextHash);
            }
        }
    }

    private static string NormalizeWeaponName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        string s = raw.Trim();
        switch (s.ToLowerInvariant())
        {
            case "greatsword":
            case "sword2h":
            case "sw2":
                return "Greatsword";
            case "longbow":
            case "bow":
            case "bo":
                return "Longbow";
            case "crossbow":
            case "cr":
                return "Crossbow";
            case "dagger":
            case "da":
                return "Dagger";
            case "staff":
            case "st":
                return "Staff";
            case "wand":
            case "wa":
                return "Wand";
            case "spear":
            case "sp":
                return "Spear";
            case "orb":
                return "Orb";
            case "gauntlet":
            case "gt":
                return "Gauntlet";
            case "sword":
                return "Sword";
        }

        // Compound strings (SkillSet ids / name keys): check Crossbow before Bow and Greatsword before Sword.
        if (s.Contains("SW2", StringComparison.OrdinalIgnoreCase) || s.Contains("Sword2h", StringComparison.OrdinalIgnoreCase) || s.Contains("Greatsword", StringComparison.OrdinalIgnoreCase)) return "Greatsword";
        if (s.Contains("Crossbow", StringComparison.OrdinalIgnoreCase) || s.Contains("CR_", StringComparison.OrdinalIgnoreCase)) return "Crossbow";
        if (s.Contains("Bow", StringComparison.OrdinalIgnoreCase) || s.Contains("BO_", StringComparison.OrdinalIgnoreCase)) return "Longbow";
        if (s.Contains("Dagger", StringComparison.OrdinalIgnoreCase) || s.Contains("DA_", StringComparison.OrdinalIgnoreCase)) return "Dagger";
        if (s.Contains("Staff", StringComparison.OrdinalIgnoreCase) || s.Contains("ST_", StringComparison.OrdinalIgnoreCase)) return "Staff";
        if (s.Contains("Wand", StringComparison.OrdinalIgnoreCase) || s.Contains("WA_", StringComparison.OrdinalIgnoreCase)) return "Wand";
        if (s.Contains("Spear", StringComparison.OrdinalIgnoreCase) || s.Contains("SP_", StringComparison.OrdinalIgnoreCase)) return "Spear";
        if (s.Contains("ORB", StringComparison.OrdinalIgnoreCase)) return "Orb";
        if (s.Contains("Gauntlet", StringComparison.OrdinalIgnoreCase) || s.Contains("GT_", StringComparison.OrdinalIgnoreCase)) return "Gauntlet";
        if (s.Contains("Sword", StringComparison.OrdinalIgnoreCase) || s.Contains("SW_", StringComparison.OrdinalIgnoreCase)) return "Sword";
        return s;
    }

    private static bool IsRangedWeapon(string weapon) =>
        weapon is "Longbow" or "Crossbow" or "Staff" or "Wand" or "Orb";

    private static bool IsCleaveWeapon(string weapon) =>
        weapon is "Greatsword" or "Spear" or "Sword";

    private static (int CastMs, int HitFrameMs, int AnimMs, int TimerAMs, int HitTimeMs) ReadTimings(string? skillJson, string? effectJson)
    {
        int cast = 0, hitFrame = 0, anim = 0, timerA = 0, hitTime = 0;
        MergeJsonTimings(effectJson, ref cast, ref hitFrame, ref anim, ref timerA, ref hitTime);
        MergeJsonTimings(skillJson, ref cast, ref hitFrame, ref anim, ref timerA, ref hitTime);
        return (cast, hitFrame, anim, timerA, hitTime);
    }

    private static void MergeJsonTimings(string? json, ref int cast, ref int hitFrame, ref int anim, ref int timerA, ref int hitTime)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Length < 4) return;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            if (cast <= 0 && root.TryGetProperty("cast_time_ms", out JsonElement e1) && e1.TryGetInt32(out int v1) && v1 > 0) cast = v1;
            if (hitFrame <= 0 && root.TryGetProperty("hit_frame_ms", out JsonElement e2) && e2.TryGetInt32(out int v2) && v2 > 0) hitFrame = v2;
            if (anim <= 0 && root.TryGetProperty("animation_duration_ms", out JsonElement e3) && e3.TryGetInt32(out int v3) && v3 > 0) anim = v3;
            if (timerA <= 0 && root.TryGetProperty("timer_a_ms", out JsonElement e4) && e4.TryGetInt32(out int v4) && v4 > 0) timerA = v4;
            if (hitTime <= 0 && root.TryGetProperty("hit_time_ms", out JsonElement e5) && e5.TryGetInt32(out int v5) && v5 > 0) hitTime = v5;
        }
        catch
        {
            // Ignore malformed JSON fragments
        }
    }

    /// <summary>
    /// Verified retail rule (handler 0x12344A7F): <c>SkillHitEffectNotify.effect_id</c> = <c>2 *</c> the
    /// <c>TLEffectProperty.json</c> uid of the skill's primary <c>Direct_Damage</c> descriptor. Prefer the
    /// <c>*_DD_Hero</c> descriptor, then the catalog <c>primary_effect_key</c> descriptor, then the first damaging
    /// descriptor. Falls back to the full variant wire hash (<c>2 * half skill id</c>) when no descriptor exists.
    /// </summary>
    private static uint ResolvePrimaryEffectId(SkillEffectEntity? effect, uint halfSkillId)
    {
        uint fallback = unchecked(halfSkillId * 2u);
        IReadOnlyList<SkillEffectDescriptor>? descriptors = effect?.Effects;
        if (descriptors is not { Count: > 0 })
        {
            return fallback;
        }

        SkillEffectDescriptor? chosen = null;
        foreach (SkillEffectDescriptor descriptor in descriptors)
        {
            if (descriptor.IsDirectDamage && descriptor.Uid > 0 && descriptor.Potency > 0f &&
                descriptor.Key.EndsWith("_Hero", StringComparison.OrdinalIgnoreCase))
            {
                chosen = descriptor;
                break;
            }
        }

        if (chosen is null && !string.IsNullOrWhiteSpace(effect!.PrimaryEffectKey))
        {
            foreach (SkillEffectDescriptor descriptor in descriptors)
            {
                if (descriptor.IsDirectDamage && descriptor.Uid > 0 && descriptor.Potency > 0f &&
                    string.Equals(descriptor.Key, effect.PrimaryEffectKey, StringComparison.OrdinalIgnoreCase))
                {
                    chosen = descriptor;
                    break;
                }
            }
        }

        if (chosen is null)
        {
            foreach (SkillEffectDescriptor descriptor in descriptors)
            {
                if (descriptor.IsDirectDamage && descriptor.Uid > 0 && descriptor.Potency > 0f)
                {
                    chosen = descriptor;
                    break;
                }
            }
        }

        if (chosen is null)
        {
            foreach (SkillEffectDescriptor descriptor in descriptors)
            {
                if (descriptor.IsDirectDamage && descriptor.Uid > 0)
                {
                    chosen = descriptor;
                    break;
                }
            }
        }

        return chosen is not null ? unchecked((uint)chosen.Uid * 2u) : fallback;
    }

    /// <summary>
    /// Builds the executable non-damage effect list for a hydrated catalog skill directly from its linked
    /// <see cref="SkillEffectEntity.Effects"/> descriptors and the authoritative <c>abnormals.json</c> templates.
    /// </summary>
    private static List<SkillEffectSpec> BuildHydratedEffects(
        SkillEffectEntity? eff,
        bool isDefense,
        bool isDash,
        bool isHeal,
        WorldTemplateCatalog catalog)
    {
        List<SkillEffectSpec> effects = [];
        if (isDefense)
        {
            effects.Add(new SkillEffectSpec(SkillEffectKind.DefenseGuard, DurationMs: 2500));
        }
        if (isDash)
        {
            effects.Add(new SkillEffectSpec(SkillEffectKind.Dash, Magnitude: eff?.DashDistanceCm > 0 ? eff.DashDistanceCm : 1000));
        }

        bool hasHealDescriptor = false;
        if (eff?.Effects is { Count: > 0 } descriptors)
        {
            foreach (SkillEffectDescriptor descriptor in descriptors)
            {
                string lowerKey = descriptor.Key.ToLowerInvariant();
                if (descriptor.IsHeal)
                {
                    hasHealDescriptor = true;
                    int magnitude = descriptor.FlatAmount > 0.0f
                        ? (int)MathF.Round(descriptor.FlatAmount)
                        : (descriptor.Potency > 0.0f ? (int)MathF.Round(descriptor.Potency * 100.0f) : 350);
                    effects.Add(new SkillEffectSpec(SkillEffectKind.HpHeal, Magnitude: Math.Max(50, magnitude)));
                }
                else if (descriptor.IsContinuousDamage)
                {
                    effects.Add(new SkillEffectSpec(SkillEffectKind.DamageOverTime, Magnitude: Math.Max(20, (int)MathF.Round(descriptor.Potency * 100.0f)), DurationMs: 4000));
                }
                else if (descriptor.Group == "Dispel")
                {
                    effects.Add(new SkillEffectSpec(SkillEffectKind.Dispel, DurationMs: 1000));
                }
                else if (descriptor.Group == "forced_movement" || lowerKey.Contains("knockback") || lowerKey.Contains("knockdown"))
                {
                    effects.Add(new SkillEffectSpec(SkillEffectKind.Knockback, DurationMs: 1200));
                }

                if (string.IsNullOrWhiteSpace(descriptor.Abnormal))
                {
                    continue;
                }

                AbnormalTemplateRecord? abnormal = null;
                if (catalog.AbnormalsByName is { Count: > 0 } byName)
                {
                    byName.TryGetValue(descriptor.Abnormal, out abnormal);
                }
                SkillEffectKind? mapped = MapAbnormalToEffectKind(descriptor, abnormal);
                if (mapped is { } kind)
                {
                    int durationMs = kind switch
                    {
                        SkillEffectKind.AttackUp or SkillEffectKind.DefenseUp or SkillEffectKind.DefenseDown or SkillEffectKind.Slow => 6000,
                        SkillEffectKind.DamageOverTime => 4000,
                        _ => 2000
                    };
                    int magnitude = kind is SkillEffectKind.AttackUp or SkillEffectKind.DefenseUp or SkillEffectKind.DefenseDown
                        ? Math.Max(10, (int)MathF.Round(descriptor.Potency > 0 ? descriptor.Potency * 100f : 10f))
                        : 0;
                    effects.Add(new SkillEffectSpec(kind, Magnitude: magnitude, DurationMs: durationMs));
                }
            }
        }

        if (isHeal && !hasHealDescriptor)
        {
            effects.Add(new SkillEffectSpec(SkillEffectKind.HpHeal, Magnitude: 350));
        }

        // Deduplicate by kind, keeping the strongest magnitude / longest duration.
        List<SkillEffectSpec> deduped = [];
        foreach (SkillEffectSpec spec in effects)
        {
            int existingIndex = deduped.FindIndex(e => e.Kind == spec.Kind);
            if (existingIndex < 0)
            {
                deduped.Add(spec);
                continue;
            }

            SkillEffectSpec existing = deduped[existingIndex];
            deduped[existingIndex] = existing with
            {
                Magnitude = Math.Max(existing.Magnitude, spec.Magnitude),
                DurationMs = Math.Max(existing.DurationMs, spec.DurationMs)
            };
        }

        return deduped;
    }

    private static SkillEffectKind? MapAbnormalToEffectKind(SkillEffectDescriptor descriptor, AbnormalTemplateRecord? abnormal)
    {
        string lowerName = ($"{descriptor.Abnormal} {descriptor.Key}").ToLowerInvariant();
        string group = descriptor.Group;
        bool isDebuff = abnormal?.IsDebuff ?? descriptor.Abnormal.Contains("Debuff", StringComparison.OrdinalIgnoreCase) || lowerName.Contains("debuff");
        string modifyGroup = abnormal?.ModifyGroup ?? string.Empty;

        if (isDebuff)
        {
            switch (modifyGroup)
            {
                case "kStun":
                case "kSleep":
                    return SkillEffectKind.Stun;
                case "kPetrification":
                    return SkillEffectKind.Petrify;
                case "kCollide":
                    return SkillEffectKind.Airborne;
                case "kBind":
                    return SkillEffectKind.Bind;
                case "kSilence":
                    return SkillEffectKind.Silence;
                case "kFear":
                    return SkillEffectKind.Fear;
                case "kBlind":
                    return SkillEffectKind.Blind;
            }

            if (abnormal is { DisablesAttack: true, DisablesMove: true })
            {
                return SkillEffectKind.Stun;
            }
            if (abnormal is { DisablesAttack: true })
            {
                return SkillEffectKind.Silence;
            }
            if (abnormal is { DisablesMove: true })
            {
                return SkillEffectKind.Bind;
            }

            if (lowerName.Contains("stun") || lowerName.Contains("shock"))
            {
                return SkillEffectKind.Stun;
            }
            if (lowerName.Contains("bind") || lowerName.Contains("root") || lowerName.Contains("snare"))
            {
                return SkillEffectKind.Bind;
            }
            if (lowerName.Contains("silence"))
            {
                return SkillEffectKind.Silence;
            }
            if (lowerName.Contains("fear"))
            {
                return SkillEffectKind.Fear;
            }
            if (lowerName.Contains("sleep"))
            {
                return SkillEffectKind.Sleep;
            }
            if (lowerName.Contains("slow") || lowerName.Contains("movespeed") || lowerName.Contains("movement"))
            {
                return SkillEffectKind.Slow;
            }
            if (lowerName.Contains("airborne") || lowerName.Contains("knockup") || lowerName.Contains("knock_up"))
            {
                return SkillEffectKind.Airborne;
            }
            if (group is "Adjust_Stat" or "Adjust_Dynamic_Stat")
            {
                return SkillEffectKind.DefenseDown;
            }

            return null;
        }

        // Beneficial abnormal states: heals/shields/buffs.
        if (group == "Instant_Heal")
        {
            return SkillEffectKind.HpHeal;
        }
        if (lowerName.Contains("shield"))
        {
            return SkillEffectKind.Shield;
        }
        if (group is "Adjust_Stat" or "Adjust_Dynamic_Stat")
        {
            if (lowerName.Contains("attack") || lowerName.Contains("damage") || lowerName.Contains("crit") || lowerName.Contains("cost") || lowerName.Contains("haste") || lowerName.Contains("speed"))
            {
                return SkillEffectKind.AttackUp;
            }
            return SkillEffectKind.DefenseUp;
        }

        return null;
    }

    private static SkillDefinitionRegistry CreateDefault()
    {
        var reg = new SkillDefinitionRegistry();

        var gsBasicCleaveArea = new SkillAreaSpec(SkillAreaShape.Arc, RadiusOrLengthCm: 300f, WidthOrAngle: 160f, MaxTargets: 3, OnTarget: false);
        var gsValiantCleaveArea = new SkillAreaSpec(SkillAreaShape.Arc, RadiusOrLengthCm: 250f, WidthOrAngle: 180f, MaxTargets: 3, OnTarget: false);
        var gsCounterArea = new SkillAreaSpec(SkillAreaShape.Circle, RadiusOrLengthCm: 250f, WidthOrAngle: 0f, MaxTargets: 3, OnTarget: false);
        var gsSingleArea = new SkillAreaSpec(SkillAreaShape.SingleTarget, RadiusOrLengthCm: 350f, MaxTargets: 1);
        var bowProjectileArea = new SkillAreaSpec(SkillAreaShape.SingleTarget, RadiusOrLengthCm: 1450f, MaxTargets: 1, ProjectileSpeedCmPerSec: 3600f);
        var bowAoeArea = new SkillAreaSpec(SkillAreaShape.Circle, RadiusOrLengthCm: 400f, MaxTargets: 4, OnTarget: true, ProjectileSpeedCmPerSec: 3600f);

        // --- Greatsword Defense ('Q' Iron Point Parry) ---
        reg.Register(new SkillDefinition(
            Name: "Iron Point Parry",
            SkillHash: 1936926228u,
            ParentSkillId: 1926432504u,
            EffectId: 1909076552u,
            WeaponSlot: 0,
            Category: SkillCategory.DefenseBlock,
            RangeCm: 0,
            MpCost: 0,
            StaminaCost: 60,
            CooldownMs: 2000,
            CooldownFeatureId: 118,
            HitCount: 0,
            PerHitDamage: 0,
            ImpactDelayMs: 0,
            HitTimeMs: 4000,
            TimerA: 4000,
            TimerB: 2000,
            ReactionFlags: 70,
            AnimationLockMs: 650,
            Area: new SkillAreaSpec(SkillAreaShape.SingleTarget, 0f, 0f, 1),
            Effects: [new SkillEffectSpec(SkillEffectKind.DefenseGuard, DurationMs: 2500)]));

        // --- Greatsword 4-Hit LMB Basic Attack Chain (Single-Target) ---
        reg.Register(new SkillDefinition("Greatsword Slash I", 1895908316u, 1897506892u, 1896301532u, 0, SkillCategory.BasicAttack, 350, 0, 0, 860, 0, 1, 82, 230, 520, 1398, 1350, 30, 860, gsBasicCleaveArea, []));
        reg.Register(new SkillDefinition("Greatsword Slash II", 1896825994u, 1897506892u, 1897350784u, 0, SkillCategory.BasicAttack, 350, 0, 0, 990, 0, 1, 104, 140, 438, 1398, 1350, 118, 990, gsBasicCleaveArea, [], ChainPrevHash: 1895908316u));
        reg.Register(new SkillDefinition("Greatsword Slash III", 1896694938u, 1897506892u, 1897219732u, 0, SkillCategory.BasicAttack, 350, 0, 0, 840, 0, 1, 112, 265, 800, 1200, 1350, 162, 840, gsBasicCleaveArea, [], ChainPrevHash: 1896825994u));
        reg.Register(new SkillDefinition("Greatsword Slash IV", 1897088176u, 1897506892u, 1897612968u, 0, SkillCategory.BasicAttack, 350, 0, 0, 870, 0, 1, 96, 140, 520, 1398, 1350, 142, 870, gsBasicCleaveArea, [], ChainPrevHash: 1896694938u));

        // --- Secondary / Longbow 3-Hit LMB Basic Attack Chain ---
        reg.Register(new SkillDefinition("Longbow Shot I", 1895103854u, 1895118858u, 1894972782u, 1, SkillCategory.BasicAttack, 1450, 0, 0, 820, 0, 1, 126, 160, 480, 1188, 1350, 140, 820, bowProjectileArea, []));
        reg.Register(new SkillDefinition("Longbow Shot II", 1895046634u, 1895118858u, 1891463244u, 1, SkillCategory.BasicAttack, 1450, 0, 0, 780, 0, 1, 140, 150, 460, 930, 1350, 52, 780, bowProjectileArea, [], ChainPrevHash: 1895103854u));
        reg.Register(new SkillDefinition("Longbow Shot III", 1894915604u, 1895118858u, 1891332288u, 1, SkillCategory.BasicAttack, 1450, 0, 0, 960, 0, 1, 164, 170, 520, 1848, 1350, 32, 960, bowProjectileArea, [], ChainPrevHash: 1895046634u));

        // --- Greatsword Active Skills (Tutorial Hotbar) ---
        reg.Register(new SkillDefinition("Valiant Brawl", 1912351328u, 1897769536u, 1910778464u, 0, SkillCategory.ActiveSkill, 350, 34, 0, 6000, 120, 1, 116, 135, 198, 674, 1350, 118, 650, gsValiantCleaveArea, []), addToHotbar: true);
        reg.Register(new SkillDefinition("Precision Dash", 1911937964u, 1898294348u, 1882443436u, 0, SkillCategory.DashGapCloser, 1450, 90, 0, 30000, 122, 1, 108, 160, 220, 944, 1350, 106, 820, gsSingleArea, [new SkillEffectSpec(SkillEffectKind.Dash, Magnitude: 1200)]), addToHotbar: true);
        reg.Register(new SkillDefinition("Stunning Blow", 1911735536u, 1898032096u, 1897039624u, 0, SkillCategory.ActiveSkill, 350, 108, 0, 48000, 124, 1, 146, 170, 444, 1350, 1350, 136, 920, gsSingleArea, [new SkillEffectSpec(SkillEffectKind.Stun, DurationMs: 2000)]), addToHotbar: true);
        reg.Register(new SkillDefinition("Counter Attack", 1934119240u, 1898819232u, 1881267626u, 0, SkillCategory.AoECleave, 350, 164, 0, 24000, 128, 1, 494, 620, 1106, 2024, 1350, 186, 1200, gsCounterArea, []), addToHotbar: true);

        // --- Greatsword Follow-up Chain Variants ---
        reg.Register(new SkillDefinition("Valiant Brawl II", 1912482400u, 1897769536u, 1910778464u, 0, SkillCategory.ActiveSkill, 320, 30, 0, 12000, 120, 1, 116, 135, 198, 810, 1350, 100, 650, gsSingleArea, [], ChainPrevHash: 1912351328u), addToHotbar: true);
        reg.Register(new SkillDefinition("Valiant Brawl Finisher", 1910516320u, 1897769536u, 1905880654u, 0, SkillCategory.ActiveSkill, 320, 45, 0, 18000, 120, 1, 184, 315, 598, 1214, 1350, 124, 920, gsSingleArea, [], ChainPrevHash: 1912482400u), addToHotbar: true);

        // --- Longbow / Secondary Active Skills (Tutorial Stage >= 2) ---
        reg.Register(new SkillDefinition("Decisive Sniping", 1924544902u, 1895119842u, 1894979982u, 1, SkillCategory.Projectile, 1450, 54, 0, 12000, 152, 1, 356, 440, 1014, 2024, 1350, 156, 1200, bowProjectileArea, []), addToHotbar: true);
        reg.Register(new SkillDefinition("Ensnaring Arrow", 1927947934u, 1894858088u, 1927816886u, 1, SkillCategory.Projectile, 1450, 50, 0, 18000, 142, 1, 184, 300, 650, 1350, 1350, 100, 950, bowProjectileArea, [new SkillEffectSpec(SkillEffectKind.Bind, DurationMs: 2000)]), addToHotbar: true);
        reg.Register(new SkillDefinition("Zephyr's Nock", 1929163952u, 1894071908u, 1928650306u, 1, SkillCategory.Projectile, 1450, 62, 0, 12000, 140, 1, 374, 260, 550, 606, 1350, 56, 700, bowProjectileArea, []), addToHotbar: true);
        reg.Register(new SkillDefinition("Strafing", 1891348088u, 1891454478u, 1891149490u, 1, SkillCategory.Projectile, 1450, 254, 0, 30000, 148, 4, 130, 355, 766, 1350, 1350, 176, 1100, bowProjectileArea, []), addToHotbar: true);

        return reg;
    }
}
