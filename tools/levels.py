"""Build normalized tools/data/levels.json from TLLevelSetting.json."""
from __future__ import annotations

import argparse
from pathlib import Path
from table_utils import find_repo_root, load_json_if_exists, write_json_table


def _extract_rows(data) -> dict:
    if isinstance(data, list) and data and isinstance(data[0], dict):
        return data[0].get("Rows", {}) or {}
    if isinstance(data, dict):
        return data.get("Rows", {}) or {}
    return {}


def build(repo_root: Path) -> int:
    table_dir = repo_root / "data" / "probe_out" / "assets" / "TL" / "Content" / "Game" / "Client" / "Table"
    src = table_dir / "TLLevelSetting.json"
    rows = _extract_rows(load_json_if_exists(src))
    # Retail per-level PC stats (TLPCLevelStat): hp_max / cost_max (mana) / attack_rating.
    # cost_max grows linearly at +75/level (1500 at L1, 5550 at L55, 5925 at L60).
    lvl_rows = _extract_rows(load_json_if_exists(table_dir / "TLPCLevelStat.json"))
    lvl_stats: dict[int, dict] = {}
    for _, val in lvl_rows.items():
        if not isinstance(val, dict):
            continue
        try:
            lvl = int(val.get("level", 0) or 0)
        except (TypeError, ValueError):
            continue
        if lvl > 0:
            lvl_stats[lvl] = val

    records = []

    for key, val in rows.items():
        if not isinstance(val, dict):
            continue
        try:
            lvl = int(key)
        except ValueError:
            continue
        if lvl <= 0:
            continue
        exp_raw = val.get("level_exp_threshold", 0)
        try:
            exp_req = int(str(exp_raw).strip() or "0")
        except ValueError:
            exp_req = 0
        stats = lvl_stats.get(lvl, {})
        records.append({
            "level": lvl,
            "exp_threshold": exp_req,
            "stat_points": int(val.get("stat_point", 0) or 0),
            "skill_trait_points": int(val.get("skill_trait_point", 0) or 0),
            "max_contracts": int(val.get("MaxContractCount", 0) or 0),
            "max_item_contracts": int(val.get("MaxItemContractCount", 0) or 0),
            "hp_max": int(stats.get("hp_max", 0) or 0),
            "cost_max": int(stats.get("cost_max", 0) or 0),
            "attack_rating": int(stats.get("attack_rating", 0) or 0),
        })

    records.sort(key=lambda r: r["level"])
    write_json_table(repo_root / "tools" / "data" / "levels.json", "levels", records)
    return len(records)


def main() -> None:
    parser = argparse.ArgumentParser(description="Build tools/data/levels.json")
    parser.add_argument("--repo-root", type=Path, default=None)
    args = parser.parse_args()
    count = build(args.repo_root or find_repo_root())
    print(f"levels.json: {count} records")


if __name__ == "__main__":
    main()
