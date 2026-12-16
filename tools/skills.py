"""Build tools/data/skills.json and tools/data/skill_effects.json from retail DataTable exports.

Reads TLSkill.json, TLSkillOptionalDataForPc.json, TLFormulaParameterNew.json, TLFormulaRangeNew.json,
TLFormulaHeightNew.json, TLEffectProperty.json and TLWeaponCategorySkillSet.json (preferring the
data/probe_out extraction, falling back to data/client_dump/Exports) and resolves:

- Cost / cooldown / stamina formula keys -> numeric level-1 values
- Range / height / area formula keys -> centimetres
- Named TLEffectProperty rows -> per-skill base-kit effect descriptors (group, abnormal, formula, potency)
"""
from __future__ import annotations

import argparse
import os
import re
from pathlib import Path
from typing import Any

from table_utils import (
    compute_skill_timings,
    iter_fmodel_rows,
    normalize_ms,
    parse_trailing_number,
    resolve_repo_root,
    resolve_table_dirs,
    write_json_table,
)

# Weapon categories from TLWeaponCategorySkillSet.json (EWeaponCategory -> LibertyCore weapon_type)
WEAPON_CATEGORY_TO_TYPE = {
    "Sword2h": "Greatsword",
    "Sword": "Sword",
    "Dagger": "Dagger",
    "Bow": "Longbow",
    "Crossbow": "Crossbow",
    "Staff": "Staff",
    "Wand": "Wand",
    "Spear": "Spear",
    "Gauntlet": "Gauntlet",
    "Orb": "Orb",
    "BareHand": "Hand",
}

DEFAULT_WEAPON_ATTACK_RANGE_CM = {
    "Greatsword": 350,
    "Sword": 350,
    "Dagger": 350,
    "Longbow": 1600,
    "Crossbow": 1200,
    "Staff": 1600,
    "Wand": 1400,
    "Spear": 500,
    "Gauntlet": 350,
    "Orb": 1200,
    "Hand": 100,
}

# Tokens that mark specialization / alternate copies of a skill or effect row instead of the base-kit row.
VARIANT_TOKENS = {
    "hero", "rare", "legend", "sp", "pvp", "forboss", "boss", "mastery", "copy", "copy2", "copy1",
    "gear", "nix", "event", "test", "old", "hidden", "npc", "stack", "stack1", "stack2", "stack3",
    "trait", "trait1", "trait2", "trait3", "trait4", "awake", "field", "archboss", "worldboss",
}

# Variant suffixes that can trail a TLSkill row key whose effects use the base skill row name.
SKILL_VARIANT_SUFFIXES = (
    "_Hero", "_Rare", "_Legend", "_SP", "_PvP", "_ForBoss", "_Mastery", "_copy", "_old", "_Test",
)

# TLEffectProperty rows with these groups never contribute combat output on their own.
NO_DAMAGE_GROUPS = {"Pattern", "Conditional_Branch", "Caster_Conditional_Branch", "Call_Child", "Call_Area"}


def _rows(tables: list[Path], filename: str) -> dict[str, dict[str, Any]]:
    for table_dir in tables:
        path = table_dir / filename
        if not path.exists():
            continue
        return {k: v for k, v in iter_fmodel_rows(path) if isinstance(v, dict)}
    return {}


def _strip_enum(value: Any) -> str:
    text = str(value or "")
    return text.split("::")[-1].strip()


def _truthy(value: Any) -> bool:
    if isinstance(value, bool):
        return value
    return str(value).strip().upper() in {"TRUE", "T", "EBOOL::T", "1"}


def _first_formula(parameter_rows: dict[str, dict[str, Any]], key: Any) -> dict[str, Any] | None:
    if not isinstance(key, str) or not key or key == "None":
        return None
    row = parameter_rows.get(key)
    if not isinstance(row, dict):
        return None
    entries = row.get("FormulaParameter") or []
    return entries[0] if entries and isinstance(entries[0], dict) else None


def _resolve_amount(
    raw: Any,
    parameter_rows: dict[str, dict[str, Any]],
    default: float = 0.0,
) -> float:
    if isinstance(raw, (int, float)):
        return float(raw)
    if not isinstance(raw, str) or not raw or raw == "None":
        return default
    if raw.startswith("Common_Constant_"):
        return parse_trailing_number(raw, default)
    formula = _first_formula(parameter_rows, raw)
    if formula is None:
        return parse_trailing_number(raw, default)
    formula_type = _strip_enum(formula.get("formula_type"))
    lo = float(formula.get("min") or 0.0)
    hi = float(formula.get("max") or 0.0)
    if formula_type in {"kAmountFromMinMax", "kAmountFromCostChange", "kAmountFromAttackPowerWithinMinMax"}:
        if lo == hi:
            return lo
        if lo > 0 and hi > 0:
            return round((lo + hi) * 0.5)
        return lo if lo > 0 else hi
    if lo > 0 or hi > 0:
        return lo if lo == hi else round((lo + hi) * 0.5)
    return float(formula.get("tooltip1") or formula.get("add") or default)


def _resolve_range(
    key: Any,
    range_rows: dict[str, dict[str, Any]],
    weapon_range_cm: float,
) -> tuple[int, str]:
    if not isinstance(key, str) or not key or key == "None":
        return 0, ""
    row = range_rows.get(key)
    if not isinstance(row, dict):
        return 0, ""
    entries = row.get("RangeFormula") or []
    if not entries or not isinstance(entries[0], dict):
        return 0, ""
    formula = entries[0]
    formula_type = _strip_enum(formula.get("formula_type"))
    add = float(formula.get("add") or 0.0)
    mul = float(formula.get("mul") or 0.0)
    tooltip1 = float(formula.get("tooltip1") or 0.0)

    if formula_type == "kRangeOfConstant":
        value = add
    elif formula_type in {
        "kRangeFromAttackRange",
        "kRangeFromAttackRangeWithWind",
        "kRangeFromAttackRangeWithChargeDelay",
        "kRangeFromAttackRangeWithWindAndChargeDelay",
    }:
        if mul != 0.0:
            value = add + (weapon_range_cm * (mul / 10000.0))
        elif tooltip1 > 0.0:
            value = add + (weapon_range_cm * (tooltip1 / 100.0))
        else:
            value = add
    elif formula_type == "kRangeFromAuraRadiusModifier":
        value = max(add, mul)
    else:
        if mul != 0.0:
            value = add + (weapon_range_cm * (mul / 10000.0))
        elif tooltip1 > 0.0:
            value = add + (weapon_range_cm * (tooltip1 / 100.0))
        else:
            value = add
    return int(round(max(0.0, value))), formula_type


def _resolve_height(key: Any, height_rows: dict[str, dict[str, Any]]) -> tuple[str, int, int]:
    if not isinstance(key, str) or not key or key == "None":
        return "", 0, 0
    row = height_rows.get(key)
    if not isinstance(row, dict):
        return "", 0, 0
    entries = row.get("HeightFormula") or []
    if not entries or not isinstance(entries[0], dict):
        return "", 0, 0
    formula = entries[0]
    return (
        _strip_enum(formula.get("formula_type")),
        int(round(float(formula.get("min") or 0.0))),
        int(round(float(formula.get("max") or 0.0))),
    )


def infer_weapon_type(name_key: str) -> str:
    upper = name_key.upper()
    if "_SW2_" in upper or "SWORD2H" in upper:
        return "Greatsword"
    if "_SW_" in upper or "_SNS_" in upper:
        return "Sword"
    if "_DA_" in upper or "DAGGER" in upper:
        return "Dagger"
    if "_BO_" in upper or "_BOW_" in upper:
        return "Longbow"
    if "_CR_" in upper or "CROSSBOW" in upper:
        return "Crossbow"
    if "_ST_" in upper or "STAFF" in upper:
        return "Staff"
    if "_WA_" in upper or "WAND" in upper:
        return "Wand"
    if "_SP_" in upper or "SPEAR" in upper:
        return "Spear"
    if "_GT_" in upper or "GAUNTLET" in upper:
        return "Gauntlet"
    if "_ORB_" in upper or "ORBITT" in upper or upper.startswith("WP_ORB_"):
        return "Orb"
    return ""


def infer_effect_type(name_key: str) -> str:
    low = name_key.lower()
    # Note: "charge" is NOT a dash marker (e.g. WP_BO_S_PowerShot_Charge is a charged shot with
    # TLSkill Move_Type=kCanMove; treating it as a dash warped the caster 1600cm to the target).
    if "dash" in low or "rush" in low or "blink" in low:
        return "dash"
    if "counter" in low or "parry" in low or "block" in low or "guard" in low:
        return "defense"
    if "heal" in low or "recover" in low:
        return "heal"
    if "buff" in low or "aura" in low:
        return "buff"
    return "damage"


def _compute_potency(formula_type: str, formula: dict[str, Any] | None) -> tuple[float, float]:
    """Return (potency_multiplier, flat_amount) from a resolved TLFormulaParameterNew level-1 entry."""
    if not formula:
        return 0.0, 0.0
    mul = float(formula.get("mul") or 0.0)
    mul2 = float(formula.get("mul2") or 0.0)
    lo = float(formula.get("min") or 0.0)
    hi = float(formula.get("max") or 0.0)
    tooltip1 = float(formula.get("tooltip1") or 0.0)
    tooltip2 = float(formula.get("tooltip2") or 0.0)

    potency = 0.0
    flat = 0.0
    if formula_type == "kAmountFromMinMax":
        flat = lo if lo == hi else (lo + hi) * 0.5
        potency = flat / 100.0 if flat > 0.0 else 0.0
    elif "AttackPower" in formula_type or formula_type in {
        "kAmountFromTargetHpMax", "kAmountFromTargetHpMaxOrMaxValue", "kAmountFromHpMax",
        "kAmountFromAttackPowerMultiplyTargetHpBP", "kAmountFromAttackPowerMultiplyMoveDistance",
    }:
        if mul > 0.0:
            potency = mul / 10000.0
        elif tooltip1 > 0.0:
            potency = tooltip1 / 100.0
        elif mul2 > 0.0:
            potency = mul2 / 10000.0
    else:
        if tooltip1 > 0.0:
            potency = tooltip1 / 100.0
        elif mul > 0.0:
            potency = mul / 10000.0
        elif lo > 0.0 or hi > 0.0:
            flat = lo if lo == hi else (lo + hi) * 0.5

    if potency > 30.0:
        potency = potency / 100.0
    potency = max(0.0, min(30.0, potency))
    if flat <= 0.0 and tooltip2 > 0.0 and formula_type != "kAmountFromMinMax":
        flat = tooltip2
    return round(potency, 4), round(max(0.0, flat), 2)


def _effect_descriptor(effect_key: str, props: dict[str, Any], parameter_rows: dict[str, dict[str, Any]]) -> dict[str, Any]:
    group = _strip_enum(props.get("Group"))
    abnormal = props.get("Abnormal")
    abnormal = "" if abnormal in (None, "None") else str(abnormal)
    formula_key = props.get("formula_parameter")
    formula_key = "" if formula_key in (None, "None") else str(formula_key)
    formula = _first_formula(parameter_rows, formula_key) if formula_key else None
    formula_type = _strip_enum(formula.get("formula_type")) if formula else ""
    potency, flat_amount = _compute_potency(formula_type, formula)
    descriptor: dict[str, Any] = {
        "key": effect_key,
        "uid": int(props.get("UID") or 0),
        "group": group,
    }
    if abnormal:
        descriptor["abnormal"] = abnormal
    if formula_key:
        descriptor["formula_key"] = formula_key
    if formula_type:
        descriptor["formula_type"] = formula_type
    if potency > 0.0:
        descriptor["potency"] = potency
    if flat_amount > 0.0:
        descriptor["flat_amount"] = flat_amount
    if formula:
        for src, dst in (
            ("min", "min"), ("max", "max"), ("mul", "mul"), ("mul2", "mul2"),
            ("tooltip1", "tooltip1"), ("tooltip2", "tooltip2"),
        ):
            val = formula.get(src)
            if isinstance(val, (int, float)) and val != 0:
                descriptor[dst] = val
    area_base = props.get("area_range_base")
    if isinstance(area_base, (int, float)) and area_base != 0:
        descriptor["area_cm"] = area_base
    proj_speed = props.get("projectile_speed")
    if isinstance(proj_speed, (int, float)) and proj_speed > 0:
        descriptor["projectile_speed"] = proj_speed
    return descriptor


CC_ABNORMAL_KEYWORDS = (
    "stun", "shock", "bind", "root", "snare", "fear", "sleep", "silence", "blind", "petrif",
    "freeze", "knockdown", "knockback", "knockup", "knock_up", "airborne", "pull", "taunt",
    "charm", "slow", "paralyz", "daze", "collide", "grab", "restrain", "immobil", "stagger",
)


def _is_crowd_control_abnormal(name: str) -> bool:
    low = name.lower()
    if low.startswith("abn_directdamage"):
        return False
    return any(keyword in low for keyword in CC_ABNORMAL_KEYWORDS)


def _variant_penalty(effect_key: str, base_key: str) -> int:
    suffix = effect_key[len(base_key):].lower()
    tokens = [t for t in suffix.split("_") if t]
    penalty = 0
    for token in tokens:
        if token in VARIANT_TOKENS or re.fullmatch(r"trait\d*", token) or re.fullmatch(r"t\d+", token):
            penalty += 1
        elif token in {"gear", "stack", "set", "boss"}:
            penalty += 1
    return penalty


def _effect_candidates(skill_key: str, effect_keys: list[str], effect_prefix_index: dict[str, list[str]]) -> tuple[str, list[str]]:
    # 1. Direct prefix match: WP_X_S_Foo -> WP_X_S_Foo_*
    direct = effect_prefix_index.get(skill_key, [])
    if skill_key in effect_prefix_index.get("__exact__", []):
        direct = [skill_key] + direct
    if direct:
        return skill_key, direct

    # 2. Strip a trailing hero/rare/legend suffix (e.g. WP_SW2_S_MainAttack_Hero -> WP_SW2_S_MainAttack_*)
    for suffix in SKILL_VARIANT_SUFFIXES:
        if skill_key.endswith(suffix) and len(skill_key) > len(suffix):
            base = skill_key[: -len(suffix)]
            matches = effect_prefix_index.get(base, [])
            if matches:
                return base, matches
    return skill_key, []


def _select_base_effects(
    skill_key: str,
    base_key: str,
    candidates: list[str],
    descriptor_cache: dict[str, dict[str, Any]],
) -> list[dict[str, Any]]:
    if not candidates:
        return []
    variant_suffix = skill_key[len(base_key):].lower().strip("_") if len(skill_key) > len(base_key) else ""
    scored: list[tuple[int, int, str]] = []
    for key in candidates:
        penalty = _variant_penalty(key, base_key)
        if variant_suffix and key.lower().endswith("_" + variant_suffix.replace("_", "_")):
            penalty = max(0, penalty - 1)
        elif variant_suffix and f"_{variant_suffix}_" in key.lower():
            penalty = max(0, penalty - 1)
        scored.append((penalty, len(key), key))
    scored.sort()
    selected: list[dict[str, Any]] = []
    seen: set[str] = set()
    # Keep base-kit rows (penalty <= 1), capped at 16 descriptors per skill to bound embedded JSON size.
    for penalty, _, key in scored:
        if penalty > 1 and selected:
            continue
        if key in seen:
            continue
        seen.add(key)
        selected.append(descriptor_cache[key])
        if len(selected) >= 16:
            break
    return selected


def build_skills(repo_root: Path) -> tuple[int, int]:
    tables = resolve_table_dirs(repo_root)
    out_dir = repo_root / "tools" / "data"

    skill_rows = _rows(tables, "TLSkill.json")
    optional_rows = _rows(tables, "TLSkillOptionalDataForPc.json")
    parameter_rows = _rows(tables, "TLFormulaParameterNew.json")
    range_rows = _rows(tables, "TLFormulaRangeNew.json")
    height_rows = _rows(tables, "TLFormulaHeightNew.json")
    effect_rows = _rows(tables, "TLEffectProperty.json")
    weapon_category_rows = _rows(tables, "TLWeaponCategorySkillSet.json")

    weapon_ranges = dict(DEFAULT_WEAPON_ATTACK_RANGE_CM)
    for key, row in weapon_category_rows.items():
        weapon_type = WEAPON_CATEGORY_TO_TYPE.get(str(key)) or infer_weapon_type(f"WP_{key}_")
        if not weapon_type:
            continue
        for stat in row.get("DefaultPcStats") or []:
            if not isinstance(stat, dict):
                continue
            if _strip_enum(stat.get("Key")) == "kAttackRangeMainHand":
                value = stat.get("Value")
                if isinstance(value, (int, float)) and value > 0:
                    weapon_ranges[weapon_type] = int(round(value))

    # Pre-resolve every TLEffectProperty row once and build prefix lookup by longest underscore boundary.
    descriptor_cache: dict[str, dict[str, Any]] = {}
    effect_prefix_index: dict[str, list[str]] = {}
    for effect_key in effect_rows:
        descriptor_cache[effect_key] = _effect_descriptor(effect_key, effect_rows[effect_key], parameter_rows)
        # Index by progressively shorter underscore prefixes so WP_SW2_S_BasicAttack_1 matches WP_SW2_S_BasicAttack_1_DD.
        parts = effect_key.split("_")
        for cut in range(2, len(parts)):
            prefix = "_".join(parts[:cut])
            effect_prefix_index.setdefault(prefix, []).append(effect_key)

    skills_by_id: dict[int, dict[str, Any]] = {}
    effects_by_id: dict[int, dict[str, Any]] = {}

    for row_key, props in skill_rows.items():
        if not isinstance(props, dict):
            continue
        uid = int(props.get("UID") or props.get("uid") or 0)
        if uid <= 0:
            continue

        skill_delay = float(props.get("skill_delay") or 0.0)
        hit_delay = float(props.get("hit_delay") or 0.0)
        cast_ms, hit_frame_ms, anim_ms, timer_a_ms, hit_time_ms = compute_skill_timings(skill_delay, hit_delay)

        weapon_type = infer_weapon_type(row_key)
        weapon_range_cm = weapon_ranges.get(weapon_type, 350)

        # Resolve range / height / area formulas against the weapon's default attack range.
        range_cm, range_formula_type = _resolve_range(props.get("valid_range"), range_rows, weapon_range_cm)
        if range_cm <= 0:
            range_raw = parse_trailing_number(props.get("valid_range"), 3.5)
            range_cm = int(round(range_raw * 100.0)) if 0 < range_raw <= 50 else (int(round(range_raw)) if range_raw > 0 else 350)
        area_range_cm, _ = _resolve_range(props.get("area_range"), range_rows, weapon_range_cm)
        area_range_base = props.get("area_range_base")
        if area_range_base is None or not isinstance(area_range_base, (int, float)):
            area_range_base = 0
        area_range_base = int(round(float(area_range_base or 0)))
        height_formula_type, height_min, height_max = _resolve_height(props.get("valid_height"), height_rows)

        opt = optional_rows.get(row_key) or {}
        cooldown_raw = _resolve_amount(opt.get("cooldown_time"), parameter_rows, 0.0)
        cooldown_ms = normalize_ms(cooldown_raw, 0, min_ms=100, max_ms=600000) if cooldown_raw > 0 else 0
        mana_cost = int(round(max(0.0, _resolve_amount(opt.get("cost_consumption"), parameter_rows, 0.0))))
        stamina_cost = int(round(max(0.0, _resolve_amount(opt.get("stamina_consumption"), parameter_rows, 0.0))))
        gcd_raw = parse_trailing_number(opt.get("global_cooldown_time"), 0.4)
        gcd_ms = normalize_ms(gcd_raw, 400, min_ms=200, max_ms=5000) if gcd_raw > 0 else 400

        effect_type = infer_effect_type(row_key)
        dash_distance_cm = max(1050, range_cm) if effect_type == "dash" else 0
        if cooldown_ms <= 0 and "basicattack" in row_key.lower():
            cooldown_ms = cast_ms

        # Linked TLEffectProperty graph rows (base-kit + direct variant rows).
        base_key, candidates = _effect_candidates(row_key, list(effect_rows.keys()), effect_prefix_index)
        selected_effects = _select_base_effects(row_key, base_key, candidates, descriptor_cache)

        direct_damage = [d for d in selected_effects if d.get("group") == "Direct_Damage"]
        dot_effects = [d for d in selected_effects if d.get("group") == "Continuous_Damage"]
        heal_effects = [d for d in selected_effects if d.get("group") == "Instant_Heal"]
        instant_death = [d for d in selected_effects if d.get("group") == "Instant_Death"]
        cc_effects = [
            d for d in selected_effects
            if d.get("abnormal") and _is_crowd_control_abnormal(str(d.get("abnormal", "")))
        ]

        primary_damage = None
        if direct_damage:
            direct_damage.sort(key=lambda d: (
                0 if d["key"].endswith("_DD") or d["key"].split("_")[-1] in {"DD", "DD2"} else 1,
                _variant_penalty(d["key"], base_key),
                len(d["key"]),
            ))
            primary_damage = direct_damage[0]
            # Prefer a potency-bearing row when the first _DD row had no formula.
            if not primary_damage.get("potency"):
                for candidate in direct_damage:
                    if candidate.get("potency"):
                        primary_damage = candidate
                        break

        damage_multiplier = float(primary_damage.get("potency") or 0.0) if primary_damage else 0.0
        if damage_multiplier <= 0.0:
            damage_multiplier = 1.5 if effect_type == "damage" else 1.0

        has_cc = bool(cc_effects)
        skill_record: dict[str, Any] = {
            "skill_id": uid,
            "name_key": row_key,
            "display_name": row_key,
            "weapon_type": weapon_type,
            "mana_cost": mana_cost,
            "cooldown_ms": cooldown_ms,
            "global_cooldown_ms": gcd_ms,
            "cast_time_ms": cast_ms,
            "hit_frame_ms": hit_frame_ms,
            "animation_duration_ms": anim_ms,
            "timer_a_ms": timer_a_ms,
            "hit_time_ms": hit_time_ms,
            "skill_delay_sec": round(skill_delay, 4),
            "hit_delay_sec": round(hit_delay, 4),
            "range_cm": range_cm,
        }
        optional_skill_fields: dict[str, Any] = {
            "stamina_cost": stamina_cost,
            "min_range_cm": 0,
            "skill_category": _strip_enum(props.get("skill_category")),
            "damage_type": _strip_enum(props.get("damage_type")),
            "attack_side": _strip_enum(props.get("attack_side")),
            "target_base": _strip_enum(props.get("target_base")),
            "target_relation": _strip_enum(props.get("skill_target_relation")),
            "defensible_attack_type": _strip_enum(props.get("defensible_skill_attack_type")),
            "area_range_cm": area_range_cm or area_range_base,
            "cone_angle_deg": float(props.get("range_cone_angle") or 0.0),
            "cone_start_deg": float(props.get("start_cone_angle") or 0.0),
            "projectile_speed": float(props.get("Projectile_Speed") or 0.0),
            "can_move_during_skill": bool(props.get("can_move_during_skill", False)),
            "is_pc_skill": row_key in optional_rows,
            "valid_range_key": str(props.get("valid_range") or ""),
            "valid_range_formula_type": range_formula_type,
            "valid_height_formula_type": height_formula_type,
            "height_min_cm": height_min,
            "height_max_cm": height_max,
            "primary_damage_formula": str(primary_damage.get("formula_key", "")) if primary_damage else "",
            "damage_effect_count": len(direct_damage),
            "is_dash": effect_type == "dash",
            "has_heal": effect_type == "heal" or bool(heal_effects),
            "has_continuous_damage": bool(dot_effects),
            "has_crowd_control": has_cc,
            "has_instant_death": bool(instant_death),
            "base_effect_key": base_key if candidates else "",
        }
        for key, value in optional_skill_fields.items():
            if value not in ("", 0, 0.0, False, None):
                skill_record[key] = value
        skills_by_id[uid] = skill_record

        effect_record: dict[str, Any] = {
            "skill_id": uid,
            "effect_type": effect_type,
            "target_type": "single_enemy",
            "mana_cost": mana_cost,
            "stamina_cost": stamina_cost,
            "min_range_cm": 0,
            "range_cm": range_cm,
            "cooldown_ms": cooldown_ms,
            "global_cooldown_ms": gcd_ms,
            "cast_time_ms": cast_ms,
            "hit_frame_ms": hit_frame_ms,
            "animation_duration_ms": anim_ms,
            "timer_a_ms": timer_a_ms,
            "hit_time_ms": hit_time_ms,
            "skill_delay_sec": round(skill_delay, 4),
            "hit_delay_sec": round(hit_delay, 4),
            "damage_multiplier": round(damage_multiplier, 4),
            "dash_distance_cm": dash_distance_cm,
            "stop_offset_cm": 180,
        }
        if weapon_type:
            effect_record["weapon_type"] = weapon_type
        if primary_damage is not None:
            effect_record["damage_type"] = _strip_enum(props.get("damage_type"))
            effect_record["primary_effect_key"] = str(primary_damage.get("key", ""))
            effect_record["primary_formula_type"] = str(primary_damage.get("formula_type", ""))
            effect_record["primary_formula_key"] = str(primary_damage.get("formula_key", ""))
        if selected_effects:
            effect_record["effects"] = selected_effects
        effects_by_id[uid] = effect_record

    skill_count = write_json_table(out_dir / "skills.json", "skills", list(skills_by_id.values()), sort_key="skill_id")
    effect_count = write_json_table(
        out_dir / "skill_effects.json", "skill_effects", list(effects_by_id.values()), sort_key="skill_id"
    )
    return skill_count, effect_count


def main() -> None:
    parser = argparse.ArgumentParser(description="Build tools/data/skills.json and skill_effects.json")
    parser.add_argument("--repo-root", type=Path, default=resolve_repo_root())
    args = parser.parse_args()
    s_count, e_count = build_skills(args.repo_root)
    print(f"[skills.py] skills.json={s_count}, skill_effects.json={e_count}")


if __name__ == "__main__":
    main()
