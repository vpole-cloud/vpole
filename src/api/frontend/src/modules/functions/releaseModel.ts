// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { StatusTone } from '../../ui/components'
import type { FunctionHandler, FunctionRelease, ReleaseStatus } from './types'

/** After how many failed checks in a row the server gives up a release that starts. */
export const startChecks = 3

/** The state of a release in words. Only one release is live, and none while the function does not serve. */
export function releaseState(
  status: ReleaseStatus,
  serving = true,
): {
  label: string
  tone: StatusTone
  detail?: string
} {
  switch (status.type) {
    case 'provisioning':
      return status.startFailures
        ? {
            label: 'Retrying',
            tone: 'warning',
            detail: `Check ${status.startFailures.count} of ${startChecks} failed. vPole tries again.`,
          }
        : { label: 'Starting', tone: 'info' }
    case 'ready':
      return { label: 'Starting', tone: 'info' }
    case 'active':
      return serving ? { label: 'Live', tone: 'done' } : { label: 'Not live', tone: 'neutral' }
    case 'draining':
      return {
        label: 'Finishing',
        tone: 'info',
        detail: 'A newer release is live. This one ends the work that it has.',
      }
    case 'retired':
      return { label: 'Replaced', tone: 'neutral' }
    case 'failed':
      return { label: 'Failed', tone: 'danger' }
  }
}

type Spec = FunctionRelease['spec']

const isWords = (value: object): value is string[] =>
  Array.isArray(value) && value.length > 0 && value.every((item) => typeof item === 'string')

// The server may order the keys of a map and a set of words, such as HTTP methods, differently in two answers.
const same = (one: unknown, other: unknown): boolean => {
  if (one === other) return true
  if (!one || !other || typeof one !== 'object' || typeof other !== 'object') return false
  if (isWords(one) && isWords(other)) return [...one].sort().join() === [...other].sort().join()
  const [left, right] = [one, other] as Record<string, unknown>[]
  const keys = Object.keys(left)
  return (
    keys.length === Object.keys(right).length &&
    keys.every((key) => Object.hasOwn(right, key) && same(left[key], right[key]))
  )
}

const without = (value: object, ...names: string[]) =>
  Object.fromEntries(Object.entries(value).filter(([name]) => !names.includes(name)))
/** What a release has beside the parts that `releaseChanges` compares by name. */
const otherSettings = ({ image, ...spec }: Spec) => ({
  ...without(spec, 'configuration', 'resources', 'scaling', 'handlers', 'internetAccess'),
  image: without(image, 'server', 'name', 'tag', 'digest', 'reference'),
})
const scalingRules = ({ scaling }: Spec) => without(scaling, 'minInstances', 'maxInstances')

const instances = ({ minInstances: min, maxInstances: max }: Spec['scaling']) =>
  min === max ? String(min) : `${min} to ${max}`

function imageChange({ image }: Spec, { image: before }: Spec) {
  if (image.server !== before.server || image.name !== before.name)
    return [`image ${image.name}:${image.tag}`]
  if (image.tag !== before.tag) return [`image ${image.tag}`]
  return image.digest === before.digest ? [] : [`image ${image.tag} with a new digest`]
}

function handlerChanges(handler: FunctionHandler, before?: FunctionHandler) {
  const { name, trigger } = handler
  if (!before) return [`new handler ${name}`]
  const old = before.trigger
  const changes: string[] = []
  if (trigger.type === 'http' && old.type === 'http') {
    if (trigger.route !== old.route) changes.push(`new route of ${name}`)
    if (!same(trigger.methods, old.methods)) changes.push(`new methods of ${name}`)
    if (trigger.exposure !== old.exposure)
      changes.push(`handler ${name} is now ${trigger.exposure.toLowerCase()}`)
  } else if (trigger.type === 'timer' && old.type === 'timer') {
    if (trigger.cron !== old.cron || trigger.timeZone !== old.timeZone)
      changes.push(`new schedule of ${name}`)
    const rules = ({ concurrencyPolicy, misfirePolicy, retry }: typeof trigger) => ({
      concurrencyPolicy,
      misfirePolicy,
      retry,
    })
    if (!same(rules(trigger), rules(old))) changes.push(`new rules for the runs of ${name}`)
  } else
    changes.push(
      trigger.type === 'timer' ? `a timer starts ${name} now` : `HTTP calls start ${name} now`,
    )
  if (handler.maxConcurrencyPerInstance !== before.maxConcurrencyPerInstance)
    changes.push(`new concurrency of ${name}`)
  return changes
}

/** Names only: a value can be private. */
function variableChanges({ configuration }: Spec, { configuration: before }: Spec) {
  const all = ({ environmentVariables, secretReferences }: Spec['configuration']) =>
    new Map<string, unknown>([
      ...Object.entries(environmentVariables),
      ...Object.entries(secretReferences),
    ])
  const [now, old] = [all(configuration), all(before)]
  return [
    ...[...now].flatMap(([name, value]) =>
      !old.has(name)
        ? [`new variable ${name}`]
        : same(value, old.get(name))
          ? []
          : [`changed variable ${name}`],
    ),
    ...[...old.keys()].filter((name) => !now.has(name)).map((name) => `removed variable ${name}`),
  ]
}

/** What a release changed against the one before it, in short phrases. */
export function releaseChanges({ spec }: FunctionRelease, previous: FunctionRelease): string[] {
  const { spec: before } = previous
  const names = new Set(spec.handlers.map(({ name }) => name))
  const changes = [
    ...imageChange(spec, before),
    ...spec.handlers.flatMap((handler) =>
      handlerChanges(
        handler,
        before.handlers.find(({ name }) => name === handler.name),
      ),
    ),
    ...before.handlers
      .filter(({ name }) => !names.has(name))
      .map(({ name }) => `removed handler ${name}`),
    ...variableChanges(spec, before),
    ...(instances(spec.scaling) === instances(before.scaling)
      ? []
      : [`${instances(spec.scaling)} instances instead of ${instances(before.scaling)}`]),
    ...(same(scalingRules(spec), scalingRules(before)) ? [] : ['new rules for scaling']),
    ...(same(spec.resources, before.resources) ? [] : ['new CPU and memory']),
    ...(spec.internetAccess === before.internetAccess
      ? []
      : [spec.internetAccess ? 'access to the internet' : 'no access to the internet']),
    ...(same(otherSettings(spec), otherSettings(before)) ? [] : ['other settings']),
  ]
  return changes.length ? changes : ['the same configuration again']
}

/** The heading of a release: at most two of its changes, and how many more there are. */
export function releaseTitle(release: FunctionRelease, previous?: FunctionRelease) {
  if (!previous)
    return release.revisionNumber === 1 ? 'First release' : `Image ${release.spec.image.tag}`
  const changes = releaseChanges(release, previous)
  const shown = changes.slice(0, 2).join(', ')
  const rest = changes.length - 2
  const more = rest > 0 ? ` and ${rest} more ${rest === 1 ? 'change' : 'changes'}` : ''
  return `${shown[0].toUpperCase()}${shown.slice(1)}${more}`
}
