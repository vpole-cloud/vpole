#!/usr/bin/env bash
# Copyright (C) 2026 Victor Shnaider and vPole contributors
# SPDX-License-Identifier: AGPL-3.0-only

# Infrastructure-free tests of `lab.sh audit-containers`; the container runtime is replaced.
set -Eeuo pipefail
source "$(dirname -- "${BASH_SOURCE[0]}")/../lab.sh"
AUDIT_TEST_TMP="$(mktemp -d)"
trap 'rm -rf -- "${AUDIT_TEST_TMP}"' EXIT
CALLS="${AUDIT_TEST_TMP}/calls"
export POLE_TEST_WORKTREE_ID=ci-audit
select_container_runtime() { :; }
sleep() { :; }
# Lists a leftover until the given number of calls has been made.
run_container() {
    printf '%s\n' "$*" >>"${CALLS}"
    [[ "${RUNTIME_FAILS}" == false ]] || return 1
    [[ "$(wc -l <"${CALLS}")" -gt "${LEFTOVER_CALLS}" ]] || printf 'leaked-mongo\n'
}
audit() {
    : >"${CALLS}"
    # A separate shell keeps errexit active inside the audit, as in the real command.
    set +e
    ( set -e; audit_containers ) >"${AUDIT_TEST_TMP}/output" 2>&1
    STATUS=$?
    set -e
}
fail() { printf '%s\n' "$1" >&2; cat "${AUDIT_TEST_TMP}/output" >&2; exit 1; }

RUNTIME_FAILS=false LEFTOVER_CALLS=0
audit
[[ "${STATUS}" -eq 0 ]] || fail 'A clean runtime must pass.'
grep -F 'label=vpole.cloud/owned-by=pole-tests' "${CALLS}" | grep -qF 'label=test.vpole.cloud/worktree-id=ci-audit' \
    || fail 'The audit must select the containers of this test run.'

LEFTOVER_CALLS=3
audit
[[ "${STATUS}" -eq 0 ]] || fail 'A container that disappears within the wait must pass.'

LEFTOVER_CALLS=1000
audit
[[ "${STATUS}" -ne 0 ]] || fail 'A leftover container must fail.'
grep -qF leaked-mongo "${AUDIT_TEST_TMP}/output" || fail 'The failure must name the container.'

RUNTIME_FAILS=true
audit
[[ "${STATUS}" -ne 0 ]] || fail 'An unavailable runtime must fail, not count as clean.'
printf 'Container audit tests passed (4 cases).\n'
