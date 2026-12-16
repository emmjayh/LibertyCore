"""Orchestrator building all 15 normalized tools/data/*.json tables and disk-only localization.json."""
from __future__ import annotations

import argparse
import json
from pathlib import Path

from abnormals import build as build_abnormals
from achievements import build as build_achievements
from crafts import build as build_crafts
from items import build_items
from levels import build as build_levels
from loot import build_loot
from map_events import build_map_events
from morphs import build_morphs
from nav import build_nav
from noticeboard import build_noticeboard
from npcs import build_npcs
from quests import build_quests
from shops import build_shops
from skill_combos import build_skill_combos
from skills import build_skills
from social import build as build_social
from table_utils import load_json, resolve_repo_root
from teleports import build as build_teleports
from world_npcs import build_world_npcs
from world_objects import build_world_objects
from zones import build_zones


def export_disk_localization(repo_root: Path) -> int:
    """Export English localization strictly to data/probe_out/localization.json (excluded from tools/data/)."""
    en_path = repo_root / "data" / "client_dump" / "Exports" / "TL" / "Content" / "Localization" / "Game" / "en" / "Game.json"
    out_path = repo_root / "data" / "probe_out" / "localization.json"
    out_path.parent.mkdir(parents=True, exist_ok=True)

    loc: dict[str, str] = {}
    data = load_json(en_path)
    if isinstance(data, dict):
        for ns, entries in data.items():
            if isinstance(entries, dict):
                for k, v in entries.items():
                    if isinstance(v, str):
                        loc[f"{ns}:{k}"] = v
            elif isinstance(entries, str):
                loc[ns] = entries

    out_path.write_text(json.dumps(loc, ensure_ascii=False) + "\n", encoding="utf-8")
    return len(loc)


def main() -> None:
    parser = argparse.ArgumentParser(description="Build all normalized LibertyCore static data tables into tools/data/")
    parser.add_argument("--repo-root", type=Path, default=resolve_repo_root())
    args = parser.parse_args()
    root = args.repo_root

    skills_n, effects_n = build_skills(root)
    sets_n, combos_n = build_skill_combos(root)
    npcs_n = build_npcs(root)
    world_npcs_n = build_world_npcs(root)
    world_objs_n = build_world_objects(root)
    map_events_n = build_map_events(root)
    items_n = build_items(root)
    quests_n = build_quests(root)
    shops_n = build_shops(root)
    noticeboard_n = build_noticeboard(root)
    loot_n = build_loot(root)
    morphs_n = build_morphs(root)
    zones_n = build_zones(root)
    abnormals_n = build_abnormals(root)
    crafts_n = build_crafts(root)
    achievements_n = build_achievements(root)
    teleports_n = build_teleports(root)
    levels_n = build_levels(root)
    social_n = build_social(root)
    nav_n = build_nav(root)
    loc_n = export_disk_localization(root)

    print("LibertyCore normalized tools/data/*.json build complete (21 tables):")
    print(f"  skills.json          : {skills_n}")
    print(f"  skill_effects.json   : {effects_n}")
    print(f"  skill_sets.json      : {sets_n}")
    print(f"  skillset_combos.json : {combos_n}")
    print(f"  npcs.json            : {npcs_n}")
    print(f"  world_npcs.json      : {world_npcs_n}")
    print(f"  world_objects.json   : {world_objs_n}")
    print(f"  map_events.json      : {map_events_n}")
    print(f"  items.json           : {items_n}")
    print(f"  quests.json          : {quests_n}")
    print(f"  shops.json           : {shops_n}")
    print(f"  noticeboard_products : {noticeboard_n} (from captures/noticeboard_1234677B_*.bin)")
    print(f"  loot.json            : {loot_n}")
    print(f"  morphs.json          : {morphs_n}")
    print(f"  zones.json           : {zones_n}")
    print(f"  abnormals.json       : {abnormals_n}")
    print(f"  crafts.json          : {crafts_n}")
    print(f"  achievements.json    : {achievements_n}")
    print(f"  teleports.json       : {teleports_n}")
    print(f"  levels.json          : {levels_n}")
    print(f"  social.json          : {social_n}")
    print(f"  nav_zone_20212.json  : {nav_n} floor cells")
    print(f"  localization.json    : {loc_n} (disk-only at data/probe_out/localization.json for editor/LibertyCore.GmTool)")


if __name__ == "__main__":
    main()
