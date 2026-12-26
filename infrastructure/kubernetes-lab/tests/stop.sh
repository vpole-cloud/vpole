#!/usr/bin/env bash
# Copyright (C) 2026 Victor Shnaider and vPole contributors
# SPDX-License-Identifier: AGPL-3.0-only

# Infrastructure-free tests of `lab.sh stop`; runtime calls are replaced, not the safety checks.
set -Eeuo pipefail
source "$(dirname -- "${BASH_SOURCE[0]}")/../lab.sh"
TEST_TMP="$(mktemp -d)"
trap 'rm -rf -- "${TEST_TMP}"' EXIT
CALLS="${TEST_TMP}/calls"
LAB_STATE_FILE="${TEST_TMP}/state.json"
LAB_INSTANCE_ID=0123456789abcdef0123456789abcdef
LAB_REGISTRY_CONTAINER_ID="$(printf '%064d' 1)"
KUBECTL_BIN=fake_kubectl

prepare_runtime() { :; }
validate_state_contract() {
    PROFILE=multi
    PROFILE_CLUSTER_NAMES=(one two)
}
run_container() {
    case "$1" in
        ps) [[ "$*" == *cluster=one* ]] && printf 'node-one' || printf 'node-two' ;;
        inspect)
            case "$4" in
                '{{.State.Running}}')
                    case "$2" in
                        node-one) printf '%s' "${ONE_RUNNING}" ;;
                        node-two) printf '%s' "${TWO_RUNNING}" ;;
                        *) printf '%s' "${REGISTRY_RUNNING}" ;;
                    esac ;;
                '{{index .Config.Labels "k3d.cluster"}}') printf '%s' "${2#node-}" ;;
                '{{index .Config.Labels "vpole.cloud/owned-by"}}') printf kubernetes-lab ;;
                '{{index .Config.Labels "test.vpole.cloud/lab-instance-id"}}')
                    [[ "$2" == node-two ]] && printf '%s' "${TWO_INSTANCE}" || printf '%s' "${LAB_INSTANCE_ID}" ;;
                '{{.Id}}') printf '%s' "${REGISTRY_ID}" ;;
                '{{index .Config.Labels "k3d.role"}}') printf registry ;;
                *) printf 'Unexpected inspect: %s\n' "$*" >&2; return 90 ;;
            esac ;;
        stop) printf 'container %s\n' "$*" >>"${CALLS}" ;;
        *) printf 'Unexpected runtime call: %s\n' "$*" >&2; return 90 ;;
    esac
}
run_k3d() {
    case "$1 $2" in
        'registry list') printf '%s\n' "${LAB_REGISTRY_NAME}" ;;
        'cluster stop') printf 'k3d %s\n' "$*" >>"${CALLS}" ;;
        *) printf 'Unexpected k3d call: %s\n' "$*" >&2; return 90 ;;
    esac
}
fake_kubectl() {
    [[ "$*" == *'get namespaces --selector vpole.cloud/owned-by=pole-tests --output name' ]] \
        || { printf 'Unexpected kubectl call: %s\n' "$*" >&2; return 90; }
    [[ "${KUBECTL_FAILS}" == false ]] || return 1
    [[ "$*" != *'k3d-two'* ]] || printf '%s' "${TWO_NAMESPACES}"
}
reset_case() {
    : >"${CALLS}"
    : >"${LAB_STATE_FILE}"
    ONE_RUNNING=true TWO_RUNNING=true REGISTRY_RUNNING=true
    TWO_INSTANCE="${LAB_INSTANCE_ID}" REGISTRY_ID="${LAB_REGISTRY_CONTAINER_ID}"
    TWO_NAMESPACES='' KUBECTL_FAILS=false
}
assert_calls() {
    [[ "$(cat "${CALLS}")" == "$1" ]] || { printf 'Expected <%s>, got <%s>\n' "$1" "$(cat "${CALLS}")" >&2; exit 1; }
}
assert_rejected() {
    local message="$1"
    shift
    # A separate shell context keeps die's exit from ending this test process.
    if ( "$@" ) >"${TEST_TMP}/failure" 2>&1; then
        printf 'Expected rejection: %s\n' "$*" >&2
        exit 1
    fi
    grep --fixed-strings --quiet -- "${message}" "${TEST_TMP}/failure" \
        || { printf 'Expected <%s>, got <%s>\n' "${message}" "$(cat "${TEST_TMP}/failure")" >&2; exit 1; }
    # A refusal must leave every cluster and the registry untouched.
    assert_calls ''
}
STOP_ALL="k3d cluster stop one
k3d cluster stop two
container stop ${LAB_REGISTRY_CONTAINER_ID}"

reset_case
stop_lab >/dev/null
assert_calls "${STOP_ALL}"
reset_case
ONE_RUNNING=false REGISTRY_RUNNING=false
stop_lab >/dev/null
assert_calls 'k3d cluster stop two'
reset_case
ONE_RUNNING=false TWO_RUNNING=false REGISTRY_RUNNING=false
stop_lab >/dev/null
assert_calls ''
reset_case
rm -- "${LAB_STATE_FILE}"
stop_lab >/dev/null
assert_calls ''
reset_case
TWO_NAMESPACES='namespace/pole-other-worktree-1'
assert_rejected 'namespace/pole-other-worktree-1' stop_lab
stop_lab --force >/dev/null
assert_calls "${STOP_ALL}"
reset_case
KUBECTL_FAILS=true
assert_rejected 'Cannot check cluster' stop_lab
stop_lab --force >/dev/null
assert_calls "${STOP_ALL}"
reset_case
TWO_INSTANCE=foreign-instance
assert_rejected 'does not belong to Pole lab instance' stop_lab --force
reset_case
REGISTRY_ID=foreign-id
assert_rejected 'is not the exact registry' stop_lab --force
reset_case
assert_rejected 'accepts only --force' stop_lab full
printf 'Lab stop tests passed (9 cases).\n'
