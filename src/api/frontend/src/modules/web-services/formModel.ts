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

export const fieldsFor = (service: WebService) => ({
  name: service.name,
  resourceGroupId: service.resourceGroupId,
  isolationScopeId: service.isolationScopeId ?? '',
  exposure: service.exposure.mode,
  internetAccess: service.spec.internetAccess,
  imageServer: service.spec.image?.server ?? '',
  imageName: service.spec.image?.name ?? '',
  imageTag: service.spec.image?.tag ?? '',
  probePath: service.spec.probes?.readiness.path ?? '/health',
  probePort:
    service.spec.probes?.readiness.port ??
    service.spec.config.portMappings[0]?.targetPort ??
    '8080',
  servicePort: String(service.spec.config.portMappings[0]?.servicePort ?? 80),
  targetPort: service.spec.config.portMappings[0]?.targetPort ?? '8080',
  portName: service.spec.config.portMappings[0]?.name ?? 'http',
  environmentText: Object.entries(service.spec.config.environmentVariables)
    .map(([key, value]) => `${key}=${value}`)
    .join('\n'),
})
