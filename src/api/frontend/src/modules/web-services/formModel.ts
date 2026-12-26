// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { WebService, WebServiceInput, WebServiceSpec } from '../../types'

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

/** What the form shows for a service that has no port. */
const noPort = { servicePort: 80, targetPort: '8080', protocol: 'TCP', name: 'http' }

const environmentText = (variables: Record<string, string>) =>
  Object.entries(variables)
    .map(([key, value]) => `${key}=${value}`)
    .join('\n')

/**
 * The specification after an edit. An update replaces the whole specification, and the form does not show
 * all of it, so everything that the reader did not change stays as the server sent it.
 */
export function editedSpec(saved: WebServiceSpec, input: WebServiceInput): WebServiceSpec {
  const { config, probes } = saved
  const savedPort = config.portMappings.at(0)
  const otherPorts = config.portMappings.slice(1)
  const port = {
    ...(savedPort ?? noPort),
    servicePort: input.servicePort,
    targetPort: input.targetPort,
    name: input.portName,
  }
  // A service may have no port, and then the form shows one that it only proposes.
  const proposed = !savedPort && JSON.stringify(port) === JSON.stringify(noPort)
  const shown = parseEnvironmentVariables(environmentText(config.environmentVariables))
  const { path, port: probePort } = probes.readiness
  // The form has one path and port. A check with its own ones is not what the reader edited.
  const edited = (probe: WebServiceSpec['probes']['readiness']) =>
    probe.path === path && probe.port === probePort
      ? { ...probe, path: input.probePath, port: input.probePort }
      : probe
  return {
    ...saved,
    image: { server: input.imageServer, name: input.imageName, tag: input.imageTag },
    internetAccess: input.internetAccess,
    config: {
      ...config,
      environmentVariables:
        JSON.stringify(shown) === JSON.stringify(input.environmentVariables)
          ? config.environmentVariables
          : Object.fromEntries(input.environmentVariables.map(({ key, value }) => [key, value])),
      portMappings: proposed ? [] : [port, ...otherPorts],
    },
    probes: {
      startup: edited(probes.startup),
      liveness: edited(probes.liveness),
      readiness: edited(probes.readiness),
    },
  }
}

const firstPort = ({ spec }: WebService) => spec.config.portMappings.at(0) ?? noPort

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
  probePort: service.spec.probes?.readiness.port ?? firstPort(service).targetPort,
  servicePort: String(firstPort(service).servicePort),
  targetPort: firstPort(service).targetPort,
  portName: firstPort(service).name,
  environmentText: environmentText(service.spec.config.environmentVariables),
})
