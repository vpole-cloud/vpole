// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { problemsOf, type ConfigurationDraft, type Problems } from './configurationDraft'
import type { WebService } from './types'

export type CreationMode = 'image' | 'git'

const check = () => ({
  path: '/',
  port: '8080',
  initialDelaySeconds: 10,
  periodSeconds: 10,
  timeoutSeconds: 5,
  failureThreshold: 3,
  successThreshold: 1,
})

/** A service that nobody filled in. A new service is this one with a draft, like a change of a saved one. */
export const blankService = (mode: CreationMode): WebService => ({
  id: '',
  name: '',
  resourceGroupId: '',
  activeRevision: 0,
  configurationRevision: 0,
  exposure: { mode: 'Private', generatedHostnameLabelPrefix: '' },
  placement: null,
  spec: {
    // vPole knows the image of a service from Git only after its first build.
    image: mode === 'git' ? null : { server: '', name: '', tag: 'latest' },
    config: {
      environmentVariables: {},
      portMappings: [{ servicePort: 80, targetPort: '8080', protocol: 'TCP', name: 'http' }],
      connectionEnvironmentReferences: {},
      secretEnvironmentReferences: {},
    },
    probes: { startup: check(), liveness: check(), readiness: check() },
    autoscaling: null,
    internetAccess: false,
    metrics: null,
  },
})

/** What stops the creation: what a saved service must not have either, and what is still empty. */
export function creationProblems(mode: CreationMode, draft: ConfigurationDraft): Problems {
  const { settings, variables } = problemsOf(blankService(mode), draft)
  for (const name of ['imageServer', 'imageName', 'imageTag'] as const) {
    if (mode === 'git') delete settings[name]
    else if (name !== 'imageTag' && !draft.settings[name]) settings[name] = 'This cannot be empty.'
  }
  return { settings, variables }
}

export const technicalNameRule =
  'Use up to 63 lowercase letters, digits and hyphens. Start with a letter and end with a letter or a digit.'
export const isTechnicalName = (name: string, longest = 63) =>
  name.length <= longest && /^[a-z](?:[a-z0-9-]*[a-z0-9])?$/.test(name)
export const longestServiceName = 30

/** A name that vPole accepts, made of another one; empty when nothing of it can be used. */
export const technicalNameOf = (text: string, longest = 63) =>
  text
    .toLowerCase()
    .replace(/[^a-z0-9]+/g, '-')
    .replace(/^[^a-z]+/, '')
    .slice(0, longest)
    .replace(/-+$/, '')

/** The first of the name, the name with the branch and the name with a number that nothing else has. */
export function freeTechnicalName(name: string, branch: string, taken: readonly string[]) {
  const first = technicalNameOf(name) || 'repository'
  const numbered = Array.from({ length: taken.length + 1 }, (_, index) => {
    const end = `-${index + 2}`
    return `${first.slice(0, 63 - end.length)}${end}`
  })
  return [first, technicalNameOf(`${first}-${branch}`), ...numbered].find(
    (candidate) => !taken.includes(candidate),
  )!
}
