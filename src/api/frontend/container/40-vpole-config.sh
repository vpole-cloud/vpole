#!/bin/sh
# Copyright (C) 2026 Victor Shnaider and vPole contributors
# SPDX-License-Identifier: AGPL-3.0-only
#
# Writes the console's runtime settings (src/config/consoleConfig.ts) from VPOLE_* variables.
# nginx serves the file as /config.js. It lives in /tmp so the root filesystem can stay read-only.
set -eu

target=/tmp/vpole-config.js

# JSON string content: escape backslashes and quotes, drop control characters.
escape() {
    printf '%s' "$1" | tr -d '\000-\037' | sed -e 's/\\/\\\\/g' -e 's/"/\\"/g'
}

if [ -z "${VPOLE_KEYCLOAK_URL:-}" ]; then
    echo "40-vpole-config.sh: VPOLE_KEYCLOAK_URL is not set; the console cannot sign in" >&2
fi

{
    printf 'window.__VPOLE_CONFIG__ = {\n'
    printf '  "apiBaseUrl": "%s",\n' "$(escape "${VPOLE_API_BASE_URL:-}")"
    printf '  "keycloakUrl": "%s",\n' "$(escape "${VPOLE_KEYCLOAK_URL:-}")"
    printf '  "keycloakRealm": "%s",\n' "$(escape "${VPOLE_KEYCLOAK_REALM:-pole.control-plane}")"
    printf '  "keycloakClientId": "%s",\n' "$(escape "${VPOLE_KEYCLOAK_CLIENT_ID:-pole.control-plane.ui}")"
    printf '  "realtimeEnabled": "%s"\n' "$(escape "${VPOLE_REALTIME_ENABLED:-true}")"
    printf '}\n'
} > "$target"

echo "40-vpole-config.sh: wrote $target"
