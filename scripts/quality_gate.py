#!/usr/bin/env python3
# Copyright (C) 2026 Victor Shnaider and vPole contributors
# SPDX-License-Identifier: AGPL-3.0-only

"""Profiled local and CI gate. Selected suites never accept skipped tests or filters, except the
E2E stub lane, whose only filter excludes scenarios that need running workloads and is verified."""

import argparse
from concurrent.futures import ThreadPoolExecutor, as_completed
from contextlib import contextmanager
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import threading
import time
import xml.etree.ElementTree as ET

import verification_scope as scope
from template_evidence import load_report as load_template_report

ROOT = Path(__file__).resolve().parents[1]
ARTIFACTS = ROOT / ".artifacts" / "quality"
RECEIPT = ARTIFACTS / "receipt.json"
MSBUILD = ["--disable-build-servers", "--nologo", "-nodeReuse:false"]


class GateError(RuntimeError):
    pass


def git(*args):
    return subprocess.check_output(["git", *args], cwd=ROOT).decode().strip()


def source_fingerprint(root=ROOT):
    return scope.fingerprint(scope.working_tree(root))


def test_projects(root=ROOT):
    solution = ET.parse(root / "Pole.slnx")
    included = {p.attrib["Path"].replace("\\", "/") for p in solution.iter("Project")}
    projects = []
    for area in ("src", "tests"):
        for path in (root / area).rglob("*.*proj"):
            if path.suffix not in (".csproj", ".fsproj") or {"bin", "obj"} & set(path.parts):
                continue
            xml = ET.parse(path)
            is_test = any(p.get("Include") == "Microsoft.NET.Test.Sdk" for p in xml.iter("PackageReference"))
            is_test |= any((p.text or "").strip().lower() == "true" for p in xml.iter("IsTestProject"))
            if is_test:
                relative = path.relative_to(root).as_posix()
                if relative not in included:
                    raise GateError(f"Test project is missing from Pole.slnx: {relative}")
                projects.append(relative)
    if not projects:
        raise GateError("No backend test projects discovered")
    return sorted(projects, key=lambda p: ("E2E" in p, "Kubernetes" in p, "Integration" in p, p))



GROUPS = ("fast", "services", "kubernetes", "e2e")
# Classes of the optional machine-wide `slot` queue, which spans worktrees and other projects.
HOST_SLOTS = {"fast": "unit", "services": "integration", "kubernetes": "e2e", "e2e": "e2e"}
HOST_SLOT_VARIABLE = "POLE_HOST_SLOTS"
PROFILES = {"pr": ("fast", "services", "e2e"), "full": GROUPS}
# The local pre-PR profile: every fast project plus the test projects of touched features, without
# coverage. Central Integration, Kubernetes, E2E and browser UI tests run in PR CI instead.
RUN_PROFILES = ("draft", "pr", "full")
PROFILE_RANK = {"draft": 0, "pr": 1, "full": 2}
FRONTEND = "src/api/frontend/"
# One E2E suite runs against either cluster backend without knowing which. The stub lane excludes
# exactly the scenarios that need running workloads; the lab lane runs every scenario.
E2E_MODE_VARIABLE = "POLE_E2E_KUBERNETES"
E2E_LANES = {"pr": {"mode": "stub", "filter": "Requires!=DataPlane", "excluded": "Requires=DataPlane"},
             "full": {"mode": "lab"}}


# CI splits one profile into independent jobs. A lane is a disjoint slice of the selected projects;
# "all" keeps the single-process behavior of local runs.
LANES = ("all", "fast", "integration", "kubernetes", "kubernetes-features", "e2e")
LAB_LANES = ("all", "kubernetes", "kubernetes-features", "e2e")
CENTRAL_INTEGRATION = "Pole.Tests.Integration"
CENTRAL_KUBERNETES = "Pole.Tests.Kubernetes"
CI_E2E_SHARDS = {"pr": 3, "full": 2}
CI_INTEGRATION_MAX_PARALLEL_THREADS = 4
SHARD_WEIGHTS = ROOT / "scripts" / "e2e_shard_weights.json"
LANE_RECEIPT = "backend-lane.json"
CLASS_NAME = re.compile(r"[A-Za-z_][A-Za-z0-9_]*(?:[.+][A-Za-z_][A-Za-z0-9_]*)*")


def project_group(project):
    name = Path(project).stem
    if "E2E" in name:
        return "e2e"
    if "Kubernetes" in name:
        return "kubernetes"
    if "Integration" in name:
        return "services"
    return "fast"


def project_lane(project):
    group = project_group(project)
    if group == "e2e":
        return "e2e"
    if group == "kubernetes":
        return "kubernetes" if Path(project).stem == CENTRAL_KUBERNETES else "kubernetes-features"
    return "integration" if Path(project).stem == CENTRAL_INTEGRATION else "fast"


def selected_projects(profile, root=ROOT, lane="all"):
    if profile not in PROFILES:
        raise GateError(f"Unknown test profile: {profile}")
    if lane not in LANES:
        raise GateError(f"Unknown backend lane: {lane}")
    return [project for project in test_projects(root) if project_group(project) in PROFILES[profile]
            and lane in ("all", project_lane(project))]


def needs_lab(profile, lane="all"):
    """Only the full profile uses the Kubernetes lab, and only in lanes with Kubernetes or E2E projects."""
    return profile == "full" and lane in LAB_LANES


NON_BEHAVIORAL = {"documentation", "formatting", "template-format"}


def touched_features(selection):
    """Features whose behavior the diff can change; documentation and proven formatting do not count."""
    return sorted({item["path"].split("/")[2] for item in selection["files"]
                   if item["path"].startswith("src/features/") and item["path"].count("/") >= 3
                   and item.get("kind") not in NON_BEHAVIORAL})


def draft_projects(selection, root=ROOT):
    """Fast projects plus every fast or service test project owned by a touched feature."""
    features = touched_features(selection)
    return [project for project in test_projects(root)
            if project_group(project) == "fast"
            or (project_group(project) == "services" and project.split("/")[:3] in
                (["src", "features", feature] for feature in features))]


def frontend_changed(selection):
    return any(item["path"].startswith(FRONTEND) and item.get("kind") not in NON_BEHAVIORAL
               for item in selection["files"])


def template_inputs(selection):
    """Draft evidence generates the feature template only for real template inputs; PR CI always does."""
    return any(item.get("kind") == "template" for item in selection["files"])


def draft_template_format(selection):
    return any(item.get("kind") == "template-format" for item in selection["files"])


def parse_shard(value):
    match = re.fullmatch(r"([1-9][0-9]*)/([1-9][0-9]*)", value)
    if not match or int(match[1]) > int(match[2]):
        raise GateError(f"Invalid shard '{value}'; use INDEX/COUNT such as 2/3")
    return int(match[1]), int(match[2])


def ci_matrix(profile, shards=None):
    """The backend CI jobs for a profile; check-backend-lanes requires exactly these receipts."""
    shards = shards or CI_E2E_SHARDS[profile]
    lanes = ["fast", "integration", *(["kubernetes", "kubernetes-features"] if profile == "full" else [])]
    jobs = [(lane, lane, "1/1") for lane in lanes]
    jobs += [(f"e2e-{index}", "e2e", f"{index}/{shards}") for index in range(1, shards + 1)]
    threads = f"--integration-max-parallel-threads {CI_INTEGRATION_MAX_PARALLEL_THREADS}"
    return [{"name": name, "profile": profile, "lane": lane, "shard": shard, "lab": needs_lab(profile, lane),
             "args": threads if lane == "integration" else ""} for name, lane, shard in jobs]


def test_class(test):
    return test.rsplit(".", 1)[0]


def load_shard_weights(mode, path=None):
    """Seconds per class for one cluster mode: scenarios that need workloads run only on the lab."""
    data = json.loads(Path(path or SHARD_WEIGHTS).read_text())
    default, weights = data["defaultSeconds"], data["seconds"][mode]
    if any(type(value) is not int or value < 0 for value in (default, *weights.values())):
        raise GateError("E2E shard weights must be non-negative integers")
    return lambda name: weights.get(name, default)


def assign_shards(classes, count, weight):
    """Deterministic longest-first assignment of whole test classes; weights balance, never select."""
    shards = [[] for _ in range(count)]
    loads = [0] * count
    for name in sorted(classes, key=lambda item: (-weight(item), item)):
        target = min(range(count), key=lambda index: (loads[index], index))
        shards[target].append(name)
        loads[target] += weight(name)
    return [sorted(shard) for shard in shards]


def class_filter(classes):
    invalid = [name for name in classes if not CLASS_NAME.fullmatch(name)]
    if invalid:
        raise GateError(f"Cannot filter E2E classes with unsupported names: {invalid}")
    # The trailing dot keeps one class name from matching another that merely shares its prefix.
    return "|".join(f"FullyQualifiedName~{name}." for name in sorted(classes))


def listed_tests(log):
    """Test methods from a `dotnet test --list-tests` log; theory cases collapse to their method."""
    lines = log.read_text().splitlines()
    try:
        start = lines.index("The following Tests are available:") + 1
    except ValueError:
        return set()
    return {line.strip().split("(", 1)[0] for line in lines[start:] if line.startswith("    ") and line.strip()}


def executed_tests(path):
    namespace = {"t": "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"}
    return {f"{method.get('className')}.{method.get('name')}"
            for method in ET.parse(path).findall(".//t:TestMethod", namespace)}


def check_e2e_lane(directory, profile, root=ROOT, lane="all"):
    """A selected E2E project must record the cluster mode and filter its profile requires."""
    if not any(project_group(project) == "e2e" for project in selected_projects(profile, root, lane)):
        return
    manifest = directory / "backend-manifest.json"
    evidence = json.loads(manifest.read_text()).get("e2e") if manifest.exists() else None
    expected = E2E_LANES[profile]
    if not evidence or evidence.get("mode") != expected["mode"] or evidence.get("filter") != expected.get("filter"):
        raise GateError(f"E2E evidence does not record the {expected['mode']} cluster mode the {profile} profile requires")


def gate_settings(config=None):
    defaults = {"fast": 2, "services": 1, "kubernetes": 1, "e2e": 1} if os.environ.get("CI") else {
        "fast": 4, "services": 2, "kubernetes": 1, "e2e": 1}
    defaults.update(buildMaxCpuCount=2 if os.environ.get("CI") else "auto",
                    integrationMaxParallelThreads=2 if os.environ.get("CI") else 4)
    path = Path(config) if config else ROOT / ".quality-gate.local.json"
    if path.exists():
        values = json.loads(path.read_text())
        if not isinstance(values, dict) or set(values) - set(defaults):
            raise GateError("Unknown gate configuration keys")
        for group, value in values.items():
            if group == "buildMaxCpuCount" and value == "auto":
                continue
            if type(value) is not int or value < 1:
                raise GateError(f"Parallelism for {group} must be a positive integer")
        defaults.update(values)
    elif config:
        raise GateError(f"Parallelism config does not exist: {path}")
    return defaults


def parallelism(config=None):
    settings = gate_settings(config)
    return {group: settings[group] for group in GROUPS}


def build_options(max_cpu_count):
    # The dotnet CLI already supplies -maxcpucount; omitting a number uses the CPU count.
    return [*MSBUILD, *([] if max_cpu_count == "auto" else [f"-maxcpucount:{max_cpu_count}"])]


def project_files(root):
    ignored = {"bin", "obj", ".artifacts", ".tmp", ".git", "node_modules"}
    return sorted(path.resolve() for area in ("src", "tests") if (root / area).exists()
                  for path in (root / area).rglob("*.*proj")
                  if path.suffix in (".csproj", ".fsproj") and not ignored.intersection(path.relative_to(root).parts))


def write_coverage_settings(items, path):
    """Include evaluated product assemblies, including migrations and non-Pole names."""
    projects = [item for item in items if item["Kind"] == "Project"]
    invalid_roles = {item["Role"] for item in projects} - {"Production", "Migration", "TestSupport"}
    if invalid_roles:
        raise GateError(f"Unknown architecture roles for coverage: {sorted(invalid_roles)}")
    assemblies = sorted({item["AssemblyName"] for item in projects
                         if item["Role"] != "TestSupport" and item["IsTestProject"].lower() != "true"})
    if not assemblies or any(not name or Path(name).name != name for name in assemblies):
        raise GateError("Coverage requires evaluated production assembly names")
    root = ET.Element("RunSettings")
    collectors = ET.SubElement(ET.SubElement(root, "DataCollectionRunSettings"), "DataCollectors")
    configuration = ET.SubElement(ET.SubElement(collectors, "DataCollector", friendlyName="Code Coverage"), "Configuration")
    ET.SubElement(configuration, "Format").text = "Cobertura"
    ET.SubElement(configuration, "IncludeTestAssembly").text = "False"
    coverage = ET.SubElement(configuration, "CodeCoverage")
    includes = ET.SubElement(ET.SubElement(coverage, "ModulePaths"), "Include")
    for assembly in assemblies:
        ET.SubElement(includes, "ModulePath").text = r"(^|.*[/\\])" + re.escape(assembly) + r"\.(dll|exe)$"
    ET.SubElement(coverage, "CollectFromChildProcesses").text = "True"
    ET.indent(root)
    ET.ElementTree(root).write(path, encoding="utf-8", xml_declaration=True)
    return {"settings": path.name, "sha256": hashlib.sha256(path.read_bytes()).hexdigest(), "assemblies": assemblies}


def prepare_coverage(directory, steps):
    paths = project_files(ROOT)
    list_file = directory / "coverage-projects.txt"
    list_file.write_text("\n".join(str(path) for path in paths) + "\n")
    command = ["dotnet", "msbuild", "tests/Pole.Tests.Architecture/ProjectInputs.proj",
               "-getTargetResult:CollectArchitectureInputs", "-nologo", "-maxcpucount:1", "-nodeReuse:false",
               f"-property:PoleProjectListFile={list_file}", "-property:PoleCollectCompilerInputs=false"]
    execute("coverage-metadata", command, directory, steps)
    try:
        data = json.loads((directory / "coverage-metadata.log").read_text())
        items = data["TargetResults"]["CollectArchitectureInputs"]["Items"]
        observed = [Path(item["ProjectPath"]).resolve() for item in items if item["Kind"] == "Project"]
    except (ValueError, KeyError, TypeError) as error:
        raise GateError("Invalid coverage metadata; inspect coverage-metadata.log") from error
    if sorted(observed) != paths:
        raise GateError("Coverage metadata inventory differs from the discovered projects")
    settings = directory / "coverage.runsettings"
    evidence = write_coverage_settings(items, settings)
    (directory / "coverage-settings.json").write_text(json.dumps(evidence, indent=2) + "\n")
    return settings, evidence


def read_coverage_reports(directory, allowed_assemblies):
    reports = list(directory.rglob("*.cobertura.xml"))
    modules = set()
    if not reports:
        raise GateError(f"Missing coverage report for {directory.name}")
    for report in reports:
        root = ET.parse(report).getroot()
        if root.tag != "coverage":
            raise GateError(f"Invalid coverage report for {directory.name}")
        modules.update(package.get("name", "") for package in root.findall("./packages/package"))
    unexpected = modules - set(allowed_assemblies)
    if unexpected:
        raise GateError(f"Coverage contains excluded modules: {sorted(unexpected)}")
    return sorted(modules)


def read_trx(path):
    tree = ET.parse(path)
    namespace = {"t": "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"}
    counter = tree.find(".//t:Counters", namespace)
    if counter is None:
        raise GateError(f"Missing test counters: {path}")
    counts = {key: int(counter.get(key, "0")) for key in ("total", "executed", "passed", "failed", "notExecuted", "aborted", "error")}
    summary = tree.find(".//t:ResultSummary", namespace)
    results = tree.findall(".//t:UnitTestResult", namespace)
    if summary is None or summary.get("outcome") not in ("Completed", "Passed"):
        raise GateError(f"Test run did not complete successfully: {path}")
    if counts["total"] == 0 or counts["passed"] != counts["total"] or counts["executed"] != counts["total"]:
        failures = [node.get("testName", "unknown") for node in tree.findall(".//t:UnitTestResult", namespace) if node.get("outcome") != "Passed"]
        raise GateError(f"Tests failed or were skipped: {counts}; {', '.join(failures)}")
    if any(counts[key] for key in ("failed", "notExecuted", "aborted", "error")):
        raise GateError(f"Unsuccessful test counters: {counts}")
    if len(results) != counts["total"] or any(node.get("outcome") != "Passed" for node in results):
        raise GateError("TRX results disagree with successful counters")
    return counts


def read_vitest(path):
    result = json.loads(path.read_text())
    total = result.get("numTotalTests", 0)
    if not result.get("success") or total <= 0 or result.get("numPassedTests") != total:
        raise GateError("Frontend tests failed, were skipped, or were not discovered")
    if result.get("numPendingTests", 0) or result.get("numTodoTests", 0) or result.get("numFailedTests", 0):
        raise GateError("Frontend tests include failed, pending, or todo cases")
    return {"total": total, "passed": total}


def read_ui_junit(path):
    """Playwright UI tests must discover at least one test and pass every one without skips."""
    root = ET.parse(path).getroot()
    suites = [root] if root.tag == "testsuite" else root.findall("testsuite")
    counts = {key: sum(int(suite.get(key, 0)) for suite in suites) for key in ("tests", "failures", "errors", "skipped")}
    if counts["tests"] <= 0:
        raise GateError("Frontend UI tests were not discovered")
    if counts["failures"] or counts["errors"] or counts["skipped"]:
        raise GateError("Frontend UI tests include failed, errored, or skipped cases")
    return {"total": counts["tests"], "passed": counts["tests"]}


def check_backend_reports(directory, root=ROOT, profile="full", lane="all", projects=None):
    expected = set()
    chosen = selected_projects(profile, root, lane) if projects is None else projects
    for project in chosen:
        path = root / project
        assembly = ET.parse(path).findtext(".//AssemblyName") or path.stem
        expected.add(assembly.lower())
    observed = set()
    reports = sorted(directory.rglob("*.trx"))
    for report in reports:
        read_trx(report)
        tree = ET.parse(report)
        for method in tree.findall(".//{*}TestMethod"):
            codebase = method.get("codeBase", "").replace("\\", "/")
            if codebase:
                observed.add(Path(codebase).stem.lower())
    if observed != expected:
        raise GateError(f"Backend report inventory differs: missing={sorted(expected - observed)}, unexpected={sorted(observed - expected)}")
    if any(project_group(project) == "e2e" for project in chosen):
        check_e2e_lane(directory, profile, root, lane)
    print(f"Validated zero failures/skips in {len(reports)} backend reports.")


def write_lane_receipt(directory, destination, profile, lane):
    """Publishable lane evidence: inventory, counters and E2E plan only, never TRX output or logs."""
    manifest = json.loads((directory / "backend-manifest.json").read_text())
    if manifest.get("status") != "passed" or manifest.get("profile") != profile or manifest.get("lane", "all") != lane:
        raise GateError("The backend manifest does not record a passed run of this profile and lane")
    receipt = {"version": 1, "head": os.environ.get("GITHUB_SHA") or git("rev-parse", "HEAD"), "profile": profile,
               "lane": lane, "shard": manifest.get("shard", "1/1"), "status": "passed",
               "projects": manifest["projects"], "tests": manifest["tests"]}
    if "e2e" in manifest:
        receipt["e2e"] = manifest["e2e"]
    destination.parent.mkdir(parents=True, exist_ok=True)
    destination.write_text(json.dumps(receipt, indent=2) + "\n")


def check_backend_lanes(directory, root=ROOT, profile="pr", shards=None):
    """Every CI backend job of the profile passed once, together covering exactly the selected projects."""
    receipts = [json.loads(path.read_text()) for path in sorted(directory.rglob(LANE_RECEIPT))]
    observed = sorted((receipt.get("lane"), receipt.get("shard")) for receipt in receipts)
    expected = sorted((job["lane"], job["shard"]) for job in ci_matrix(profile, shards))
    if observed != expected:
        raise GateError(f"Backend lane receipts differ from the {profile} CI jobs: expected={expected}, observed={observed}")
    if len({receipt.get("head") for receipt in receipts}) != 1:
        raise GateError("Backend lane receipts come from different commits")
    covered = []
    for receipt in receipts:
        if receipt.get("version") != 1 or receipt.get("profile") != profile or receipt.get("status") != "passed":
            raise GateError(f"Backend lane {receipt.get('lane')} {receipt.get('shard')} did not pass the {profile} profile")
        if set(receipt["projects"]) != set(selected_projects(profile, root, receipt["lane"])):
            raise GateError(f"Backend lane {receipt['lane']} ran a different project inventory")
        for project in receipt["projects"]:
            counts = receipt["tests"].get(project) or {}
            if not counts.get("total") or counts.get("passed") != counts["total"]:
                raise GateError(f"Backend lane {receipt['lane']} has no successful counters for {project}")
        if receipt["lane"] != "e2e" or receipt["shard"] == "1/1":
            covered.extend(receipt["projects"])
    e2e = [receipt for receipt in receipts if receipt["lane"] == "e2e" and receipt["shard"] != "1/1"]
    if e2e:
        check_e2e_shards([receipt.get("e2e") or {} for receipt in e2e], profile)
        covered.extend(e2e[0]["projects"])
    if len(covered) != len(set(covered)) or set(covered) != set(selected_projects(profile, root)):
        raise GateError("Backend lanes do not cover each selected project exactly once")
    print(f"Validated {len(receipts)} backend lane receipts for the {profile} profile.")


def check_e2e_shards(lanes, profile):
    """Shards of one listed suite must plan disjoint classes and together run every unexcluded scenario."""
    expected = E2E_LANES[profile]
    if any(lane.get("mode") != expected["mode"] or lane.get("filter") != expected.get("filter") for lane in lanes):
        raise GateError(f"E2E shards do not record the {expected['mode']} cluster mode the {profile} profile requires")
    identities = {(lane.get("suite"), lane.get("listed"), tuple(lane.get("excluded", ()))) for lane in lanes}
    if len(identities) != 1 or None in next(iter(identities))[:2]:
        raise GateError("E2E shards were planned from different scenario listings")
    classes = [name for lane in lanes for name in lane.get("classes", ())]
    planned = [test for lane in lanes for test in lane.get("planned", ())]
    if len(classes) != len(set(classes)) or len(planned) != len(set(planned)):
        raise GateError("E2E shards overlap")
    if any(test_class(test) not in lane.get("classes", ()) for lane in lanes for test in lane.get("planned", ())):
        raise GateError("An E2E shard planned a scenario outside its classes")
    if len(planned) != lanes[0]["listed"] - len(lanes[0].get("excluded", ())):
        raise GateError("E2E shards do not cover every unexcluded scenario")


def changed_csharp(base):
    # Files that only the base changed since the branch started do not belong to this change.
    base = git("merge-base", base, "HEAD")
    paths = set()
    for args in (("diff", "--name-only", "--diff-filter=ACMR", base), ("ls-files", "--others", "--exclude-standard")):
        paths.update(git(*args).splitlines())
    return sorted(p for p in paths if p.endswith(".cs") and (ROOT / p).is_file())


def execute(name, command, directory, steps, environment=None):
    log = directory / f"{name}.log"
    print(f"Running {name}; log: {log.relative_to(ROOT)}", flush=True)
    start = time.monotonic()
    stop = threading.Event()
    samples = {"peak_used_bytes": 0, "minimum_available_bytes": 0}
    sampler = threading.Thread(target=sample_host_memory, args=(stop, samples), daemon=True) if name == "build" else None
    if sampler:
        sampler.start()
    try:
        with log.open("w") as stream:
            result = subprocess.run(command, cwd=ROOT, stdout=stream, stderr=subprocess.STDOUT, env=environment)
    finally:
        stop.set()
        if sampler:
            sampler.join()
    step = {"name": name, "command": command, "exit_code": result.returncode, "seconds": round(time.monotonic() - start, 2), "log": str(log.relative_to(ROOT))}
    if sampler:
        step["host_memory"] = samples
    steps.append(step)
    if result.returncode:
        raise GateError(f"{name} failed (exit {result.returncode}); inspect {log.relative_to(ROOT)}")


@contextmanager
def host_slot(kind, name):
    """Hold a machine-wide slot for heavy local work when the optional `slot` command is installed.

    The queue only orders work across parallel sessions. It never changes what runs, so a missing or
    broken queue is not a gate failure. Never nest calls: the inner one would wait for the outer one."""
    command = None if os.environ.get("CI") or os.environ.get(HOST_SLOT_VARIABLE) == "off" else shutil.which("slot")
    if not command:
        yield
        return
    unavailable = f"Host slot queue is unavailable; running {name} without it."
    print(f"Requesting a host slot for {name}; {HOST_SLOT_VARIABLE}=off disables the queue.", flush=True)
    try:
        # The holder exits when this pipe closes, so a killed gate cannot keep the slot.
        holder = subprocess.Popen([command, "hold", kind, "--label", f"quality gate: {name}"], cwd=ROOT, text=True,
                                  stdin=subprocess.PIPE, stdout=subprocess.PIPE)
    except OSError:
        holder = None
    if holder is None:
        # Outside the handler above, so an OSError from the work itself still fails the gate.
        print(unavailable, flush=True)
        yield
        return
    with holder:
        if holder.stdout.readline().strip() != "acquired":
            print(unavailable, flush=True)
        yield


def format_command(base, fix=False):
    paths = changed_csharp(base)
    if not paths:
        return None
    return [sys.executable, "scripts/cleanupcode.py", "--write" if fix else "--check", "--", *paths]


def save_receipt(receipt):
    ARTIFACTS.mkdir(parents=True, exist_ok=True)
    temporary = RECEIPT.with_suffix(".tmp")
    temporary.write_text(json.dumps(receipt, indent=2) + "\n")
    temporary.replace(RECEIPT)


def draft_matches(receipt, selection):
    """Draft evidence covers a diff only for the same touched projects, frontend and template inputs."""
    return (receipt.get("projects") == draft_projects(selection)
            and frontend_changed(selection) == ("frontend" in receipt.get("tests", {}))
            and (not template_inputs(selection) or receipt.get("validated", {}).get("template", False)))


def review_base(base):
    """Where the change starts. New commits on the target alone move neither this point nor the diff."""
    try:
        base_sha = git("rev-parse", "--verify", "--quiet", f"{base}^{{commit}}")
    except subprocess.CalledProcessError as error:
        raise GateError(f"The target {base} does not exist; fetch it, or run the gate with --base and another target") from error
    try:
        starts = git("merge-base", "--all", base_sha, "HEAD").splitlines()
    except subprocess.CalledProcessError as error:
        if error.returncode != 1:
            raise
        starts = []  # Git's answer for unrelated histories.
    if len(starts) != 1:
        raise GateError(f"The branch and {base} have {len(starts)} merge bases, so the change has no single start; rebase the branch")
    # A bare commit has no branch name. It can be verified, but no pull request can target it.
    return {"target": git("rev-parse", "--symbolic-full-name", base) or base_sha, "base_sha": base_sha, "diff_base_sha": starts[0]}


def target_notice(receipt):
    """Say that the target moved since the run, so that nobody takes the evidence for a test of the combination."""
    current = review_base(receipt["base"])
    if current["base_sha"] == receipt["base_sha"]:
        return None
    count = int(git("rev-list", "--count", f"{receipt['base_sha']}..{current['base_sha']}"))
    return (f"{receipt['base']} moved since this evidence ({count} new commit{'' if count == 1 else 's'}). "
            f"The branch still starts at {receipt['diff_base_sha'][:9]}, so its files and diff are the same and "
            "the evidence stays valid. Pull request CI tests the combination.")


def require_current_receipt():
    if not RECEIPT.exists():
        raise GateError("No current test evidence; run scripts/quality_gate.py run with the required profile")
    receipt = json.loads(RECEIPT.read_text())
    if receipt.get("status") != "passed":
        raise GateError(receipt.get("failure", "The selected local gate has not passed"))
    if not receipt.get("target") or not receipt.get("diff_base_sha"):
        raise GateError("The evidence comes from an older version of the gate; run the gate again")
    # Before the sources: a rebase usually changes them too, and its message should name the rebase.
    current = review_base(receipt["base"])
    if current["target"] != receipt["target"]:
        raise GateError(f"{receipt['base']} now means {current['target']}, not {receipt['target']} as in the tested run; "
                        "run the gate again")
    start = current["diff_base_sha"]
    if start != receipt["diff_base_sha"]:
        raise GateError(f"The merge base with {receipt['base']} changed from {receipt['diff_base_sha'][:9]} to {start[:9]} "
                        "(rebase, merge or rewritten target); run the gate again")
    if receipt.get("fingerprint") != source_fingerprint():
        raise GateError("Sources changed; run the gate to validate the delta or rerun the selected suites")
    if receipt.get("mode", "all") in ("reduced", "draft"):
        required = scope.plan(receipt["base"], ROOT)
        validated = receipt.get("validated", {})
        template = template_inputs(required) if receipt.get("mode") == "draft" else required["template"]
        if (required["behavioral"] and not validated.get("behavioral")) or (template and not validated.get("template")):
            raise GateError("Reduced evidence does not cover the complete PR diff")
        if receipt.get("mode") == "draft" and not draft_matches(receipt, required):
            raise GateError("Draft evidence no longer matches the projects and frontend touched by the diff")
    elif receipt.get("projects") != selected_projects(receipt.get("profile", "full")):
        raise GateError("Test project inventory changed; rerun the full local gate")
    return receipt


def require_publication_base(receipt, branch):
    # Two branches can share a merge base, so the evidence must name the target itself.
    if receipt["target"] != f"refs/remotes/origin/{branch}":
        raise GateError(f"The evidence is for {receipt['base']}, not for the pull request target {branch}; "
                        f"use open-pr --base with the tested target, or run the gate with run --base origin/{branch}")


def capture_headroom(directory, phase, include_lab=True):
    """Record scalar capacity/condition evidence, never kubeconfigs or native payloads."""
    disk = shutil.disk_usage(ROOT)
    memory = {}
    try:
        for line in Path("/proc/meminfo").read_text().splitlines():
            key, value = line.split(":", 1)
            if key in ("MemTotal", "MemAvailable"):
                memory[key] = int(value.split()[0]) * 1024
    except (OSError, ValueError):
        pass
    result = {"phase": phase, "disk_total": disk.total, "disk_free": disk.free, "memory": memory, "targets": []}
    state_path = Path(os.environ.get("POLE_K8S_LAB_STATE", ROOT / ".tmp/kubernetes-lab/state.json"))
    if include_lab:
        try:
            state = json.loads(state_path.read_text())
            for target in state.get("targets", [])[:8]:
                item = {"id": hashlib.sha256(target["key"].encode()).hexdigest(), "nodes": []}
                result["targets"].append(item)
                try:
                    command = [state["tools"]["kubectlPath"], "--kubeconfig", target["kubeconfigPath"],
                               "--context", target["context"], "get", "nodes", "-o", "json", "--request-timeout=3s"]
                    completed = subprocess.run(command, cwd=ROOT, capture_output=True, timeout=5)
                    item["exit_code"] = completed.returncode
                    if completed.returncode == 0:
                        for node in json.loads(completed.stdout).get("items", [])[:32]:
                            conditions = {condition.get("type"): condition.get("status") for condition in node.get("status", {}).get("conditions", [])}
                            item["nodes"].append({name: conditions[name] == "True" for name in ("Ready", "DiskPressure", "MemoryPressure")
                                                  if conditions.get(name) in ("True", "False")})
                    else:
                        item["unavailable"] = True
                except (OSError, ValueError, KeyError, subprocess.TimeoutExpired):
                    item["unavailable"] = True
        except (OSError, ValueError, KeyError):
            result["lab_unavailable"] = True
    (directory / f"headroom-{phase}.json").write_text(json.dumps(result, indent=2) + "\n")



def sample_host_memory(stop, samples):
    """Track host capacity, including simultaneously running containers and test hosts."""
    while not stop.is_set():
        try:
            memory = dict(line.split(":", 1) for line in Path("/proc/meminfo").read_text().splitlines())
            total = int(memory["MemTotal"].split()[0]) * 1024
            available = int(memory["MemAvailable"].split()[0]) * 1024
            samples["peak_used_bytes"] = max(samples.get("peak_used_bytes", 0), total - available)
            samples["minimum_available_bytes"] = min((samples.get("minimum_available_bytes") or available), available)
        except (OSError, KeyError, ValueError):
            pass
        stop.wait(0.5)


def run_backend(directory, steps=None, tests=None, profile="full", limits=None,
                integration_max_parallel_threads=None, lane="all", shard="1/1", projects=None, coverage=True):
    """Run every selected project of the lane with bounded per-group concurrency and optional coverage."""
    shard_index, shard_count = parse_shard(shard)
    if shard_count > 1 and lane != "e2e":
        raise GateError("Only the e2e lane can be sharded")
    directory = directory.resolve()
    if not directory.is_relative_to(ROOT):
        raise GateError("Backend results must be inside the workspace")
    directory.mkdir(parents=True, exist_ok=True)
    manifest_path = directory / "backend-manifest.json"
    if manifest_path.exists() or any(directory.rglob("*.trx")):
        raise GateError("Backend results require a fresh directory; previous evidence must be retained")
    steps = steps if steps is not None else []
    tests = tests if tests is not None else {}
    if projects is not None and (lane != "all" or shard_count > 1):
        raise GateError("An explicit project list runs as one unsharded lane")
    projects = selected_projects(profile, lane=lane) if projects is None else projects
    if not projects:
        raise GateError(f"The {lane} lane selects no {profile} projects")
    limits = limits or dict.fromkeys(GROUPS, 1)
    if integration_max_parallel_threads is None:
        integration_max_parallel_threads = gate_settings()["integrationMaxParallelThreads"]
    manifest = {"status": "running", "coverage": coverage, "profile": profile, "parallelism": limits, "projects": projects, "steps": steps, "tests": tests}
    if lane != "all" or shard_count > 1:
        manifest.update(lane=lane, shard=shard)
    manifest["integrationMaxParallelThreads"] = integration_max_parallel_threads
    stop_sampling = threading.Event()
    manifest["host_memory"] = {"peak_used_bytes": 0, "minimum_available_bytes": 0}
    sampler = threading.Thread(target=sample_host_memory, args=(stop_sampling, manifest["host_memory"]), daemon=True)
    sampler.start()
    environment = dict(os.environ)
    environment.setdefault("POLE_TEST_EVIDENCE_DIRECTORY", str(directory / "phases"))
    try:
        if coverage:
            coverage_settings, coverage_evidence = prepare_coverage(directory, steps)
            manifest["coverage_settings"] = coverage_evidence
            manifest["coverage_modules"] = {}
        capture_headroom(directory, "before-backend", include_lab=needs_lab(profile, lane))
        def run_project(index, project):
            name = f"backend-{index}"
            output = directory / name
            command = ["dotnet", "test", project, "--no-build", "--no-restore", "--nologo", "-maxcpucount:1", "-nodeReuse:false",
                       *(["--collect:Code Coverage;Format=Cobertura", "--settings", str(coverage_settings)] if coverage else []),
                       "--logger", "trx;LogFileName=results.trx", "--results-directory", str(output)]
            if Path(project).stem == "Pole.Tests.Integration":
                command.extend(["--", f"xUnit.MaxParallelThreads={integration_max_parallel_threads}"])
            if project_group(project) != "e2e":
                execute(name, command, directory, steps, environment)
                result = read_trx(output / "results.trx")
                return result, read_coverage_reports(output, coverage_evidence["assemblies"]) if coverage else None
            e2e_lane = E2E_LANES[profile]
            lane_environment = {**environment, E2E_MODE_VARIABLE: e2e_lane["mode"]}
            evidence = {"mode": e2e_lane["mode"]}
            planned = None
            filters = []
            if "filter" in e2e_lane or shard_count > 1:
                listing = ["dotnet", "test", project, "--no-build", "--no-restore", "--nologo", "--list-tests"]
                execute(f"{name}-list", listing, directory, steps, lane_environment)
                listed = listed_tests(directory / f"{name}-list.log")
                if not listed:
                    raise GateError(f"Could not list the E2E scenarios of {project}")
                excluded = set()
                if "filter" in e2e_lane:
                    execute(f"{name}-list-excluded", [*listing, "--filter", e2e_lane["excluded"]], directory, steps, lane_environment)
                    excluded = listed_tests(directory / f"{name}-list-excluded.log")
                    if not excluded <= listed:
                        raise GateError(f"Could not list the E2E scenarios of {project}")
                    if not excluded:
                        # Data-plane scenarios exist by design; an empty match means the trait or filter broke.
                        raise GateError(f"The {e2e_lane['excluded']} filter matched no E2E scenarios of {project}")
                    filters.append(e2e_lane["filter"])
                    evidence.update(filter=e2e_lane["filter"], listed=len(listed), excluded=sorted(excluded))
                planned = listed - excluded
                if shard_count > 1:
                    classes = assign_shards({test_class(test) for test in listed}, shard_count, load_shard_weights(e2e_lane["mode"]))[shard_index - 1]
                    planned = {test for test in planned if test_class(test) in classes}
                    if not planned:
                        raise GateError(f"E2E shard {shard} of {project} plans no scenarios")
                    filters.append(class_filter(classes))
                    evidence.update(listed=len(listed), shard=shard, classes=classes, planned=sorted(planned),
                                    suite=hashlib.sha256("\n".join(sorted(listed)).encode()).hexdigest())
                    evidence.setdefault("excluded", sorted(excluded))
            if filters:
                command[3:3] = ["--filter", filters[0] if len(filters) == 1 else "&".join(f"({item})" for item in filters)]
            execute(name, command, directory, steps, lane_environment)
            result = read_trx(output / "results.trx")
            if planned is not None and executed_tests(output / "results.trx") != planned:
                scope = f" shard {shard}" if shard_count > 1 else ""
                raise GateError(f"The {e2e_lane['mode']} E2E run{scope} of {project} did not execute exactly the unexcluded scenarios it planned")
            manifest["e2e"] = evidence
            return result, read_coverage_reports(output, coverage_evidence["assemblies"]) if coverage else None

        for group in GROUPS:
            jobs = [(index, project) for index, project in enumerate(projects) if project_group(project) == group]
            if not jobs:
                continue
            with host_slot(HOST_SLOTS[group], f"{group} tests"):
                capture_headroom(directory, f"before-{group}", include_lab=needs_lab(profile, lane))
                failures = []
                with ThreadPoolExecutor(max_workers=limits[group]) as pool:
                    pending = {pool.submit(run_project, index, project): project for index, project in jobs}
                    for future in as_completed(pending):
                        project = pending[future]
                        try:
                            tests[project], modules = future.result()
                            if coverage:
                                manifest["coverage_modules"][project] = modules
                        except Exception as error:
                            failures.append(f"{project}: {error}")
                        manifest_path.write_text(json.dumps(manifest, indent=2) + "\n")
            if failures:
                raise GateError("\n".join(failures))
        check_backend_reports(directory, ROOT, profile, lane, projects)
        manifest["status"] = "passed"
        return tests
    finally:
        stop_sampling.set()
        sampler.join()
        failing = sys.exc_info()[0] is not None
        if manifest["status"] != "passed":
            manifest["status"] = "failed"
        try:
            capture_headroom(directory, "after-backend" if manifest["status"] == "passed" else "failed-backend", include_lab=needs_lab(profile, lane))
        except OSError:
            # A diagnostic write failure must not replace the failing test command.
            manifest["headroom_unavailable"] = True
        try:
            manifest_path.write_text(json.dumps(manifest, indent=2) + "\n")
        except OSError:
            if not failing:
                raise


def run_shell_tests(profile, directory, steps):
    if profile == "pr":
        # Only these scripts exercise fixtures without starting or connecting to a cluster.
        lab_tests = ROOT / "infrastructure/kubernetes-lab/tests"
        scripts = [lab_tests / name for name in (
            "audit-containers.sh", "harbor-dns.sh", "lifecycle-lock.sh", "recovery.sh", "seaweedfs-overlay.sh", "stop.sh", "verification-port-forward.sh",
        )]
    else:
        scripts = sorted((ROOT / "infrastructure").glob("**/tests/*.sh"))
    for index, script in enumerate(scripts):
        execute(f"shell-{index}-{script.stem}", ["bash", str(script)], directory, steps)


def run_full(base, profile="full", config=None):
    started = time.monotonic()
    ARTIFACTS.mkdir(parents=True, exist_ok=True)
    directory = ARTIFACTS / time.strftime("%Y%m%d-%H%M%S")
    directory.mkdir()
    receipt = {"status": "running", "profile": profile, "base": base, **review_base(base), "fingerprint": source_fingerprint(), "steps": [], "tests": {}}
    receipt.update(version=2, mode="all", tested_head=git("rev-parse", "HEAD"),
                   committed=git("status", "--porcelain") == "",
                   validated={"behavioral": True, "template": True})
    save_receipt(receipt)  # An interrupted run invalidates older success evidence.
    steps = receipt["steps"]
    try:
        settings = gate_settings(config)
        receipt["configuration"] = settings
        projects = selected_projects(profile)
        receipt["projects"] = projects
        execute("automation", [sys.executable, "scripts/run_script_tests.py", str(directory / "scripts.json")], directory, steps)
        if profile == "full":
            capture_headroom(directory, "before-lab", include_lab=False)
            execute("lab-verify", ["bash", "infrastructure/kubernetes-lab/lab.sh", "verify"], directory, steps)
            capture_headroom(directory, "after-lab")
        run_shell_tests(profile, directory, steps)
        execute("frontend-install", ["npm", "ci", "--prefix", "src/api/frontend"], directory, steps)
        with host_slot("build", "build"):
            execute("restore", ["dotnet", "restore", "Pole.slnx", *build_options(settings["buildMaxCpuCount"])], directory, steps)
            execute("build", ["dotnet", "build", "Pole.slnx", "--no-restore", *build_options(settings["buildMaxCpuCount"])], directory, steps)
            execute("dotnet-tools-restore", ["dotnet", "tool", "restore"], directory, steps)
            execute("openapi-snapshot", [sys.executable, "scripts/openapi_snapshot.py", "--check"], directory, steps)
        diff_base = receipt["diff_base_sha"]
        execute("documents", [sys.executable, "scripts/check_change_documents.py", "--base", diff_base], directory, steps)
        execute("format", [sys.executable, "scripts/format_changed.py", "--base", diff_base, "--check"], directory, steps)
        template_directory = ROOT / ".artifacts/feature-template" / directory.name
        with host_slot("build", "feature-template"):
            execute("feature-template", [sys.executable, "scripts/check_feature_template.py",
                    "--results-directory", str(template_directory)], directory, steps)
        generated = load_template_report(template_directory / "result.json", "complete", receipt["fingerprint"])
        receipt["generated_tests"] = generated["tests"]
        run_backend(directory, steps, receipt["tests"], profile,
                    {group: settings[group] for group in GROUPS}, settings["integrationMaxParallelThreads"])
        backend = directory / "backend-manifest.json"
        if backend.exists() and "e2e" in (lane := json.loads(backend.read_text())):
            receipt["e2e"] = lane["e2e"]
        with host_slot("unit", "frontend"):
            frontend_report = directory / "frontend.json"
            execute("frontend-tests", ["npm", "test", "--prefix", "src/api/frontend", "--", "--reporter=json", f"--outputFile={frontend_report}"], directory, steps)
            receipt["tests"]["frontend"] = read_vitest(frontend_report)
            execute("frontend-build", ["npm", "run", "build", "--prefix", "src/api/frontend"], directory, steps)
            ui_report = directory / "frontend-ui.junit.xml"
            execute("frontend-ui-tests", ["npm", "run", "test:ui", "--prefix", "src/api/frontend"], directory, steps,
                    {**os.environ, "PLAYWRIGHT_JUNIT_OUTPUT_FILE": str(ui_report)})
            receipt["tests"]["frontend-ui"] = read_ui_junit(ui_report)
            execute("frontend-lint", ["npm", "run", "lint", "--prefix", "src/api/frontend"], directory, steps)
        if profile == "full":
            execute("resource-audit", ["bash", "infrastructure/kubernetes-lab/lab.sh", "audit-tests"], directory, steps)
        execute("diff-check", ["git", "diff", "--check", diff_base], directory, steps)
        if receipt["fingerprint"] != source_fingerprint():
            raise GateError("Sources changed while tests ran; full evidence is stale")
        receipt["status"] = "passed"
        print(f"All {profile}-profile projects and frontend tests passed with zero skips.")
    except (GateError, OSError, ValueError, ET.ParseError) as error:
        receipt["status"] = "failed"
        receipt["failure"] = str(error)
        raise GateError(str(error)) from error
    finally:
        receipt["seconds"] = round(time.monotonic() - started, 2)
        if receipt["status"] != "passed":
            try:
                capture_headroom(directory, "failed-run", include_lab=profile == "full")
            except OSError:
                pass
        save_receipt(receipt)


def run_draft(selection, receipt, directory, config=None):
    """Fast local evidence before a draft PR; PR CI runs the complete pr profile."""
    steps = receipt["steps"]
    settings = gate_settings(config)
    receipt["configuration"] = settings
    projects = draft_projects(selection)
    receipt["projects"] = projects
    run_shell_tests("pr", directory, steps)
    with host_slot("build", "build"):
        execute("restore", ["dotnet", "restore", "Pole.slnx", *build_options(settings["buildMaxCpuCount"])], directory, steps)
        execute("build", ["dotnet", "build", "Pole.slnx", "--no-restore", *build_options(settings["buildMaxCpuCount"])], directory, steps)
        execute("openapi-snapshot", [sys.executable, "scripts/openapi_snapshot.py", "--check"], directory, steps)
    run_backend(directory, steps, receipt["tests"], "draft", {group: settings[group] for group in GROUPS},
                settings["integrationMaxParallelThreads"], projects=projects, coverage=False)
    if frontend_changed(selection):
        with host_slot("unit", "frontend"):
            report = directory / "frontend.json"
            execute("frontend-tests", ["npm", "test", "--prefix", "src/api/frontend", "--", "--reporter=json",
                                       f"--outputFile={report}"], directory, steps)
            receipt["tests"]["frontend"] = read_vitest(report)
            execute("frontend-lint", ["npm", "run", "lint", "--prefix", "src/api/frontend"], directory, steps)
            execute("frontend-build", ["npm", "run", "build", "--prefix", "src/api/frontend"], directory, steps)
    receipt["validated"]["behavioral"] = True


def run_structural_checks(selection, directory, steps):
    execute("documents", [sys.executable, "scripts/check_change_documents.py", "--base",
                          selection["diff_base_sha"]], directory, steps)
    execute("frontend-install", ["npm", "ci", "--prefix", "src/api/frontend"], directory, steps)
    if any(item["path"].endswith(".cs") for item in selection["files"]):
        execute("dotnet-tools-restore", ["dotnet", "tool", "restore"], directory, steps)
    execute("format", [sys.executable, "scripts/format_changed.py", "--base",
                       selection["diff_base_sha"], "--check"], directory, steps)
    execute("diff-check", ["git", "diff", "--check", selection["diff_base_sha"]], directory, steps)


def reusable_receipt(previous, selection, profile="pr"):
    if (not previous or previous.get("status") != "passed" or not previous.get("committed")
            or any(not previous.get(key) or previous[key] != selection[key] for key in ("target", "diff_base_sha"))):
        return None
    if selection["behavioral"] and PROFILE_RANK.get(previous.get("profile"), -1) < PROFILE_RANK[profile]:
        return None
    if previous.get("mode") == "draft" and not draft_matches(previous, selection):
        return None
    try:
        tested = scope.committed_tree(ROOT, previous["tested_head"])
        if scope.fingerprint(tested) != previous["fingerprint"]:
            return None
        current = scope.working_tree(ROOT)
        if selection.get("fingerprint") and scope.fingerprint(current) != selection["fingerprint"]:
            return None
        delta = scope.classify_trees(tested, current)
    except (KeyError, ValueError, subprocess.CalledProcessError):
        return None
    if any(item["kind"] not in {"documentation", "formatting", "template-format"} for item in delta["files"]):
        return None
    validated = previous.get("validated", {})
    if selection["behavioral"] and not validated.get("behavioral"):
        return None
    template = template_inputs(selection) if previous.get("mode") == "draft" else selection["template"]
    if template and not validated.get("template"):
        return None
    return delta


def run_selected(base, profile="pr", config=None):
    previous = json.loads(RECEIPT.read_text()) if RECEIPT.exists() else None
    save_receipt({"status": "running", "base": base})
    start = review_base(base)
    selection = {**scope.plan(base, ROOT, force_full=profile == "full"), **start}
    reuse = None if profile == "full" else reusable_receipt(previous, selection, profile)
    if selection["behavioral"] and reuse is None and profile != "draft":
        run_full(base, profile, config)
        return
    draft = selection["behavioral"] and reuse is None
    ARTIFACTS.mkdir(parents=True, exist_ok=True)
    directory = ARTIFACTS / str(time.time_ns())
    directory.mkdir()
    reused_mode = previous.get("mode", "all") if reuse is not None and selection["behavioral"] else None
    receipt = {"version": 2, "mode": "draft" if draft or reused_mode == "draft" else "all" if reused_mode else "reduced",
               "profile": profile, "selection": selection, "base": base,
               **{key: selection[key] for key in ("target", "base_sha", "diff_base_sha")},
               "fingerprint": selection["fingerprint"], "status": "running", "steps": [], "tests": {},
               "projects": [], "tested_head": git("rev-parse", "HEAD"),
               "committed": git("status", "--porcelain") == "", "validated": {}}
    if reuse is not None:
        receipt["profile"] = previous["profile"]
        for key in ("tests", "projects", "validated"):
            receipt[key] = previous[key]
        if "generated_tests" in previous:
            receipt["generated_tests"] = previous["generated_tests"]
        receipt["reused"] = {"from_head": previous["tested_head"], "from_fingerprint": previous["fingerprint"],
                             "to_head": receipt["tested_head"], "delta": reuse["files"]}
    save_receipt(receipt)
    try:
        if source_fingerprint() != receipt["fingerprint"]:
            raise GateError("Inputs changed after classification")
        run_structural_checks(selection, directory, receipt["steps"])
        if selection["automation"] and reuse is None:
            report = directory / "scripts.json"
            execute("automation", [sys.executable, "scripts/run_script_tests.py", str(report)], directory, receipt["steps"])
            receipt["tests"]["automation"] = json.loads(report.read_text())
        if draft:
            run_draft(selection, receipt, directory, config)
        drafted = receipt["mode"] == "draft"
        complete_template = template_inputs(selection) if drafted else selection["template"]
        format_template = selection["template_format"] or (drafted and draft_template_format(selection))
        if complete_template or format_template:
            output = ROOT / ".artifacts/feature-template" / directory.name
            command = [sys.executable, "scripts/check_feature_template.py", "--results-directory", str(output)]
            if reuse is not None or not complete_template:
                command.append("--format-only")
            with host_slot("build", "feature-template"):
                execute("feature-template", command, directory, receipt["steps"])
            mode = "format-only" if "--format-only" in command else "complete"
            generated = load_template_report(output / "result.json", mode, receipt["fingerprint"])
            if mode == "complete":
                receipt["generated_tests"] = generated["tests"]
                receipt["validated"]["template"] = True
        if source_fingerprint() != receipt["fingerprint"]:
            raise GateError("Inputs changed during selected verification")
        receipt["status"] = "passed"
    except (GateError, OSError, ValueError, subprocess.CalledProcessError) as error:
        receipt.update(status="failed", failure=str(error))
        raise
    finally:
        save_receipt(receipt)
    print("Selected checks passed. Unselected suites were not required, not reported as passed.")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)
    for name in ("run", "format", "check-format"):
        sub = commands.add_parser(name)
        sub.add_argument("--base", default="origin/master")
        if name == "run":
            sub.add_argument("--profile", choices=RUN_PROFILES, default="draft")
            sub.add_argument("--config", type=Path)
    shell = commands.add_parser("shell-tests")
    shell.add_argument("--profile", choices=PROFILES, required=True)
    commands.add_parser("verify")
    commands.add_parser("check-ci")
    for name in ("plan", "checks"):
        sub = commands.add_parser(name)
        sub.add_argument("--base", default="origin/master")
        sub.add_argument("--force-full", action="store_true")
        sub.add_argument("--force-behavioral", action="store_true")
        if name == "plan":
            sub.add_argument("--output", type=Path)
            sub.add_argument("--github-output", type=Path)
    backend_lane = commands.add_parser("backend")
    backend_lane.add_argument("--results-directory", type=Path, required=True)
    backend_lane.add_argument("--profile", choices=PROFILES, default="full")
    backend_lane.add_argument("--config", type=Path)
    backend_lane.add_argument("--lane", choices=LANES, default="all")
    backend_lane.add_argument("--shard", default="1/1")
    backend_lane.add_argument("--integration-max-parallel-threads", type=int)
    headroom = commands.add_parser("headroom")
    headroom.add_argument("--results-directory", type=Path, required=True)
    headroom.add_argument("--phase", choices=("before-lab", "after-lab", "failed-run"), required=True)
    backend = commands.add_parser("check-backend-reports")
    backend.add_argument("--directory", type=Path, required=True)
    backend.add_argument("--profile", choices=PROFILES, default="full")
    backend.add_argument("--lane", choices=LANES, default="all")
    backend.add_argument("--receipt", type=Path)
    lanes = commands.add_parser("check-backend-lanes")
    lanes.add_argument("--directory", type=Path, required=True)
    lanes.add_argument("--profile", choices=PROFILES, required=True)
    template = commands.add_parser("check-template-report")
    template.add_argument("--report", type=Path, required=True)
    template.add_argument("--mode", choices=("complete", "format-only"), required=True)
    frontend = commands.add_parser("check-frontend-report")
    frontend.add_argument("--report", type=Path, required=True)
    frontend_ui = commands.add_parser("check-frontend-ui-report")
    frontend_ui.add_argument("--report", type=Path, required=True)
    coverage = commands.add_parser("coverage-settings")
    coverage.add_argument("--results-directory", type=Path, required=True)
    publish = commands.add_parser("open-pr")
    publish.add_argument("--base", default="master")
    publish.add_argument("--title", required=True)
    publish.add_argument("--body-file", type=Path, required=True)
    args = parser.parse_args()
    try:
        if args.command == "run":
            run_selected(args.base, args.profile, args.config)
        elif args.command in ("plan", "checks"):
            selection = scope.plan(args.base, ROOT, force_full=args.force_full, force_behavioral=args.force_behavioral)
            if args.command == "plan":
                rendered = json.dumps(selection, indent=2) + "\n"
                if args.output:
                    args.output.parent.mkdir(parents=True, exist_ok=True)
                    args.output.write_text(rendered)
                else:
                    print(rendered)
                if args.github_output:
                    with args.github_output.open("a") as stream:
                        for key in ("behavioral", "template", "template_format", "automation"):
                            stream.write(f"{key}={str(selection[key]).lower()}\n")
                        matrix = ci_matrix("full" if args.force_full else "pr")
                        stream.write(f"backend_matrix={json.dumps({'include': matrix}, separators=(',', ':'))}\n")
            else:
                directory = ARTIFACTS / str(time.time_ns())
                directory.mkdir(parents=True)
                run_structural_checks(selection, directory, [])
                if source_fingerprint() != selection["fingerprint"]:
                    raise GateError("Inputs changed during CI structural checks")
        elif args.command == "check-ci":
            required = scope.validate_ci_needs(json.loads(os.environ["GATE_CI_NEEDS"]))
            print(json.dumps({job: "passed" if selected else "not required" for job, selected in required.items()}))
        elif args.command == "shell-tests":
            directory = ARTIFACTS / str(time.time_ns())
            directory.mkdir(parents=True)
            run_shell_tests(args.profile, directory, [])
        elif args.command == "backend":
            settings = gate_settings(args.config)
            threads = args.integration_max_parallel_threads
            threads = settings["integrationMaxParallelThreads"] if threads is None else threads
            if threads < 1:
                raise GateError("Integration parallelism must be a positive integer")
            run_backend(args.results_directory, profile=args.profile,
                        limits={group: settings[group] for group in GROUPS},
                        integration_max_parallel_threads=threads, lane=args.lane, shard=args.shard)
        elif args.command == "coverage-settings":
            directory = args.results_directory.resolve()
            if not directory.is_relative_to(ROOT):
                raise GateError("Coverage results must be inside the workspace")
            directory.mkdir(parents=True, exist_ok=True)
            if any(directory.iterdir()):
                raise GateError("Coverage settings require a fresh results directory")
            prepare_coverage(directory, [])
        elif args.command == "headroom":
            args.results_directory.mkdir(parents=True, exist_ok=True)
            capture_headroom(args.results_directory, args.phase, include_lab=args.phase != "before-lab")
        elif args.command in ("format", "check-format"):
            command = format_command(args.base, fix=args.command == "format")
            if command:
                result = subprocess.run(command, cwd=ROOT, check=False)
                if result.returncode:
                    raise GateError("CleanupCode formatting failed; inspect the output and .artifacts/cleanupcode/")
        elif args.command == "check-backend-reports":
            check_backend_reports(args.directory, profile=args.profile, lane=args.lane)
            if args.receipt:
                write_lane_receipt(args.directory, args.receipt, args.profile, args.lane)
        elif args.command == "check-backend-lanes":
            check_backend_lanes(args.directory, profile=args.profile)
        elif args.command == "check-template-report":
            report = load_template_report(args.report, args.mode, source_fingerprint())
            print(f"Validated generated {report['mode']} evidence for the current source.")
        elif args.command == "check-frontend-report":
            print(read_vitest(args.report))
        elif args.command == "check-frontend-ui-report":
            print(read_ui_junit(args.report))
        else:
            receipt = require_current_receipt()
            if notice := target_notice(receipt):
                print(notice)
            if args.command == "open-pr":
                require_publication_base(receipt, args.base)
                if git("status", "--porcelain"):
                    raise GateError("Commit the tested changes before opening a PR")
                branch = git("branch", "--show-current")
                if not branch or branch == "master":
                    raise GateError("A task branch is required")
                remote = git("ls-remote", "--exit-code", "origin", f"refs/heads/{branch}").split()
                if not remote or remote[0] != git("rev-parse", "HEAD"):
                    raise GateError("Push the tested commit before opening a PR; remote branch differs")
                # Pull requests start as drafts and become ready once the independent review has no findings.
                subprocess.run(["gh", "pr", "create", "--draft", "--base", args.base, "--head", branch, "--title", args.title,
                                "--body-file", str(args.body_file.resolve())], cwd=ROOT, check=True)
            else:
                print(f"Current {receipt.get('mode', 'all')} verification evidence matches the source tree.")
    except (GateError, OSError, ValueError, subprocess.CalledProcessError) as error:
        print(f"BLOCKED: {error}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
