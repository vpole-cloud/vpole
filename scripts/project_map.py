#!/usr/bin/env python3
# Copyright (C) 2026 Victor Shnaider and vPole contributors
# SPDX-License-Identifier: AGPL-3.0-only
"""Generate docs/project-map.md, a one-page map of the features, from the sources.

`--check` (the default) fails when the committed map differs from the sources; `--write` updates it.
Anything the script cannot place, such as a consumer of an unknown event, is an error: the map must not
silently leave out a dependency.
"""

import argparse
import re
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
FEATURES = "src/features"
ROLES = "tests/Pole.Tests.Architecture/ModuleBoundaryArchitectureTests.cs"
MAP = "docs/project-map.md"
MAX_PURPOSE = 260
# Prettier would pad every row to the longest cell, so one new feature would change the whole table.
KEEP_ROWS = "<!-- prettier-ignore -->"
ROLE_NAMES = {"Platform": "Platform", "BuiltIn": "Built-in", "ServiceProvider": "Service provider"}

CSHARP_EVENT = re.compile(r"\b(?:record|class)\s+(\w+)\s*(?:\((?:[^()]|\([^()]*\))*\))?\s*:\s*[^{;]*\bIPoleEvent\b")
FSHARP_TYPE = re.compile(r"(?m)^type\s+(\w+)")
CONSUMER = re.compile(r"\bIConsumer\s*<\s*([\w.]+)\s*>")


class MapError(Exception):
    pass


def is_test_project(name):
    return any(part in {"Tests", "Testing"} for part in name.split("."))


def production_projects(root):
    """Map each feature to its production project files."""
    result = {}
    for feature in sorted(path for path in (root / FEATURES).iterdir() if path.is_dir()):
        projects = [path for path in sorted(feature.glob("*/*.*proj")) if not is_test_project(path.stem)]
        if projects:
            result[feature.name] = projects
    return result


def sources(project):
    """Read a project's C# and F# sources without comments."""
    for path in sorted(project.parent.rglob("*")):
        if path.suffix in {".cs", ".fs"} and not {"bin", "obj"} & set(path.relative_to(project.parent).parts):
            yield path, re.sub(r"(?m)//.*$|/\*[\s\S]*?\*/", "", path.read_text(encoding="utf-8-sig"))


def roles(root):
    return dict(re.findall(r'\["(\w+)"\]\s*=\s*FeatureRole\.(\w+)', (root / ROLES).read_text()))


def purpose(root, feature):
    """Return the first sentence of the feature README's opening paragraph."""
    name = f"{FEATURES}/{feature}/README.md"
    path = root / name
    if not path.is_file():
        raise MapError(f"{name} is missing; start it with one sentence that says what the feature is for")
    blocks = [block.strip() for block in re.split(r"\n\s*\n", path.read_text().strip())]
    if len(blocks) < 2 or not blocks[0].startswith("# ") or not re.match(r"[\w`]", blocks[1]):
        raise MapError(f"{name} must open with a title and then a plain paragraph that says what the feature is for")
    sentence = re.split(r"(?<=\.)\s+(?=[A-Z`])", " ".join(blocks[1].split()))[0]
    if len(sentence) > MAX_PURPOSE or not sentence.endswith(".") or re.search(r"\]\(|\|", sentence):
        raise MapError(f"{name}: the first sentence goes into the project map, so keep it under {MAX_PURPOSE} "
                       f"characters, without links or tables: {sentence}")
    return sentence


def contract_uses(root, feature, projects):
    """Return the features whose Contracts this feature's production projects reference."""
    used = set()
    for project in projects[feature]:
        for reference in ET.parse(project).iter("ProjectReference"):
            include = (reference.get("Include") or "").replace("\\", "/")
            if "$(" in include or "*" in include:
                raise MapError(f"{project.name} references {include}; use a literal path so the map can follow it")
            target = (project.parent / include).resolve()
            if not target.is_relative_to((root / FEATURES).resolve()):
                continue
            owner = target.relative_to((root / FEATURES).resolve()).parts[0]
            if owner not in projects:
                raise MapError(f"{project.name} references {include}, which belongs to no known feature")
            if owner != feature and "Contracts" in target.stem.split("."):
                used.add(owner)
    return sorted(used)


def event_owners(projects):
    """Map every integration event to the feature that owns it."""
    owners = {}
    for feature, files in projects.items():
        for project in files:
            if not project.stem.endswith(".Events"):
                continue  # Architecture tests keep integration events in the Events projects.
            for path, text in sources(project):
                if path.suffix == ".cs":
                    names = CSHARP_EVENT.findall(text)
                else:
                    types = list(FSHARP_TYPE.finditer(text))
                    ends = [item.start() for item in types[1:]] + [len(text)]
                    names = [item[1] for item, end in zip(types, ends)
                             if "interface IPoleEvent" in text[item.start():end]]
                if len(names) != len(re.findall(r"\bIPoleEvent\b", text)):
                    raise MapError(f"Cannot read every integration event in {path}")
                for name in names:
                    if name in owners:
                        raise MapError(f"{name} is declared by both {owners[name]} and {feature}")
                    owners[name] = feature
    return owners


def cross_feature_events(projects, owners):
    """Map each event handled outside its own feature to the features that handle it."""
    handled = {}
    for feature, files in projects.items():
        for project in files:
            for path, text in sources(project):
                messages = CONSUMER.findall(text)
                if len(messages) != len(re.findall(r"\bIConsumer\s*<", text)):
                    raise MapError(f"Cannot read every consumed event in {path}")
                for message in messages:
                    name = message.rsplit(".", 1)[-1]
                    if name not in owners:
                        raise MapError(f"{path} consumes {name}, which is not a known integration event")
                    if owners[name] != feature:
                        handled.setdefault(name, set()).add(feature)
    return handled


def render(root):
    projects = production_projects(root)
    known_roles = roles(root)
    if missing := sorted(projects.keys() - known_roles.keys()):
        raise MapError(f"FeatureRoles in {ROLES} has no role for: {', '.join(missing)}")
    owners = event_owners(projects)
    handled = cross_feature_events(projects, owners)
    lines = [
        "# Project map",
        "",
        "<!-- Generated by scripts/project_map.py. Do not edit; run `python3 scripts/project_map.py --write`. -->",
        "",
        "Each feature lives in `src/features/<Feature>`; its README explains it in detail. The purpose below is the",
        "README's first sentence. The rules behind roles and dependencies are in",
        "[module boundaries](module-boundaries.md).",
        "",
        "## Features",
        "",
        KEEP_ROWS,
        "| Feature | Role | Purpose | Uses contracts of |",
        "| --- | --- | --- | --- |",
    ]
    for feature in projects:
        role = known_roles[feature]
        if role not in ROLE_NAMES:
            raise MapError(f"{feature} has an unknown role: {role}")
        uses = ", ".join(contract_uses(root, feature, projects)) or "none"
        lines.append(f"| [{feature}](../{FEATURES}/{feature}/README.md) | {ROLE_NAMES[role]} "
                     f"| {purpose(root, feature)} | {uses} |")
    lines += [
        "",
        "## Events between features",
        "",
        "An arrow goes from the feature that publishes an event to the feature that handles it. Events handled only",
        "by their own feature are not shown.",
        "",
        "```mermaid",
        "flowchart LR",
    ]
    links = {(owners[name], consumer) for name, consumers in handled.items() for consumer in consumers}
    lines += [f"    {source} --> {target}" for source, target in sorted(links)]
    lines += ["```", "", KEEP_ROWS, "| Event | Published by | Handled by |", "| --- | --- | --- |"]
    lines += [f"| `{name}` | {owners[name]} | {', '.join(sorted(handled[name]))} |"
              for name in sorted(handled, key=lambda name: (owners[name], name))]
    return "\n".join(lines) + "\n"


def check(root=ROOT):
    path = root / MAP
    if not path.is_file() or path.read_text() != render(root):
        raise MapError(f"{MAP} is out of date; run `python3 scripts/project_map.py --write` and commit the result")


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--check", action="store_true", help="fail when the committed map is out of date (default)")
    mode.add_argument("--write", action="store_true", help="update the committed map")
    args = parser.parse_args()
    try:
        if args.write:
            (ROOT / MAP).write_text(render(ROOT))
        else:
            check()
    except MapError as error:
        print(f"Project map: {error}", file=sys.stderr)
        return 1
    print(f"{MAP} is {'written' if args.write else 'current'}.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
