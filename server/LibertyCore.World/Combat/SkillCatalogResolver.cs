using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using LibertyCore.Shared.Persistence;

namespace LibertyCore.World.Combat;

/// <summary>
/// Resolves client wire skill hashes to the canonical <c>skills.json</c>/<c>skill_effects.json</c> rows.
/// Retail wire IDs are not the catalog keys:
///  - SkillSet <c>wire_skill_hash</c> = 2 * complex_guid (base skill ID shown in 0x12346878 field #1)
///  - TLSkill variant wire hash       = 2 * TLSkill.UID (value in 0x12346878 field #2, sent by the client)
/// The catalog is keyed by TLSkill.UID, so base hashes are resolved through <see cref="WorldTemplateCatalog.SkillHashAliases"/>
/// (built from <c>skill_sets.json</c> <c>skill_id_key</c> → <c>skills.json</c> <c>name_key</c>).
/// </summary>
public static class SkillCatalogResolver
{
    private static readonly ConcurrentDictionary<int, SkillEffectEntity> s_descriptorFallbacks = new();
    private static readonly ConditionalWeakTable<WorldTemplateCatalog, CatalogNameIndex> s_nameIndexes = new();

    private sealed class CatalogNameIndex
    {
        public Dictionary<string, int> ByName { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, int> VariantDonorByStem { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private static CatalogNameIndex GetNameIndex(
        WorldTemplateCatalog catalog,
        IReadOnlyDictionary<int, SkillTemplateEntity> skills,
        IReadOnlyDictionary<int, SkillEffectEntity> effects) =>
        s_nameIndexes.GetValue(catalog, _ =>
        {
            var index = new CatalogNameIndex();
            foreach (KeyValuePair<int, SkillTemplateEntity> kv in skills)
            {
                string name = kv.Value.NameKey;
                if (string.IsNullOrWhiteSpace(name))
                {
                    continue;
                }

                if (!index.ByName.TryGetValue(name, out int existingId) || kv.Key < existingId)
                {
                    index.ByName[name] = kv.Key;
                }
            }

            foreach (KeyValuePair<int, SkillTemplateEntity> kv in skills)
            {
                string name = kv.Value.NameKey;
                if (string.IsNullOrWhiteSpace(name) ||
                    !effects.TryGetValue(kv.Key, out SkillEffectEntity? eff) ||
                    eff.Effects is not { Count: > 0 } descriptors ||
                    !descriptors.Any(d => d.IsDirectDamage && d.Potency > 0f))
                {
                    continue;
                }

                int cut = name.LastIndexOf('_');
                if (cut <= 0 || !IsVariantTail(name[(cut + 1)..]))
                {
                    continue;
                }

                string stem = name[..cut];
                if (!index.VariantDonorByStem.TryGetValue(stem, out int donorId) ||
                    name.Length < skills[donorId].NameKey.Length)
                {
                    index.VariantDonorByStem[stem] = kv.Key;
                }
            }

            return index;
        });

    public static bool TryResolveTemplate(
        WorldTemplateCatalog? catalog,
        uint skillHash,
        uint parentSkillId,
        out SkillTemplateEntity? template)
    {
        template = null;
        IReadOnlyDictionary<int, SkillTemplateEntity>? map = catalog?.Skills;
        if (catalog is null || map is not { Count: > 0 })
        {
            return false;
        }

        if (TryLookup(map, catalog, skillHash, out template))
        {
            return true;
        }

        if (parentSkillId != 0u && parentSkillId != skillHash && TryLookup(map, catalog, parentSkillId, out template))
        {
            return true;
        }

        return false;
    }

    public static bool TryResolveEffect(
        WorldTemplateCatalog? catalog,
        uint skillHash,
        uint parentSkillId,
        out SkillEffectEntity? effect)
    {
        effect = null;
        IReadOnlyDictionary<int, SkillEffectEntity>? map = catalog?.SkillEffects;
        if (catalog is null || map is not { Count: > 0 })
        {
            return false;
        }

        bool found = TryLookup(map, catalog, skillHash, out effect) ||
            (parentSkillId != 0u && parentSkillId != skillHash && TryLookup(map, catalog, parentSkillId, out effect));
        if (found && effect is not null)
        {
            ApplyDescriptorFallback(catalog, effect);
        }

        return found;
    }

    /// <summary>
    /// Some catalog rows (e.g. <c>WP_ST_S_WideAreaAttack_Hero_1</c>, the Staff kButton01 target-area nuke) have no
    /// effect descriptors of their own in <c>skill_effects.json</c>, so the primary hit effect id and cast effects were
    /// lost. When a row has zero descriptors, borrow them from the closest ancestor row whose <c>name_key</c> is a
    /// <c>_</c>-bounded prefix with descriptors (e.g. <c>WP_ST_S_WideAreaAttack_Hero_1</c> → <c>WP_ST_S_WideAreaAttack</c>).
    /// TODO: verify borrowed descriptors per skill once a live hit confirms them.
    /// </summary>
    private static void ApplyDescriptorFallback(WorldTemplateCatalog catalog, SkillEffectEntity effect)
    {
        if (effect.Effects is { Count: > 0 } || effect.SkillId <= 0)
        {
            return;
        }

        SkillEffectEntity donor = s_descriptorFallbacks.GetOrAdd(effect.SkillId, static (id, cat) => ResolveDescriptorFallback(cat, id), catalog);
        if (!ReferenceEquals(donor, effect) && donor.Effects is { Count: > 0 })
        {
            effect.Effects = donor.Effects;
            if (string.IsNullOrWhiteSpace(effect.PrimaryEffectKey))
            {
                effect.PrimaryEffectKey = donor.PrimaryEffectKey;
            }
        }
    }

    private static SkillEffectEntity ResolveDescriptorFallback(WorldTemplateCatalog catalog, int skillId)
    {
        if (catalog.Skills is not { Count: > 0 } skills ||
            catalog.SkillEffects is not { Count: > 0 } effects ||
            !skills.TryGetValue(skillId, out SkillTemplateEntity? tmpl) ||
            string.IsNullOrWhiteSpace(tmpl.NameKey))
        {
            return new SkillEffectEntity();
        }

        CatalogNameIndex index = GetNameIndex(catalog, skills, effects);

        // 1. Explicit base effect key link when present (e.g. WP_ST_S_WideAreaDebuffAttack_Hero -> WP_ST_S_WideAreaDebuffAttack).
        if (!string.IsNullOrWhiteSpace(tmpl.BaseEffectKey) &&
            index.ByName.TryGetValue(tmpl.BaseEffectKey, out int baseId) &&
            baseId != skillId &&
            effects.TryGetValue(baseId, out SkillEffectEntity? baseDonor) &&
            baseDonor.Effects is { Count: > 0 })
        {
            return baseDonor;
        }

        // 2. Closest underscore-prefix ancestor row with descriptors.
        string key = tmpl.NameKey;
        while (true)
        {
            int cut = key.LastIndexOf('_');
            if (cut <= 0)
            {
                break;
            }

            key = key[..cut];
            if (index.ByName.TryGetValue(key, out int ancestorId) &&
                ancestorId != skillId &&
                effects.TryGetValue(ancestorId, out SkillEffectEntity? donor) &&
                donor.Effects is { Count: > 0 })
            {
                return donor;
            }
        }

        // 3. Same-family sibling that differs only in a trailing variant token (e.g. WP_ST_S_CP_BasicAttack_2 ->
        // WP_ST_S_CP_BasicAttack_1). Both rows must end in an exact variant tail so unrelated families are never borrowed.
        int lastCut = tmpl.NameKey.LastIndexOf('_');
        if (lastCut > 0 && IsVariantTail(tmpl.NameKey[(lastCut + 1)..]))
        {
            string stem = tmpl.NameKey[..lastCut];
            if (index.VariantDonorByStem.TryGetValue(stem, out int siblingId) &&
                siblingId != skillId &&
                effects.TryGetValue(siblingId, out SkillEffectEntity? sibling) &&
                sibling.Effects is { Count: > 0 })
            {
                return sibling;
            }
        }

        return new SkillEffectEntity();
    }

    private static bool IsVariantTail(string tail)
    {
        if (tail.Length == 0)
        {
            return false;
        }

        if (tail.All(char.IsDigit))
        {
            return true;
        }

        // Exact variant tokens only (plus optional digits): words like MoveSkillEvasion, AddShot or Bomb are not tails.
        return IsPrefixPlusDigits(tail, "Hero", requireDigit: false) ||
            IsPrefixPlusDigits(tail, "trait", requireDigit: true) ||
            IsPrefixPlusDigits(tail, "Add", requireDigit: true) ||
            IsPrefixPlusDigits(tail, "Rare", requireDigit: false) ||
            IsPrefixPlusDigits(tail, "Legend", requireDigit: false) ||
            IsPrefixPlusDigits(tail, "Special", requireDigit: false) ||
            IsPrefixPlusDigits(tail, "Mastery", requireDigit: false);
    }

    private static bool IsPrefixPlusDigits(string tail, string prefix, bool requireDigit)
    {
        if (!tail.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string suffix = tail[prefix.Length..];
        if (suffix.Length == 0)
        {
            return !requireDigit;
        }

        return suffix.All(char.IsDigit);
    }

    /// <summary>
    /// Counts numbered <c>Call_Child</c> bomb descriptors (e.g. Staff Firecombo <c>CallChild1..10</c>).
    /// Returns 0 for normal single-hit skills.
    /// </summary>
    public static int CountSerialChildHits(SkillEffectEntity? effect)
    {
        if (effect?.Effects is not { Count: > 0 } descriptors)
        {
            return 0;
        }

        int count = 0;
        foreach (SkillEffectDescriptor descriptor in descriptors)
        {
            if (!string.Equals(descriptor.Group, "Call_Child", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            int index = descriptor.Key.LastIndexOf("CallChild", StringComparison.OrdinalIgnoreCase);
            int digitPos = index + "CallChild".Length;
            if (index >= 0 && digitPos < descriptor.Key.Length && char.IsDigit(descriptor.Key[digitPos]))
            {
                count++;
            }
        }

        return count;
    }

    /// <summary>
    /// Resolves a SkillSet base wire hash (<c>2 * complex_guid</c>, shown as bar entry SkillId) to the variant wire hash
    /// the client actually casts (<c>2 * TLSkill.UID</c>, shown as bar entry field #2). Verified against retail GS/Longbow
    /// captures (e.g. 1897769536 -> 1912351328). Returns <paramref name="baseWireHash"/> when the skill is unknown.
    /// </summary>
    public static uint ResolveVariantWireHash(WorldTemplateCatalog? catalog, uint baseWireHash)
    {
        if (baseWireHash == 0u ||
            catalog?.SkillSets is not { Count: > 0 } sets ||
            catalog.Skills is not { Count: > 0 } skills)
        {
            return baseWireHash;
        }

        foreach (SkillSetEntity entry in sets)
        {
            if (entry.WireSkillHash <= 0 ||
                unchecked((uint)entry.WireSkillHash) != baseWireHash ||
                string.IsNullOrWhiteSpace(entry.SkillIdKey))
            {
                continue;
            }

            // Skip rows whose SkillIdKey has no catalog skill (trait/passive rows without a TLSkill entry).
            SkillTemplateEntity? match = FindSkillByNameKey(skills, entry.SkillIdKey);
            if (match is not null && match.SkillId > 0)
            {
                return unchecked((uint)match.SkillId * 2u);
            }
        }

        return baseWireHash;
    }

    /// <summary>
    /// Normalizes a SkillSet <c>skill_id_key</c> for lookup against <c>skills.json</c> <c>name_key</c>.
    /// Some SkillSet rows store the key with a <c>SkillSet_</c> prefix (e.g. <c>SkillSet_WP_CR_CR_S_RapidShot</c>,
    /// <c>SkillSet_WP_ORB_Active_OrbSummon</c>, <c>SkillSet_WP_WA_GR_S_CurseBurst</c>) while the catalog stores the bare key.
    /// </summary>
    public static string NormalizeSkillIdKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return string.Empty;
        }

        string trimmed = key.Trim();
        const string prefix = "SkillSet_";
        if (trimmed.Length > prefix.Length && trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return trimmed[prefix.Length..];
        }

        return trimmed;
    }

    /// <summary>
    /// Enumerates deterministic lookup candidates for a SkillSet <c>skill_id_key</c> against <c>skills.json</c>
    /// <c>name_key</c>: the trimmed raw key, the <c>SkillSet_</c>-stripped key, the Gauntlet passive spelling
    /// (<c>WP_GT_Passive_X</c> → <c>WP_GT_X</c>), and the Crossbow off-hand spellings
    /// (<c>WP_CR_D_WeakPointShot</c> → <c>WP_CR_CR_D_WeakPointShot</c>, <c>WP_CR_S_GhostWalk</c> → <c>WP_CR_GhostWalk</c>).
    /// </summary>
    public static IEnumerable<string> EnumerateSkillKeyCandidates(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            yield break;
        }

        string trimmed = key.Trim();
        yield return trimmed;

        string normalized = NormalizeSkillIdKey(trimmed);
        if (!normalized.Equals(trimmed, StringComparison.OrdinalIgnoreCase))
        {
            yield return normalized;
        }

        if (normalized.Contains("_Passive_", StringComparison.OrdinalIgnoreCase))
        {
            yield return normalized.Replace("_Passive_", "_", StringComparison.OrdinalIgnoreCase);
        }

        const string crossbowPrefix = "WP_CR_";
        if (normalized.StartsWith(crossbowPrefix + "S_", StringComparison.OrdinalIgnoreCase) ||
            normalized.StartsWith(crossbowPrefix + "D_", StringComparison.OrdinalIgnoreCase))
        {
            string suffix = normalized[crossbowPrefix.Length..];
            yield return crossbowPrefix + "CR_" + suffix;
            if (suffix.Length > 2)
            {
                yield return crossbowPrefix + suffix[2..];
            }
        }
    }

    private static SkillTemplateEntity? FindSkillByNameKey(
        IReadOnlyDictionary<int, SkillTemplateEntity> skills,
        string key)
    {
        string[] candidates = EnumerateSkillKeyCandidates(key).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (candidates.Length == 0)
        {
            return null;
        }

        foreach (KeyValuePair<int, SkillTemplateEntity> kv in skills)
        {
            if (kv.Key <= 0 || string.IsNullOrWhiteSpace(kv.Value.NameKey))
            {
                continue;
            }

            foreach (string candidate in candidates)
            {
                if (string.Equals(kv.Value.NameKey, candidate, StringComparison.OrdinalIgnoreCase))
                {
                    return kv.Value;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Cursor ground-target mode (target-area cast): the client picks a ground point (cast #8 target_position) and the
    /// server resolves hits around that point, never snapping to a mob. Data-backed rule: the catalog
    /// <c>valid_range_key</c> must be a <c>TargetAreaRange</c> selector AND the skill must either use a positional
    /// target base (<c>kPos</c>/<c>kNonFighterTargetPos</c>) or carry a real <c>Call_Area</c>/<c>Aoe_Anchored</c>
    /// descriptor with <c>area_cm &gt; 0</c> (e.g. Staff WideAreaAttack/WideAreaDebuff 300cm, Bow DropShot, Wand
    /// HealField). Melee <c>TargetAreaRange_Melee</c> rows, projectiles and target-centered skills stay target-based.
    /// </summary>
    public static bool IsCursorGroundTargeted(SkillTemplateEntity? template, SkillEffectEntity? effect)
    {
        if (template is null ||
            string.IsNullOrWhiteSpace(template.ValidRangeKey) ||
            !template.ValidRangeKey.Contains("TargetAreaRange", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.Equals(template.TargetBase, "kPos", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(template.TargetBase, "kNonFighterTargetPos", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return effect?.Effects is { Count: > 0 } descriptors &&
            descriptors.Any(d => d.AreaRangeCm > 0f &&
                (string.Equals(d.Group, "Call_Area", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(d.Group, "Aoe_Anchored", StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>
    /// Weapon-affinity rule: a skill may only be cast while wielding the weapon type that owns it.
    /// Returns true when the skill has no catalog weapon type (non-weapon skill) or it matches
    /// <paramref name="activeWeaponCategory"/>; false means the cast must be ignored/rejected.
    /// </summary>
    public static bool IsSkillAllowedForWeapon(
        WorldTemplateCatalog? catalog,
        uint skillHash,
        uint parentSkillId,
        string activeWeaponCategory)
    {
        if (string.IsNullOrWhiteSpace(activeWeaponCategory))
        {
            return true;
        }

        if (!TryResolveTemplate(catalog, skillHash, parentSkillId, out SkillTemplateEntity? tpl) ||
            tpl is null ||
            string.IsNullOrWhiteSpace(tpl.WeaponType))
        {
            return true;
        }

        return tpl.WeaponType.Equals(activeWeaponCategory, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Returns the canonical catalog skill ID (TLSkill UID) for a wire hash, or 0 when unknown.</summary>
    public static int ResolveCatalogId(WorldTemplateCatalog? catalog, uint wireHash)
    {
        if (catalog is null || wireHash == 0u)
        {
            return 0;
        }

        int direct = unchecked((int)wireHash);
        if (catalog.Skills.ContainsKey(direct))
        {
            return direct;
        }

        if (catalog.SkillHashAliases is { Count: > 0 } aliases && aliases.TryGetValue(wireHash, out int aliased))
        {
            return aliased;
        }

        if ((wireHash & 1u) == 0u)
        {
            int half = unchecked((int)(wireHash >> 1));
            if (catalog.Skills.ContainsKey(half))
            {
                return half;
            }
        }

        return 0;
    }

    private static bool TryLookup<T>(
        IReadOnlyDictionary<int, T> map,
        WorldTemplateCatalog catalog,
        uint wireHash,
        out T? found)
        where T : class
    {
        found = null;
        if (wireHash == 0u)
        {
            return false;
        }

        // 1. Direct catalog key (some callers pass TLSkill UID or already-resolved ids).
        if (map.TryGetValue(unchecked((int)wireHash), out T? direct) && direct is not null)
        {
            found = direct;
            return true;
        }

        // 2. Alias map (SkillSet base wire hash / TLSkill variant hash -> catalog id).
        if (catalog.SkillHashAliases is { Count: > 0 } aliases &&
            aliases.TryGetValue(wireHash, out int catalogId) &&
            map.TryGetValue(catalogId, out T? aliased) && aliased is not null)
        {
            found = aliased;
            return true;
        }

        // 3. Legacy half-hash fallback (variant wire hash = 2 * TLSkill.UID).
        if ((wireHash & 1u) == 0u &&
            map.TryGetValue(unchecked((int)(wireHash >> 1)), out T? half) && half is not null)
        {
            found = half;
            return true;
        }

        return false;
    }
}
