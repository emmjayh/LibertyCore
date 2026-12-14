# LibertyCore Tools

All C# probe projects and Python 3 table builders live directly under `tools/` (no `tools/builders/` or `tools/probes/` subfolders).

## C# Probes (.NET 11)
- `tools/LibertyCore.ProbeCore` â€” Shared CUE4Parse / `.usmap` discovery (`research/local/tooling/mappings/*.usmap` -> `tools/mappings/` -> `data/client_dump/Mappings/` -> `data/mappings/`) and DataTable/XML readers.
- `tools/TLClientProbe` â€” Inspects `TL.exe` to extract build version, framing constants (`0xB06C4A01`, `0x12345678`), and wire/internal opcode mappings into `research/local/tooling/opcodes.json` and `data/probe_out/client/client_metadata.json`.
- `tools/AssetProbe` â€” Indexes `DataTable`, `CompositeDataTable`, `StringTable`, `ClientXml/SkillSet`, and FModel JSON exports into `data/probe_out/assets/`.
- `tools/capture_zone.py` — One-command capture import: converts a pktmon capture, extracts `0x12347A7D` zone, `0x12346F68` spawns (with exact `spawn_hex`), `0x12346F69` state bytes and `0x12347179` talk keys, writes `data/probe_out/world/spawns_<zone>.json`, prints a 100 m coverage grid, and `--merge` updates `tools/data/world_npcs.json`.
- `tools/AssetProbe --level-actors <filter>` — Loads level `.umap` packages and reports NPC-spawner actors; full MainGrid sweep found 0 NPC actors (props only), so NPC placements come from captures.
- `tools/WorldProbe` â€” Inspects world/level spawner and map event sources into `data/probe_out/world/`.
- `tools/TerrainProbe` â€” Samples `Landscape` heightmap floor grids into `data/probe_out/terrain/`.
- `tools/NavProbe` â€” Extracts `RecastNavMesh` / `CollisionShape/ColCylinder*.json` collision bounds into `data/probe_out/nav/`.
- `tools/LibertyCore.PacketLogger` â€” Dual-mode MITM proxy (`--mode local`) and live `pktmon` capture tool (`--mode live`).

## Python 3 Table Builders (`tools/*.py` -> `tools/data/*.json`)
Run `python tools/build_all.py` (or `.\tools\import-fmodel.ps1`) to emit normalized JSON tables (`{"table", "schema_version": 1, "count", "records": [...]}` with `snake_case` keys and normalized millisecond timings) into `tools/data/`:
- `skills.py` -> `tools/data/skills.json`, `tools/data/skill_effects.json` (resolves `TLFormulaParameterNew` costs/cooldowns, `TLFormulaRangeNew`/`TLFormulaHeightNew` ranges and links `TLEffectProperty` effect rows + formulas + `Abnormal` keys into per-skill descriptors)
- `skill_combos.py` -> `tools/data/skill_sets.json`, `tools/data/skillset_combos.json`
- `abnormals.py` -> `tools/data/abnormals.json` (merges every `TLAbnormalState_*.json` table with `ModifyGroup` and disable flags)
- `npcs.py` -> `tools/data/npcs.json`
- `world_npcs.py` -> `tools/data/world_npcs.json`
- `world_objects.py` -> `tools/data/world_objects.json`
- `map_events.py` -> `tools/data/map_events.json`
- `items.py` -> `tools/data/items.json`
- `quests.py` -> `tools/data/quests.json`
- `nav.py` -> `tools/data/nav_zone_20212.json`
- `build_all.py` -> orchestrates all builders and writes disk-only `data/probe_out/localization.json` for `editor/LibertyCore.GmTool`.
