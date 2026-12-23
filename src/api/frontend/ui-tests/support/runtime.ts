// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

/** A running pod whose containers' logs can be read. */
export const runtimeInstance = (
  name: string,
  containers: { name: string; kind: string; previousAvailable: boolean }[],
  uid = 'pod-uid-1',
) => ({
  uid,
  name,
  phase: 'Running',
  ready: true,
  currentGeneration: true,
  restartCount: 0,
  reasons: [] as string[],
  containers,
  containersTruncated: false,
})

/** What an operator may inspect of one deployment. */
export const runtimeDiagnostics = (
  resourceType: string,
  resourceId: string,
  deployment: { deploymentId: string; deploymentTargetId: string },
  diagnostics: Record<string, unknown>,
) => ({
  deploymentId: deployment.deploymentId,
  resourceType,
  resourceId,
  targetId: deployment.deploymentTargetId,
  deploymentRevision: 1,
  desiredGeneration: 1,
  checkedAtUtc: '2026-11-01T09:00:00Z',
  observationVersion: 1,
  diagnostics,
})

/** An NDJSON log stream: it opens, reports cumulative output bytes and ends with `reason`. */
export const runtimeLogStream = (text: string, reason: string) =>
  [
    { kind: 'Opened', text: null, reason: null, outputBytes: 0 },
    { kind: 'Output', text, reason: null, outputBytes: text.length },
    { kind: 'Ended', text: null, reason, outputBytes: text.length },
  ]
    .map((frame) => `${JSON.stringify(frame)}\n`)
    .join('')
