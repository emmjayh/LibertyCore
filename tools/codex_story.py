"""Build tools/data/codex_story.json from English localization + TLCodexCodeLooks / TLCodexObjectiveLooks.

Covers the Kastleton adventure chapters L02_001 and L02_002. The client ships the story text
(titles, prologue, fragment knowledge, objective actions); the retail server only carries the
flow and ids. Markup tags such as ^<c=@MK_C_Dialogue> are stripped from the stored text.
"""
from __future__ import annotations

import argparse
import re
from pathlib import Path
from typing import Any

from table_utils import load_json, iter_fmodel_rows, resolve_repo_root, resolve_table_dirs, write_json_table

CHAPTERS = ("L02_001", "L02_002")
TAG_PATTERN = re.compile(r"\^<c=@[^>]*>|</c>|\^")
TEXT_SUFFIXES = (
    ("_TitleText", "title"),
    ("_PrologueText", "prologue"),
    ("_FragmentKnowledgeText", "knowledge"),
    ("_ActionText", "objective"),
)


def clean_text(value: str) -> str:
    return " ".join(TAG_PATTERN.sub("", value).split())


def load_english_localization(repo_root: Path) -> dict[str, dict[str, str]]:
    path = repo_root / "data" / "client_dump" / "Exports" / "TL" / "Content" / "Localization" / "Game" / "en" / "Game.json"
    data = load_json(path)
    return data if isinstance(data, dict) else {}


def iter_texts(localization: dict[str, Any]):
    for namespace, entries in localization.items():
        if isinstance(entries, dict):
            for key, value in entries.items():
                if isinstance(value, str):
                    yield namespace, key, value


def build_codex_story(repo_root: Path) -> int:
    localization = load_english_localization(repo_root)
    text_by_key: dict[str, tuple[str, str]] = {}
    for namespace, key, value in iter_texts(localization):
        text_by_key[key] = (namespace, value)

    codex_rows: dict[str, dict[str, Any]] = {}
    for table_dir in resolve_table_dirs(repo_root):
        for name in ("TLCodexCodeLooks.json", "TLCodexObjectiveLooks.json"):
            for row_key, props in iter_fmodel_rows(table_dir / name):
                chapter = next((c for c in CHAPTERS if c in row_key), None)
                if chapter is None:
                    continue

                title_key = props.get("Title", {}).get("Key") if isinstance(props.get("Title"), dict) else None
                record = codex_rows.setdefault(row_key, {
                    "codex_id": row_key,
                    "chapter": chapter,
                    "kind": "codex" if row_key.startswith("CC_") else "objective",
                    "order": 0,
                    "title_key": title_key or "",
                    "title": clean_text(text_by_key[title_key][1]) if title_key in text_by_key else "",
                    "text_key": "",
                    "text": "",
                })
                if title_key in text_by_key:
                    record["title"] = clean_text(text_by_key[title_key][1])

                if record["kind"] == "objective":
                    action_key = f"{row_key}_ActionText"
                    if action_key in text_by_key:
                        record["text_key"] = action_key
                        record["text"] = clean_text(text_by_key[action_key][1])

    # Merge localization-only entries (titles/prologue/knowledge) on top of the table rows.
    for key, (namespace, value) in text_by_key.items():
        chapter = next((c for c in CHAPTERS if c in key), None)
        if chapter is None or not key.startswith("CC_Adventure_"):
            continue
        for suffix, kind in TEXT_SUFFIXES:
            if not key.endswith(suffix):
                continue
            codex_id = key[: -len(suffix)]
            record = codex_rows.setdefault(codex_id, {
                "codex_id": codex_id,
                "chapter": chapter,
                "kind": "codex",
                "order": 0,
                "title_key": "",
                "title": "",
                "text_key": "",
                "text": "",
            })
            text = clean_text(value)
            if kind == "title":
                record["title_key"] = key
                record["title"] = text
            elif kind in ("prologue", "knowledge"):
                record["text_key"] = key
                record["text"] = text

    records: list[dict[str, Any]] = []
    for record in codex_rows.values():
        if not record["title"] and not record["text"]:
            continue
        tail = record["codex_id"].rsplit("_", 1)[-1]
        record["order"] = int(tail) if tail.isdigit() else 0
        records.append(record)

    records.sort(key=lambda r: (r["chapter"], r["kind"], r["order"], r["codex_id"]))
    return write_json_table(
        repo_root / "tools" / "data" / "codex_story.json",
        "codex_story",
        records,
        extra_meta={"chapters": list(CHAPTERS), "language": "en"},
    )


def main() -> None:
    parser = argparse.ArgumentParser(description="Build tools/data/codex_story.json")
    parser.add_argument("--repo-root", type=Path, default=resolve_repo_root())
    args = parser.parse_args()
    count = build_codex_story(args.repo_root)
    print(f"[codex_story.py] codex_story.json={count}")


if __name__ == "__main__":
    main()
