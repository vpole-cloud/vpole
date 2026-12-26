#!/usr/bin/env python3
# Copyright (C) 2026 Victor Shnaider and vPole contributors
# SPDX-License-Identifier: AGPL-3.0-only

"""Check or apply pinned, formatting-only CleanupCode on selected C# files."""

import argparse
from collections import Counter
import difflib
import hashlib
import json
import re
from pathlib import Path
import subprocess
import sys
import tempfile
import uuid
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]
PROFILE = "Pole Safe Cleanup"
SETTINGS = "Pole.sln.DotSettings"
TOOL = "jetbrains.resharper.globaltools"
BATCH_CHAR_LIMIT = 20000
MAX_PASSES = 3
# The tool exits with 0 when it has expired, skips a file or cannot save one. Every batch therefore
# contains this badly formatted file, and the log must name every file of the batch as cleaned.
SAMPLE = "public   class PoleFormatSample{ public int  Sum( int a,int b ){return a+b;} }\n"
CLEANED = re.compile(r"^<CleanupCode>[\\/](?:.*[\\/])?([^\\/]+\.cs)$")
SKIPPED = re.compile(r"^<CleanupCode>[\\/].* - Skipping\b.*$")
WARNING = re.compile(r"^warning\b", re.IGNORECASE)
ERROR = re.compile(r"^(?:error|fatal)\b|^--- EXCEPTION", re.IGNORECASE)


def validate_settings(root):
    manifest = json.loads((root / ".config/dotnet-tools.json").read_text())
    tool = manifest["tools"][TOOL]
    version = tool.get("version")
    if not isinstance(version, str) or "jb" not in tool.get("commands", []):
        raise ValueError("CleanupCode must be pinned in .config/dotnet-tools.json")
    if not re.fullmatch(r"[0-9]+(?:\.[0-9]+){2,3}", version):
        raise ValueError("CleanupCode must be pinned to a released version in .config/dotnet-tools.json, "
                         f"because early-access builds expire: {version}")
    profiles = []
    for entry in ET.parse(root / SETTINGS).getroot():
        if "/CodeCleanup/Profiles/" in entry.get("{http://schemas.microsoft.com/winfx/2006/xaml}Key", ""):
            profile = ET.fromstring(entry.text or "")
            if profile.get("name") == PROFILE:
                profiles.append(profile)
    if len(profiles) != 1:
        raise ValueError(f"Expected one shared {PROFILE!r} profile")
    tasks = list(profiles[0])
    if (profiles[0].attrib != {"name": PROFILE}
            or len(tasks) != 1 or tasks[0].tag != "CSReformatCode"
            or (tasks[0].text or "").strip().lower() != "true"
            or tasks[0].attrib or list(tasks[0])):
        raise ValueError(f"{PROFILE} must enable only CSReformatCode")
    if not (root / ".editorconfig").is_file():
        raise ValueError("The repository .editorconfig is required")
    header = []
    for line in (root / ".editorconfig").read_text(encoding="utf-8-sig").splitlines():
        line = line.strip()
        if line.startswith("["):
            break
        if not line.startswith(("#", ";")):
            header.append(line)
    if not any(re.fullmatch(r"root\s*=\s*true", line, re.IGNORECASE) for line in header):
        raise ValueError("The repository .editorconfig must set root = true")
    return version


def git_paths(root, *args):
    raw = subprocess.check_output(["git", *args, "-z"], cwd=root)
    return set(filter(None, raw.decode().split("\0")))


def ensure_not_partially_staged(root, paths):
    mixed = (set(paths) & git_paths(root, "diff", "--cached", "--name-only")
             & git_paths(root, "diff", "--name-only"))
    if mixed:
        raise ValueError("Refusing to format partially staged files: " + ", ".join(sorted(mixed)))


def selected_files(root, paths):
    result = set()
    for name in paths:
        path = root / name
        if path.is_symlink() or not path.is_file() or path.suffix != ".cs":
            raise ValueError(f"Expected a regular C# source file: {name}")
        relative = path.resolve().relative_to(root.resolve())
        result.add(relative.as_posix())
    return sorted(result)


def editorconfigs(root, paths):
    result = {".editorconfig", SETTINGS, ".config/dotnet-tools.json"}
    if (root / "global.json").is_file():
        result.add("global.json")
    for name in paths:
        parent = Path(name).parent
        while parent != Path("."):
            config = parent / ".editorconfig"
            if (root / config).is_file():
                result.add(config.as_posix())
            parent = parent.parent
    return sorted(result)


def patch_text(before, after):
    result = []
    for path in sorted(after):
        if before[path] == after[path]:
            continue
        lines = difflib.unified_diff(
            before[path].decode("utf-8", errors="replace").splitlines(keepends=True),
            after[path].decode("utf-8", errors="replace").splitlines(keepends=True),
            fromfile="a/" + path, tofile="b/" + path)
        for line in lines:
            result.append(line if line.endswith("\n") else line + "\n\\ No newline at end of file\n")
    return "".join(result)


def batches(paths):
    batch, length = [], 0
    for path in paths:
        if batch and length + len(path) + 3 > BATCH_CHAR_LIMIT:
            yield batch
            batch, length = [], 0
        batch.append(path)
        length += len(path) + 3
    if batch:
        yield batch


def batch_problem(copied, names, sample, lines):
    """Explain why a batch with exit code 0 is no evidence, or return None."""
    skipped = [line for line in lines if SKIPPED.match(line)]
    if skipped:
        return "CleanupCode skipped files: " + "; ".join(skipped)
    # Runs on one computer share caches of the tool, and it warns when another run uses them.
    # Only a warning that names a file of this run, for example an unsaved one, concerns the result.
    problems = [line for line in lines if ERROR.match(line) or WARNING.match(line) and str(copied) in line]
    if problems:
        return "CleanupCode reported a problem: " + "; ".join(problems[:5])
    text = sample.read_text(encoding="utf-8-sig")
    if text == SAMPLE or "".join(text.split()) != "".join(SAMPLE.split()):
        return "CleanupCode did not format the sample file, so it did not run correctly"
    # The log has only base names, so files with the same name are counted.
    cleaned = Counter(match.group(1) for match in map(CLEANED.match, lines) if match)
    missing = Counter(Path(name).name for name in names) - cleaned
    if missing:
        return "CleanupCode did not name these files as cleaned: " + ", ".join(
            name for name in names if Path(name).name in missing)
    return None


def format_copies(root, copied, paths, version, output, report, execute):
    """Run the tool once on the temporary copies; return its exit code and require proof that it worked."""
    # Without a solution CleanupCode can only format. It cannot remove casts,
    # imports, argument names or reorder members, even if another profile drifts.
    options = ["--settings=" + str(copied / SETTINGS), "--profile=" + PROFILE, "--no-updates", "--no-build",
               "--verbosity=INFO", "--disable-settings-layers=GlobalAll;GlobalPerProduct;"
               "SolutionShared;SolutionPersonal;ProjectShared;ProjectPersonal"]
    planned = list(batches([str(copied / path) for path in paths]))
    report["batches"] += len(planned)
    print(f"CleanupCode {version}: {len(paths)} C# files, {len(planned)} batches.", flush=True)
    sample = copied / f"pole-format-sample-{uuid.uuid4().hex}" / "PoleFormatSample.cs"
    sample.parent.mkdir()
    log_path = output / "tool.log"
    for index, batch in enumerate(planned, 1):
        print(f"CleanupCode batch {index}/{len(planned)}", flush=True)
        sample.write_text(SAMPLE)
        command = ["dotnet", "tool", "run", "jb", "--", "cleanupcode", *batch, str(sample), *options]
        start = log_path.stat().st_size if log_path.exists() else 0
        # A shared stream could join a harmless warning with a line that names a file of this run.
        # The file is not on the disk of the copies: when that is full, the tool saves a truncated file
        # with exit code 0, and its warning must not be lost as well.
        with log_path.open("ab") as log, (output / "tool-errors.log").open("w+b") as errors:
            result = execute(command, cwd=root, stdout=log, stderr=errors, check=False)
            errors.seek(0)
            log.write(b"\n" + errors.read())
        report["tool_exit_code"] = result.returncode
        lines = log_path.read_bytes()[start:].decode(errors="replace").splitlines()
        names = [Path(path).relative_to(copied).as_posix() for path in batch]
        problem = None if result.returncode else batch_problem(copied, names, sample, lines)
        if result.returncode or problem:
            print("\n".join(lines[-20:]), file=sys.stderr)
            print(f"CleanupCode failed; inspect {log_path}.", file=sys.stderr)
        if result.returncode:
            report["status"] = "tool-failed"
            return result.returncode
        if problem:
            report.update(status="incomplete", problem=problem)
            raise ValueError(problem)
    return 0


def run(root, paths, write=False, execute=subprocess.run):
    root = Path(root).resolve()
    paths = selected_files(root, paths)
    version = validate_settings(root)
    if write:
        ensure_not_partially_staged(root, paths)
    context = editorconfigs(root, paths)
    before = {path: (root / path).read_bytes() for path in paths}
    configuration = {path: (root / path).read_bytes() for path in context}
    output = root / ".artifacts/cleanupcode" / uuid.uuid4().hex
    output.mkdir(parents=True)
    report = {"tool_version": version, "profile": PROFILE, "mode": "write" if write else "check",
              "files": paths, "status": "running", "changed": [], "batches": 0, "passes": 0,
              "settings_sha256": {p: hashlib.sha256(data).hexdigest() for p, data in configuration.items()}}
    try:
        with tempfile.TemporaryDirectory(prefix="pole-cleanupcode-") as temporary:
            copied = Path(temporary)
            for path, data in {**before, **configuration}.items():
                target = copied / path
                target.parent.mkdir(parents=True, exist_ok=True)
                target.write_bytes(data)
            # The first output of the tool is not always stable. Repeat it when writing, so that
            # a later check accepts what was written.
            pending = paths
            while pending:
                if report["passes"] == MAX_PASSES:
                    report["status"] = "unstable"
                    raise ValueError(f"The output of CleanupCode is not stable after {MAX_PASSES} passes, "
                                     "nothing was written: " + ", ".join(pending))
                report["passes"] += 1
                previous = {path: (copied / path).read_bytes() for path in pending}
                code = format_copies(root, copied, pending, version, output, report, execute)
                if code:
                    return code
                pending = [path for path in pending if write and (copied / path).read_bytes() != previous[path]]
            after = {path: (copied / path).read_bytes() for path in paths}
            if any(not (root / p).is_file() or (root / p).is_symlink()
                   or (root / p).read_bytes() != data for p, data in {**before, **configuration}.items()):
                raise ValueError("Sources or formatting settings changed during CleanupCode; retry")
            changed = [path for path in paths if before[path] != after[path]]
            report["changed"] = changed
            if changed:
                (output / "format.patch").write_text(patch_text(before, after), encoding="utf-8")
                if write:
                    ensure_not_partially_staged(root, paths)
                    for path in changed:
                        (root / path).write_bytes(after[path])
                    report["status"] = "formatted"
                else:
                    report["status"] = "needs-formatting"
                print(f"CleanupCode: {len(changed)} C# files {'formatted' if write else 'need formatting'}.")
                for path in changed[:30]:
                    print("  " + path)
                print(f"Patch: {output / 'format.patch'}")
                if not write:
                    print("Apply with python3 scripts/quality_gate.py format, then review and stage the diff.")
                    return 1
            else:
                report["status"] = "passed"
                print(f"CleanupCode: {len(paths)} C# files checked; no formatting changes.")
            return 0
    finally:
        if report["status"] == "running":
            report["status"] = "failed"
        (output / "report.json").write_text(json.dumps(report, indent=2) + "\n")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    modes = parser.add_mutually_exclusive_group()
    modes.add_argument("--write", action="store_true")
    modes.add_argument("--check", action="store_true", help="Check temporary copies (the default).")
    parser.add_argument("files", nargs="+")
    args = parser.parse_args()
    try:
        return run(ROOT, args.files, args.write)
    except (ValueError, KeyError, OSError, ET.ParseError, subprocess.CalledProcessError) as error:
        print(str(error), file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())
