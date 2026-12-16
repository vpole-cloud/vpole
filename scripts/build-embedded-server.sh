#!/usr/bin/env bash
set -euo pipefail
repository_dir=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)
feed=${1:-"$repository_dir/vendor/skrynia"}
feed=$(realpath -- "$feed")
output=${2:-$repository_dir/bin/embedded-server}
output=$(realpath -m -- "$output")
cd -- "$repository_dir"
config=$(python3 scripts/embedded_package.py prepare "$feed" "$output")
dotnet restore src/api/Pole.Server/Pole.Server.csproj \
    --configfile "$config" --packages "$output/package-cache" \
    --disable-build-servers --nologo -nodeReuse:false
python3 scripts/embedded_package.py verify-cache "$output/package-cache"
dotnet publish src/api/Pole.Server/Pole.Server.csproj -c Release --no-restore \
    --disable-build-servers --nologo -nodeReuse:false -maxcpucount:2 -o "$output/app"
printf 'Embedded-capable Pole.Server published to %s/app\n' "$output"
