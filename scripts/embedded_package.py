#!/usr/bin/env python3
"""Verify the immutable Embedded package and prepare its scoped NuGet configuration."""
import argparse
import hashlib
import json
import pathlib
import xml.etree.ElementTree as ET
import zipfile

REPOSITORY = pathlib.Path(__file__).resolve().parents[1]
BUNDLED_FEED = REPOSITORY / "vendor" / "skrynia"
VERSION = "1.0.0-dev.driver313.20261115.16"
PCRE_VERSION = "1.6.1"
PCRE_SHA256 = "6f2e81cf0ff7e477f5335be4ca31bff89754cce96512d8841e4d6c3813e288b2"
SHA256 = "561c74a72a8ba3e28c96f013ba196f76fddefb37b6c3ebd3745d2eef3cb0d7dd"


def verify_digest(path, expected):
    actual = hashlib.sha256(path.read_bytes()).hexdigest()
    if actual != expected:
        raise RuntimeError(f"SHA256 mismatch for {path}: {actual}; expected {expected}")
    return actual


def prepare(feed, output):
    package = feed / f"Skrynia.{VERSION}.nupkg"
    verify_digest(package, SHA256)
    pcre = feed / f"PCRE.NET.{PCRE_VERSION}.nupkg"
    verify_digest(pcre, PCRE_SHA256)
    output.mkdir(parents=True, exist_ok=True)
    metadata = {"path": str(package), "version": VERSION, "sha256": SHA256,
                "pcre": {"path": str(pcre), "version": PCRE_VERSION, "sha256": PCRE_SHA256}}
    (output / "package.json").write_text(json.dumps(metadata, indent=2))
    if feed == BUNDLED_FEED:
        return package, REPOSITORY / "NuGet.Config"
    config = ET.Element("configuration")
    sources = ET.SubElement(config, "packageSources")
    ET.SubElement(sources, "clear")
    ET.SubElement(sources, "add", key="local", value=str(feed))
    ET.SubElement(sources, "add", key="nuget.org", value="https://api.nuget.org/v3/index.json")
    mapping = ET.SubElement(config, "packageSourceMapping")
    ET.SubElement(mapping, "clear")
    local = ET.SubElement(mapping, "packageSource", key="local")
    ET.SubElement(local, "package", pattern="Skrynia")
    ET.SubElement(local, "package", pattern="PCRE.NET")
    public = ET.SubElement(mapping, "packageSource", key="nuget.org")
    ET.SubElement(public, "package", pattern="*")
    config_path = output / "NuGet.Config"
    ET.ElementTree(config).write(config_path)
    return package, config_path


def verify_cache(cache):
    path = cache / "skrynia" / VERSION / f"skrynia.{VERSION}.nupkg"
    verify_digest(path, SHA256)
    verify_digest(cache / "pcre.net" / PCRE_VERSION / f"pcre.net.{PCRE_VERSION}.nupkg", PCRE_SHA256)


def runtime_digest(package):
    with zipfile.ZipFile(package) as archive:
        binary = archive.read("lib/net10.0/Skrynia.dll")
    return hashlib.sha256(binary).hexdigest()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)
    prepare_parser = commands.add_parser("prepare")
    prepare_parser.add_argument("feed", type=pathlib.Path)
    prepare_parser.add_argument("output", type=pathlib.Path)
    cache_parser = commands.add_parser("verify-cache")
    cache_parser.add_argument("cache", type=pathlib.Path)
    args = parser.parse_args()
    if args.command == "prepare":
        _, config_path = prepare(args.feed.resolve(), args.output.resolve())
        print(config_path)
    else:
        verify_cache(args.cache.resolve())


if __name__ == "__main__":
    main()
