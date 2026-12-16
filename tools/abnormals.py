"""Build normalized tools/data/abnormals.json from every TLAbnormalState_*.json export.

The Common table holds shared abnormal states while TLAbnormalState_Weapon_*.json / region files hold
weapon-skill and encounter specific states (stun, bind, shock, buffs, debuffs). Merging all of them gives
the server the authoritative disable flags and ModifyGroup (kStun, kBind, kFear, ...) for TLEffectProperty
`Abnormal` references.
"""
from __future__ import annotations

import argparse
import re
from pathlib import Path
from typing import Any

from table_utils import find_repo_root, iter_fmodel_rows, resolve_table_dirs, stable_int_id, write_json_table


def _truthy(value: Any) -> bool:
    if isinstance(value, bool):
        return value
    return str(value or "").strip().upper() in {"TRUE", "T", "EBOOL::T", "1"}


def _strip_enum(value: Any) -> str:
    return str(value or "").split("::")[-1].strip()


def _iter_abnormal_rows(repo_root: Path) -> list[tuple[str, dict[str, Any]]]:
    tables = resolve_table_dirs(repo_root)
    rows: list[tuple[str, dict[str, Any]]] = []
    seen_names: set[str] = set()
    for table_dir in tables:
        if not table_dir.exists():
            continue
        for path in sorted(table_dir.glob("TLAbnormalState_*.json")):
            for key, val in iter_fmodel_rows(path):
                if not isinstance(val, dict) or key in seen_names:
                    continue
                seen_names.add(key)
                rows.append((key, val))
        if rows:
            break
    return rows


def build(repo_root: Path) -> int:
    records = []
    seen: set[int] = set()
    for key, val in _iter_abnormal_rows(repo_root):
        aid = stable_int_id(key)
        if aid in seen:
            continue
        seen.add(aid)
        good_or_bad = str(val.get("GoodOrBad", ""))
        is_debuff = any(token in good_or_bad for token in ("Bad", "Debuff"))
        disable_move_skill = bool(val.get("DisableMoveSkill", False))
        disable_weapon_skill = bool(val.get("DisableWeaponSkill", False))
        disables_move = (
            _truthy(val.get("DisableMovement"))
            or disable_move_skill
            or _truthy(val.get("DisablePcInputMovement"))
        )
        disables_attack = (
            _truthy(val.get("DisableSkillMelee"))
            or _truthy(val.get("DisableSkillRange"))
            or _truthy(val.get("DisableSkillMagic"))
            or disable_weapon_skill
            or _truthy(val.get("DisableSkill2"))
        )
        record: dict[str, Any] = {
            "abnormal_id": aid,
            "name_key": str(key),
            "good_or_bad": good_or_bad,
            "is_debuff": is_debuff,
            "stack_cap": int(val.get("StackCap", 1) or 1),
            "priority": int(val.get("PriorityInGroup", 0) or 0),
            "disables_move": disables_move,
            "disables_attack": disables_attack,
            "disables_defense": bool(val.get("DisableDefenseAction", False)),
        }
        modify_group = _strip_enum(val.get("ModifyGroup"))
        if modify_group and modify_group != "None":
            record["modify_group"] = modify_group
        extras = {
            "disables_move_skill": disable_move_skill,
            "disables_rotation": _truthy(val.get("DisableRotation")),
            "disables_jump": _truthy(val.get("DisableJump")),
            "disables_equip": _truthy(val.get("DisableEquip")),
            "disables_item": _truthy(val.get("DisableUseItem")),
            "stealth": _truthy(val.get("Stealth")),
            "prevents_targeting": _truthy(val.get("PreventTargeting")),
        }
        for extra_key, extra_val in extras.items():
            if extra_val:
                record[extra_key] = True
        records.append(record)
    records.sort(key=lambda r: r["abnormal_id"])
    write_json_table(repo_root / "tools" / "data" / "abnormals.json", "abnormals", records)
    return len(records)


def main() -> None:
    parser = argparse.ArgumentParser(description="Build tools/data/abnormals.json")
    parser.add_argument("--repo-root", type=Path, default=None)
    args = parser.parse_args()
    count = build(args.repo_root or find_repo_root())
    print(f"abnormals.json: {count} records")


if __name__ == "__main__":
    main()
