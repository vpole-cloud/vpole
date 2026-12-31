// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

const explanations: Record<string, string> = {
  ImageRunsAsRoot:
    'The image runs as root, which is not allowed. For a web service, set a User ID above 0 if its files allow that. Otherwise add a numeric non-root USER to the Dockerfile, for example USER 1000',
  ImageUserNotNumeric:
    'The image names its user, so Kubernetes cannot verify that it is not root. For a web service, set the User ID of that user, or use a numeric USER in the Dockerfile, for example USER 1000',
}

/** Explains the reasons that need another user or a change to the image; other codes are shown as reported. */
export const workloadReason = (code: string) => explanations[code] ?? code

const kubernetesReasons: Record<string, string> = {
  ImagePullBackOff: 'The image could not be pulled from the registry. The cluster keeps trying.',
  ErrImagePull: 'The image could not be pulled from the registry. The cluster keeps trying.',
  CrashLoopBackOff: 'The container stops soon after each start.',
  Error: 'The container stopped with an error.',
}
const logsMayTell = ['CrashLoopBackOff', 'Error']

/** What a reason that Kubernetes reports for a pod means, for the common ones. */
export function kubernetesReason(
  code: string,
  /** Whether the resource has a page with its logs. Of the kinds that use this text, only web services do. */
  { logs }: { logs: boolean },
): string | undefined {
  if (!Object.hasOwn(kubernetesReasons, code)) return undefined
  const hint = logs && logsMayTell.includes(code) ? ' Its logs may say why.' : ''
  return `${kubernetesReasons[code]}${hint}`
}

/** Said once for all instances that wait for their network policy. Their code may not run before that. */
export const waitsForNetworkRules =
  'An instance waits for its network rules. This normally takes a few seconds and needs no action. If it lasts longer, ask your platform administrator.'

const observationProblems: Record<string, string> = {
  Unsupported: 'This provider does not publish runtime observations.',
  Forbidden: 'vPole may not read this workload.',
  NotFound: 'No owned native workload was found. Provisioning or cleanup may still be in progress.',
  OwnershipMismatch: 'Native ownership could not be verified.',
  TargetUnavailable: 'The cluster is unavailable.',
  ClusterUnavailable: 'The cluster could not be reached.',
  Timeout: 'The observation timed out.',
  Superseded:
    'A newer deployment revision replaced this observation. The next one shows the current state.',
  ResourceNotFound: 'The logical resource is no longer available.',
}

/** Why there is no observation of a workload. */
export const observationProblem = (reason: string) =>
  observationProblems[reason] ?? 'Runtime observation is unavailable.'
