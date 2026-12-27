// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { WebService } from '../../types'

/** A service has no placement only while it is being removed, and then it accepts no update. */
export const currentReplicas = (service: Pick<WebService, 'placement'>) =>
  service.placement?.fixedReplicas ?? 1

export const replicaCount = ({ placement }: Pick<WebService, 'placement'>) =>
  placement
    ? `${placement.fixedReplicas} replica${placement.fixedReplicas === 1 ? '' : 's'}`
    : 'No deployment'

export const parseEnvironmentVariables = (value: string) =>
  value
    .split('\n')
    .map((line) => line.trim())
    .filter(Boolean)
    .map((line) => {
      const [key, ...rest] = line.split('=')
      return { key: key?.trim() ?? '', value: rest.join('=').trim() }
    })
    .filter((item) => item.key)
