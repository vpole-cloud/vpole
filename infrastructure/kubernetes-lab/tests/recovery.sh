#!/usr/bin/env bash
# Copyright (C) 2026 Victor Shnaider and vPole contributors
# SPDX-License-Identifier: AGPL-3.0-only

# Infrastructure-free regression tests; runtime calls are replaced, not the ownership checks.
set -Eeuo pipefail
source "$(dirname -- "${BASH_SOURCE[0]}")/../lab.sh"
TEST_TMP="$(mktemp -d)"
trap 'rm -rf -- "${TEST_TMP}"' EXIT
CALLS="${TEST_TMP}/calls"
LAB_INSTANCE_ID=0123456789abcdef0123456789abcdef
LAB_REGISTRY_CONTAINER_ID="$(printf '%064d' 1)"
PROFILE=full

run_container() {
    case "$1" in
        ps) [[ "$*" == *'{{.Names}}' ]] && printf '%s\n' "${NAMES[@]}" || printf '%s' "${IDS}" ;;
        network)
            case "$2" in
                inspect) printf '%s' "${SUBNET}" ;;
                disconnect | connect)
                    printf 'container %s\n' "$*" >>"${CALLS}"
                    [[ "$2" != "${FAILED_NETWORK_CALL}" ]] ;;
                *) printf 'Unexpected network call: %s\n' "$*" >&2; return 90 ;;
            esac ;;
        inspect)
            case "$4" in
                '{{.State.Running}}') [[ "$2" == node-b ]] && printf '%s' "${SECOND_RUNNING}" || printf '%s' "${RUNNING}" ;;
                '{{index .Config.Labels "k3d.cluster"}}') printf pole-lab-default ;;
                '{{index .Config.Labels "vpole.cloud/owned-by"}}') printf '%s' "${OWNER}" ;;
                '{{index .Config.Labels "test.vpole.cloud/lab-instance-id"}}') printf '%s' "${INSTANCE}" ;;
                '{{.Id}}') printf '%s' "${REGISTRY_ID}" ;;
                '{{index .Config.Labels "k3d.role"}}') printf '%s' "${REGISTRY_ROLE}" ;;
                *) printf 'Unexpected inspect: %s\n' "$*" >&2; return 90 ;;
            esac ;;
        start) printf 'container %s\n' "$*" >>"${CALLS}" ;;
        *) printf 'Unexpected runtime call: %s\n' "$*" >&2; return 90 ;;
    esac
}
run_k3d() {
    if [[ "$1 $2" == 'registry list' ]]; then
        [[ "${REGISTRY_EXISTS}" == true ]] && printf '%s\n' "${LAB_REGISTRY_NAME}" || true
    elif [[ "$1 $2" == 'cluster start' ]]; then
        printf 'k3d %s\n' "$*" >>"${CALLS}"
        STARTS=$((STARTS + 1))
        [[ "${STARTS}" -gt "${FAILED_STARTS}" ]]
    elif [[ "$1 $2" == 'cluster stop' ]]; then
        printf 'k3d %s\n' "$*" >>"${CALLS}"
    else
        printf 'Unexpected k3d call: %s\n' "$*" >&2
        return 90
    fi
}
kubectl_nodes() { printf '%s\n' "${NODE_RECORDS}"; }
KUBECTL_BIN=kubectl_nodes
CASES=0
reset_case() {
    CASES=$((CASES + 1))
    : >"${CALLS}"
    CONTAINER_RUNTIME=docker STARTS=0 FAILED_STARTS=0 FAILED_NETWORK_CALL='' SUBNET=10.89.1.0/24
    NAMES=(k3d-pole-lab-default-serverlb k3d-pole-lab-default-server-0 k3d-pole-lab-workload-a-server-0)
    NODE_RECORDS='k3d-pole-lab-default-server-0 10.89.1.200'
    IDS=$'node-a\nnode-b'
    RUNNING=false SECOND_RUNNING=false
    OWNER=kubernetes-lab INSTANCE="${LAB_INSTANCE_ID}"
    REGISTRY_EXISTS=true REGISTRY_ID="${LAB_REGISTRY_CONTAINER_ID}" REGISTRY_ROLE=registry
}
assert_equal() {
    [[ "$1" == "$2" ]] || { printf 'Expected <%s>, got <%s>\n' "$2" "$1" >&2; exit 1; }
}
assert_rejected() {
    # Run in a separate shell context so die's exit cannot end this test process.
    if ( "$@" ) >"${TEST_TMP}/failure" 2>&1; then
        printf 'Expected rejection: %s\n' "$*" >&2
        exit 1
    fi
    assert_equal "$(cat "${CALLS}")" ''
}
reset_case
assert_equal "$(cluster_runtime_status pole-lab-default)" stopped
resume_owned_cluster pole-lab-default
assert_equal "$(cat "${CALLS}")" 'k3d cluster start pole-lab-default --wait --timeout 180s'
reset_case
RUNNING=true SECOND_RUNNING=true
assert_equal "$(cluster_runtime_status pole-lab-default)" running
resume_owned_cluster pole-lab-default
assert_equal "$(cat "${CALLS}")" ''
reset_case
RUNNING=true
assert_equal "$(cluster_runtime_status pole-lab-default)" partial
resume_owned_cluster pole-lab-default
assert_equal "$(cat "${CALLS}")" 'k3d cluster start pole-lab-default --wait --timeout 180s'
PINNED="$(for node in 'server-0 200' 'serverlb 201'; do
    read -r name address <<<"${node}"
    printf 'container network disconnect pole-lab k3d-pole-lab-default-%s\n' "${name}"
    printf 'container network connect --ip 10.89.1.%s --alias k3d-pole-lab-default-%s pole-lab k3d-pole-lab-default-%s\n' \
        "${address}" "${name}" "${name}"
done)"
START='k3d cluster start pole-lab-default --wait --timeout 180s'
RESTART=$'k3d cluster stop pole-lab-default\n'"${START}"
# Podman: fixed addresses that the Node objects already have need one start.
reset_case
CONTAINER_RUNTIME=podman
resume_owned_cluster pole-lab-default
assert_equal "$(cat "${CALLS}")" "${PINNED}"$'\n'"${START}"
# A partly running cluster stops first, because only a stopped container can get its address.
reset_case
CONTAINER_RUNTIME=podman RUNNING=true
resume_owned_cluster pole-lab-default
assert_equal "$(cat "${CALLS}")" $'k3d cluster stop pole-lab-default\n'"${PINNED}"$'\n'"${START}"
# A changed address, also when k3d fails because of it, needs a second start.
for failed_starts in 0 1; do
    reset_case
    CONTAINER_RUNTIME=podman FAILED_STARTS="${failed_starts}" NODE_RECORDS='k3d-pole-lab-default-server-0 10.89.1.20'
    resume_owned_cluster pole-lab-default
    assert_equal "$(cat "${CALLS}")" "${PINNED}"$'\n'"${START}"$'\n'"${RESTART}"
done
# An interrupted run can leave a node disconnected, so only a failed connect stops the resume.
reset_case
CONTAINER_RUNTIME=podman FAILED_NETWORK_CALL=disconnect
resume_owned_cluster pole-lab-default
assert_equal "$(cat "${CALLS}")" "${PINNED}"$'\n'"${START}"
reset_case
CONTAINER_RUNTIME=podman FAILED_NETWORK_CALL=connect
if ( resume_owned_cluster pole-lab-default ) 2>/dev/null; then printf 'Expected the failed connect\n' >&2; exit 1; fi
assert_equal "$(cat "${CALLS}")" "$(head -2 <<<"${PINNED}")"
# Any other failed start is reported.
reset_case
CONTAINER_RUNTIME=podman FAILED_STARTS=1
if ( resume_owned_cluster pole-lab-default ); then printf 'Expected the failed start\n' >&2; exit 1; fi
assert_equal "$(cat "${CALLS}")" "${PINNED}"$'\n'"${START}"
reset_case
CONTAINER_RUNTIME=podman SUBNET=10.89.0.0/16
assert_rejected resume_owned_cluster pole-lab-default
reset_case
IDS=''
assert_equal "$(cluster_runtime_status pole-lab-default)" missing
assert_rejected resume_owned_cluster pole-lab-default
reset_case
OWNER=someone-else
assert_rejected resume_owned_cluster pole-lab-default
reset_case
INSTANCE=foreign-instance
assert_rejected resume_owned_cluster pole-lab-default
reset_case
assert_equal "$(registry_runtime_status)" stopped
ensure_registry
assert_equal "$(cat "${CALLS}")" "container start ${LAB_REGISTRY_CONTAINER_ID}"
# The registry also gets a fixed address with Podman; otherwise it could take a node's address.
PINNED_REGISTRY="container network disconnect pole-lab ${LAB_REGISTRY_CONTAINER}
container network connect --ip 10.89.1.199 --alias ${LAB_REGISTRY_CONTAINER} pole-lab ${LAB_REGISTRY_CONTAINER}"
reset_case
CONTAINER_RUNTIME=podman
ensure_registry
assert_equal "$(cat "${CALLS}")" "${PINNED_REGISTRY}"$'\n'"container start ${LAB_REGISTRY_CONTAINER_ID}"
reset_case
CONTAINER_RUNTIME=podman FAILED_NETWORK_CALL=connect
if ( ensure_registry ) 2>/dev/null; then printf 'Expected the failed registry connect\n' >&2; exit 1; fi
assert_equal "$(cat "${CALLS}")" "${PINNED_REGISTRY}"
reset_case
RUNNING=true
assert_equal "$(registry_runtime_status)" running
ensure_registry
assert_equal "$(cat "${CALLS}")" ''
reset_case
REGISTRY_EXISTS=false
assert_equal "$(registry_runtime_status)" missing
assert_rejected ensure_registry
reset_case
REGISTRY_ID=foreign-id
assert_rejected ensure_registry
reset_case
REGISTRY_ROLE=server
assert_rejected ensure_registry
printf 'Lab recovery regression tests passed (%s cases).\n' "${CASES}"
