#!/usr/bin/env bash
set -euo pipefail

project_dir=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
repository_dir=$(cd -- "$project_dir/../.." && pwd)
feed=${SKRYNIA_NUGET_FEED:-"$repository_dir/vendor/skrynia"}
version=${SKRYNIA_PACKAGE_VERSION:-1.0.0-dev.driver313.20261115.16}
expected_sha=${SKRYNIA_PACKAGE_SHA256:-}
artifacts="$repository_dir/bin/skrynia-qualification"
keep=0
while (($#)); do
    case "$1" in
        --version) version=$2; shift 2 ;;
        --sha256) expected_sha=$2; shift 2 ;;
        --feed) feed=$2; shift 2 ;;
        --artifacts) artifacts=$2; shift 2 ;;
        --keep-artifacts) keep=1; shift ;;
        *) printf 'Unknown argument: %s\n' "$1" >&2; exit 2 ;;
    esac
done
known_sha=""
case "$version" in
    1.0.0-dev.driver313.20261113.3) known_sha=66894b76d818ed6659fade66da353e443ddabd08d43fc7d56d78dbe1c68374ca ;;
    1.0.0-dev.driver313.20261113.4) known_sha=b4eec9850f484ddf6d81bd9f2e918d5624e225efa1d22f833e698ae01e68a589 ;;
    1.0.0-dev.driver313.20261114.5) known_sha=fe4c510f7b77c37f94060bc917e35e1c2108533589f602bf21033e883d2df803 ;;
    1.0.0-dev.driver313.20261114.7) known_sha=c5d713e5a7d07f6effd74d29c9f08418e3e6755008bca2ad88133793cde5b4e3 ;;
    1.0.0-dev.driver313.20261114.8) known_sha=021101dadcecfa7f2f436d0397b31979e063cda282920bb421f9668b4ce25f45 ;;
    1.0.0-dev.driver313.20261114.9) known_sha=f5041aec79146f11124f0e77abf6e0a65175f9123de2b7771a181f0ffb8b961b ;;
    1.0.0-dev.driver313.20261115.12) known_sha=3d173131bd0f412e686792b0dca718b01ff59c575c62d31e6a48fc717ffafc15 ;;
    1.0.0-dev.driver313.20261115.16) known_sha=561c74a72a8ba3e28c96f013ba196f76fddefb37b6c3ebd3745d2eef3cb0d7dd ;;
esac
if [[ -n "$known_sha" ]]; then
    if [[ -n "$expected_sha" && "$expected_sha" != "$known_sha" ]]; then
        printf 'The known package hash cannot be overridden for %s.\n' "$version" >&2
        exit 2
    fi
    expected_sha=$known_sha
elif [[ -z "$expected_sha" ]]; then
    printf 'Provide --sha256 for an unrecognized package version.\n' >&2
    exit 2
fi
feed=$(realpath -- "$feed")
artifacts=$(realpath -m -- "$artifacts")
run_dir="$artifacts/run-$(date -u +%Y%m%dT%H%M%SZ)-$$"
mkdir -p -- "$run_dir"
python3 - "$feed" "$run_dir" "$version" "$expected_sha" <<'PY'
import hashlib, json, pathlib, sys, xml.etree.ElementTree as ET
feed, run = map(pathlib.Path, sys.argv[1:3])
version, expected = sys.argv[3:]
package = feed / f'Skrynia.{version}.nupkg'
actual = hashlib.sha256(package.read_bytes()).hexdigest()
if actual != expected:
    raise SystemExit(f'Unexpected package SHA256: {actual}; expected {expected}')
if version == '1.0.0-dev.driver313.20261115.16':
    pcre = feed / 'PCRE.NET.1.6.1.nupkg'
    if hashlib.sha256(pcre.read_bytes()).hexdigest() != '6f2e81cf0ff7e477f5335be4ca31bff89754cce96512d8841e4d6c3813e288b2':
        raise SystemExit('Bundled PCRE.NET SHA256 mismatch')
config = ET.Element('configuration')
sources = ET.SubElement(config, 'packageSources')
ET.SubElement(sources, 'clear')
ET.SubElement(sources, 'add', key='skrynia-local', value=str(feed))
ET.SubElement(sources, 'add', key='nuget.org', value='https://api.nuget.org/v3/index.json')
mapping = ET.SubElement(config, 'packageSourceMapping')
ET.SubElement(mapping, 'clear')
local = ET.SubElement(mapping, 'packageSource', key='skrynia-local')
ET.SubElement(local, 'package', pattern='Skrynia')
ET.SubElement(local, 'package', pattern='PCRE.NET')
ET.SubElement(ET.SubElement(mapping, 'packageSource', key='nuget.org'), 'package', pattern='*')
ET.ElementTree(config).write(run / 'NuGet.Config', encoding='utf-8', xml_declaration=True)
(run / 'package.json').write_text(json.dumps({'package': str(package), 'version': version, 'sha256': actual}, indent=2))
PY
export POLE_SKRYNIA_ARTIFACTS="$run_dir"
export POLE_SKRYNIA_KEEP_ARTIFACTS="$keep"
printf 'Skrynia qualification artifacts: %s\n' "$run_dir"
cd -- "$repository_dir"
git rev-parse HEAD > "$run_dir/pole-base.txt"
dotnet restore "$project_dir/Pole.Tests.Skrynia.csproj" \
    -p:SkryniaHarnessPackageVersion="$version" --configfile "$run_dir/NuGet.Config" --packages "$artifacts/package-cache" \
    --disable-build-servers --nologo -nodeReuse:false > "$run_dir/restore.log" 2>&1 || {
    tail -n 60 "$run_dir/restore.log"; exit 1;
}
python3 - "$artifacts/package-cache" "$version" "$expected_sha" <<'PYVERIFY'
import hashlib, pathlib, sys
version, expected = sys.argv[2:]
package = pathlib.Path(sys.argv[1]) / 'skrynia' / version / f'skrynia.{version}.nupkg'
actual = hashlib.sha256(package.read_bytes()).hexdigest()
if actual != expected:
    raise SystemExit(f'Restored package SHA256 mismatch: {actual}; expected {expected}')
if version == '1.0.0-dev.driver313.20261115.16':
    pcre = pathlib.Path(sys.argv[1]) / 'pcre.net/1.6.1/pcre.net.1.6.1.nupkg'
    if hashlib.sha256(pcre.read_bytes()).hexdigest() != '6f2e81cf0ff7e477f5335be4ca31bff89754cce96512d8841e4d6c3813e288b2':
        raise SystemExit('Restored PCRE.NET SHA256 mismatch')
PYVERIFY
dotnet build "$project_dir/Pole.Tests.Skrynia.csproj" -c Release -p:SkryniaHarnessPackageVersion="$version" --no-restore \
    --disable-build-servers --nologo -nodeReuse:false -maxcpucount:2 \
    --verbosity quiet > "$run_dir/build.log" 2>&1 || {
    tail -n 60 "$run_dir/build.log"; exit 1;
}
dotnet test "$project_dir/Pole.Tests.Skrynia.csproj" -c Release -p:SkryniaHarnessPackageVersion="$version" --no-build --no-restore \
    --nologo --logger 'trx;LogFileName=qualification.trx' \
    --results-directory "$run_dir/TestResults" | tee "$run_dir/test.log"
