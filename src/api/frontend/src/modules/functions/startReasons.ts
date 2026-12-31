// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { workloadReason } from '../../ui/workloadReasons'

const image =
  'The image could not be pulled from its registry. Check its name and tag. It is also possible that the registry needs a login or did not answer.'
const notStarted =
  'The cluster could not start the container. The start command of the image may be missing or wrong.'
const stopped =
  'The container stopped before it was ready. Its code may have failed at the start, or it did not answer in time.'
const moreTime =
  'Allow more time for the start. If that does not help, ask your platform administrator.'
const loading = `The cluster was still loading the image or creating the container. ${moreTime}`

/**
 * vPole has stopped the release by the time somebody reads this, so nothing here says that the cluster still tries, or
 * points to logs.
 */
const reasons: Record<string, string> = {
  ImageRunsAsRoot: `${workloadReason('ImageRunsAsRoot')}.`,
  ImageUserNotNumeric: `${workloadReason('ImageUserNotNumeric')}.`,
  InvalidImageName: 'The name of the image is not valid.',
  ErrImagePull: image,
  ImagePullBackOff: image,
  CreateContainerConfigError:
    'The cluster could not prepare the settings of the container. A value from a secret may be missing.',
  CreateContainerError: notStarted,
  RunContainerError: notStarted,
  OOMKilled:
    'The container needed more memory than its limit and was stopped. Give the function more memory.',
  CrashLoopBackOff: stopped,
  Error: stopped,
  Completed: stopped,
  Unschedulable:
    'The cluster had no place for an instance. Choose less CPU and memory, or ask your platform administrator.',
  WaitingForNetworkPolicy: `An instance was still waiting for its network rules, which normally takes a few seconds. ${moreTime}`,
  ContainerCreating: loading,
  PodInitializing: loading,
}

/** Why no instance of a function became ready. Undefined when it is not known. */
export const startReason = (reason: string | null) =>
  reason !== null && Object.hasOwn(reasons, reason) ? reasons[reason] : undefined
