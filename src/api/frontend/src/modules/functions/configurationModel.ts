// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { ApiError } from '../../api/transport'
import { nextPlannedTime } from '../../data/cronSchedule'
import { savedValue, type SettingsDraft } from '../../data/settingsDraft'
import type { AvailableComputeProfile } from '../../types'
import { cronText } from './cronText'
import type { FunctionHandler, FunctionRelease, FunctionSpec } from './types'

type Spec = FunctionRelease['spec']

/**
 * The settings of a function as text: one for each field, handler and variable. So two people can change
 * different handlers, and `useSettingsDraft` finds what both changed. An item that does not exist is empty.
 */
export type FunctionSettings = Readonly<Record<string, string>>
export type FunctionDraft = SettingsDraft<string>

export const scalarLabels = {
  image: 'Container image',
  minInstances: 'Instances always ready',
  maxInstances: 'Max instances',
  compute: 'Compute profile',
  internetAccess: 'Internet access',
  targetConcurrency: 'Calls before another instance starts',
  maxConcurrency: 'Most calls at the same time',
  scaleDownDelay: 'Stop idle instances after, s',
  activationTimeout: 'Wait for a start at most, s',
}
export type ScalarName = keyof typeof scalarLabels
export const scalarHints: Partial<Record<ScalarName, string>> = {
  image: 'It uses the vPole Functions SDK and is in a registry without a password.',
  targetConcurrency: 'In each instance, on average. vPole adds instances above it.',
  maxConcurrency: 'In one instance. It takes no more than this.',
  scaleDownDelay: 'From 0 to 3600, after the last call or run.',
  activationTimeout: 'From 1 to 120. A call that waits longer for an instance fails.',
}
export const advancedSettings = [
  'targetConcurrency',
  'maxConcurrency',
  'scaleDownDelay',
  'activationTimeout',
] as const satisfies readonly ScalarName[]

const handlerPrefix = 'handler:'
const variablePrefix = 'variable:'
const secretPrefix = 'secret:'
type ItemPrefix = typeof handlerPrefix | typeof variablePrefix | typeof secretPrefix

/** A handler as its fields show it. It also keeps the values of the other trigger, so a look at it loses nothing. */
export interface HandlerFields {
  name: string
  concurrency: string
  trigger: 'http' | 'timer'
  route: string
  /** In the order of the alphabet. */
  methods: string[]
  exposure: 'Internal' | 'Public'
  cron: string
  overlap: 'Allow' | 'Forbid'
  missed: 'Skip' | 'FireOnce'
  attempts: string
  /** Seconds, separated by commas. */
  waits: string
}

const newHandler: HandlerFields = {
  name: '',
  concurrency: '10',
  trigger: 'http',
  route: '',
  methods: ['POST'],
  exposure: 'Public',
  cron: '0 3 * * *',
  overlap: 'Forbid',
  missed: 'FireOnce',
  attempts: '3',
  waits: '30, 60',
}

function handlerFields({
  name,
  maxConcurrencyPerInstance,
  trigger,
}: FunctionHandler): HandlerFields {
  const fields = { ...newHandler, name, concurrency: String(maxConcurrencyPerInstance) }
  return trigger.type === 'http'
    ? {
        ...fields,
        trigger: 'http',
        route: trigger.route,
        methods: [...trigger.methods].sort(),
        exposure: trigger.exposure,
      }
    : {
        ...fields,
        trigger: 'timer',
        cron: trigger.cron,
        overlap: trigger.concurrencyPolicy,
        missed: trigger.misfirePolicy,
        attempts: String(trigger.retry.maxAttempts),
        waits: trigger.retry.backoffSeconds.join(', '),
      }
}

export const readHandler = (text: string) => JSON.parse(text) as HandlerFields

const list = (text: string) =>
  text
    .split(',')
    .map((part) => part.trim())
    .filter(Boolean)

/** What the server gets for a handler. */
function writtenHandler(fields: HandlerFields): FunctionSpec['handlers'][number] {
  return {
    name: fields.name.trim(),
    maxConcurrencyPerInstance: Number(fields.concurrency),
    trigger:
      fields.trigger === 'http'
        ? {
            type: 'http',
            route: fields.route.trim(),
            methods: fields.methods,
            exposure: fields.exposure,
          }
        : {
            type: 'timer',
            cron: fields.cron.trim(),
            concurrencyPolicy: fields.overlap,
            misfirePolicy: fields.missed,
            retry: {
              maxAttempts: Number(fields.attempts),
              backoffSeconds: list(fields.waits).map(Number),
            },
          },
  }
}

/**
 * Another trigger for a new handler, with the number of calls or runs at the same time that fits it: a timer
 * normally has one run at a time. Another number that the reader typed stays. The first number counts as not
 * typed also after another limit, because a timer with ten runs at a time is worse than a number to type again.
 */
export function newTrigger(
  { trigger: before, concurrency }: HandlerFields,
  trigger: HandlerFields['trigger'],
  limit: string,
): Partial<HandlerFields> {
  const usual = { http: limit, timer: '1' }
  const untouched =
    concurrency === usual[before] || (before === 'http' && concurrency === newHandler.concurrency)
  return { trigger, ...(untouched && { concurrency: usual[trigger] }) }
}

/** The fields that the page shows for this trigger. */
function shownFields(fields: HandlerFields) {
  const { route, methods, exposure, cron, overlap, missed, attempts, waits, ...common } = fields
  return fields.trigger === 'http'
    ? { ...common, route, methods, exposure }
    : { ...common, cron, overlap, missed, attempts, waits }
}

/**
 * The text of a changed handler, or the saved text when all its fields show the same again. It compares what the
 * reader typed and not what the server would get: a comma that is typed first means nothing yet, and must stay.
 */
export function changedHandler(saved: string, text: string, change: Partial<HandlerFields>) {
  const next = { ...readHandler(text), ...change }
  return saved &&
    JSON.stringify(shownFields(next)) === JSON.stringify(shownFields(readHandler(saved)))
    ? saved
    : JSON.stringify(next)
}

export interface VariableFields {
  name: string
  value: string
}
export const variableText = ({ name, value }: VariableFields) => JSON.stringify({ name, value })
export const readVariable = (text: string) => JSON.parse(text) as VariableFields

interface SecretVariable {
  secretId: string
  secret: string | null
  key: string
}
export const readSecret = (text: string) => JSON.parse(text) as SecretVariable

/** CPU and memory, and after them the name of a profile that the reader chose. */
const computeText = ({ requests, limits }: Spec['resources'], profile = '') =>
  [requests.cpuMillis, requests.memoryMi, limits.cpuMillis, limits.memoryMi, profile].join('/')
export function readCompute(text: string) {
  const [requestCpu, requestMemory, limitCpu, limitMemory, profile] = text.split('/')
  return {
    resources: {
      requests: { cpuMillis: Number(requestCpu), memoryMi: Number(requestMemory) },
      limits: { cpuMillis: Number(limitCpu), memoryMi: Number(limitMemory) },
    },
    profile: profile || undefined,
  }
}
export const chosenProfile = ({
  technicalName,
  resources: { requests, limits },
}: AvailableComputeProfile) => computeText({ requests, limits }, technicalName)

const imageText = ({ server, name, tag }: Spec['image']) => `${server}/${name}:${tag}`

export function savedSettings(spec: Spec): FunctionSettings {
  const { configuration, scaling } = spec
  const byName = <T>(items: Record<string, T>) =>
    Object.entries(items).sort(([left], [right]) => left.localeCompare(right))
  const scalars: Record<ScalarName, string> = {
    image: imageText(spec.image),
    minInstances: String(scaling.minInstances),
    maxInstances: String(scaling.maxInstances),
    compute: computeText(spec.resources),
    internetAccess: spec.internetAccess ? 'yes' : '',
    targetConcurrency: String(scaling.targetConcurrencyPerInstance),
    maxConcurrency: String(scaling.maxConcurrencyPerInstance),
    scaleDownDelay: String(scaling.scaleDownDelaySeconds),
    activationTimeout: String(scaling.activationTimeoutSeconds),
  }
  return {
    ...scalars,
    ...Object.fromEntries([
      ...spec.handlers.map((handler) => [
        `${handlerPrefix}${handler.name}`,
        JSON.stringify(handlerFields(handler)),
      ]),
      ...byName(configuration.environmentVariables).map(([name, value]) => [
        `${variablePrefix}${name}`,
        variableText({ name, value }),
      ]),
      ...byName(configuration.secretReferences).map(([name, { secretId, secret, key }]) => [
        `${secretPrefix}${name}`,
        JSON.stringify({ secretId, secret, key }),
      ]),
    ]),
  }
}

export interface Item {
  /** The name of the setting. */
  setting: string
  /** Empty for an item that only the draft has. */
  saved: string
  /** Empty for a removed item. */
  text: string
  changed: boolean
}

function itemsOf(saved: FunctionSettings, changed: FunctionDraft, prefix: ItemPrefix): Item[] {
  const names = new Set([...Object.keys(saved), ...Object.keys(changed)])
  return [...names]
    .filter((name) => name.startsWith(prefix))
    .map((setting) => ({
      setting,
      saved: savedValue(saved, setting),
      text: changed[setting]?.to ?? savedValue(saved, setting),
      changed: Boolean(changed[setting]),
    }))
}
/** The handlers of the release, also the removed ones, and then the new ones. */
export const handlerItems = (saved: FunctionSettings, changed: FunctionDraft) =>
  itemsOf(saved, changed, handlerPrefix)
export const variableItems = (saved: FunctionSettings, changed: FunctionDraft) =>
  itemsOf(saved, changed, variablePrefix)
export const secretItems = (saved: FunctionSettings, changed: FunctionDraft) =>
  itemsOf(saved, changed, secretPrefix)
/** The variable that a secret fills. */
export const secretVariable = (setting: string) => setting.slice(secretPrefix.length)

/** No handler and no variable can have a plus in its name. */
const newItem = (changed: FunctionDraft, prefix: ItemPrefix) => {
  let number = 1
  while (changed[`${prefix}+${number}`]) number += 1
  return `${prefix}+${number}`
}
export const newHandlerItem = (
  changed: FunctionDraft,
  limit: string,
): [setting: string, text: string] => [
  newItem(changed, handlerPrefix),
  JSON.stringify({ ...newHandler, concurrency: limit }),
]
export function newVariableItems(changed: FunctionDraft, variables: readonly VariableFields[]) {
  const taken = { ...changed }
  return variables.map((variable): [setting: string, text: string] => {
    const setting = newItem(taken, variablePrefix)
    const text = variableText(variable)
    taken[setting] = { from: '', to: text }
    return [setting, text]
  })
}

/** Several `NAME=value` lines from the clipboard, or nothing when the text is something else. */
export function pastedVariables(text: string): VariableFields[] | undefined {
  const lines = text.split(/\r?\n/).filter((line) => line.trim() && !line.trim().startsWith('#'))
  const pairs = lines.map((line) => /^\s*(?:export\s+)?([^\s=]+)\s*=(.*)$/.exec(line))
  if (!pairs.length || pairs.some((pair) => !pair)) return
  return pairs.map((pair) => ({ name: pair![1], value: pair![2] }))
}

/** What to change to get the settings of another release. The changes so far go away with it. */
export const settingsOf = (
  saved: FunctionSettings,
  changed: FunctionDraft,
  wanted: FunctionSettings,
) =>
  [...new Set([...Object.keys(saved), ...Object.keys(changed), ...Object.keys(wanted)])]
    .map((name) => [name, savedValue(wanted, name)] as const)
    .filter(([name, value]) => changed[name] || value !== savedValue(saved, name))

/**
 * The same for an older release. It records its CPU and memory, but not the profile they came from, and a save
 * without a profile keeps the current one. So the only profile with the same CPU and memory is chosen here;
 * `problemsOf` asks for a choice otherwise.
 */
export const restoredSettings = (
  saved: FunctionSettings,
  changed: FunctionDraft,
  older: FunctionSettings,
  profiles: readonly AvailableComputeProfile[],
) =>
  settingsOf(saved, changed, older).map(([name, value]) => {
    if (name !== 'compute' || value === saved.compute) return [name, value] as const
    const same = profiles.map(chosenProfile).filter((text) => text.startsWith(value))
    return [name, same.length === 1 ? same[0] : value] as const
  })

/** Whether the form shows the settings of this release, whichever profile was chosen for its CPU and memory. */
export const showsSettingsOf = (
  saved: FunctionSettings,
  changed: FunctionDraft,
  older: FunctionSettings,
) =>
  [...new Set([...Object.keys(saved), ...Object.keys(older), ...Object.keys(changed)])].every(
    (name) => {
      const value = changed[name]?.to ?? savedValue(saved, name)
      const wanted = savedValue(older, name)
      return name === 'compute' ? value.startsWith(wanted) : value === wanted
    },
  )

const scalar = (saved: FunctionSettings, changed: FunctionDraft, name: ScalarName) =>
  (changed[name]?.to ?? saved[name]).trim()

/** The registry that the function uses already; it can have any name. */
const registryOf = ({ image }: FunctionSettings) => image.split('/')[0]

/** The parts of an image reference. A registry is needed: the server does not guess one. */
function readImage(text: string, knownServer: string) {
  const match = /^([^/\s]+)\/([^\s:@]+):(\w[\w.-]{0,127})$/.exec(text)
  if (!match) return
  const [, server, name, tag] = match
  return /[.:]|^localhost$/.test(server) || server === knownServer
    ? { server, name, tag }
    : undefined
}

const alwaysReadyProblem = 'Use a whole number from 1.'
/**
 * Whether instances are always ready. A zero that the reader types is only on the way to another number, so
 * the field stays and has a problem. `typed` is the last text that came from the field.
 */
export function alwaysReady(
  value: string,
  typed: string | null,
): { always: boolean; problems: Record<string, string> } {
  const isZero = /^0+$/.test(value.trim())
  const typedZero = isZero && typed === value
  return {
    always: !isZero || typedZero,
    problems: typedZero ? { minInstances: alwaysReadyProblem } : {},
  }
}

const greatest = 2 ** 31 - 1
const isWhole = (text: string, least: number, most = greatest) =>
  /^\d+$/.test(text.trim()) && Number(text) >= least && Number(text) <= most

const isRoute = (route: string) =>
  route.length <= 200 &&
  route
    .split('/')
    .every((part) => /^[\p{L}\p{Nd}][\p{L}\p{Nd}_-]*$|^\{\p{L}[\p{L}\p{Nd}_]*\}$/u.test(part))
/** Two routes with the same key answer the same addresses. */
const routeKey = (route: string) =>
  route
    .trim()
    .replace(/\{[^/]*\}/g, '{}')
    .toLowerCase()

/** The most that the server takes after a slash: minutes, hours, days, months and days of the week. */
const longestSteps = [60, 24, 31, 12, 8]
const hasLongStep = (cron: string) =>
  cron
    .trim()
    .split(/\s+/)
    .some((field, index) =>
      field.split(',').some((part) => Number(part.split('/')[1]) > longestSteps[index]),
    )

function handlerProblems(
  fields: HandlerFields,
  before: readonly HandlerFields[],
  limit: string,
): Partial<Record<keyof HandlerFields, string>> {
  const problems: Partial<Record<keyof HandlerFields, string>> = {}
  const name = fields.name.trim()
  if (!name) problems.name = 'Give the handler a name.'
  else if (!/^[a-z][a-z0-9-]{0,62}$/.test(name))
    problems.name =
      'Use lower-case letters, digits and hyphens, at most 63. The first one is a letter.'
  else if (before.some((other) => other.name.trim() === name))
    problems.name = 'Another handler has this name.'
  if (!isWhole(fields.concurrency, 1)) problems.concurrency = 'Use a whole number from 1.'
  else if (isWhole(limit, 1) && Number(fields.concurrency) > Number(limit))
    problems.concurrency = `Use at most ${Number(limit)}, the limit of the whole function.`
  if (fields.trigger === 'http') {
    const route = fields.route.trim()
    if (!fields.methods.length) problems.methods = 'Choose at least one method.'
    if (!route) problems.route = 'Give the handler a route.'
    else if (!isRoute(route))
      problems.route =
        'Use words of letters, digits, hyphens and underscores, or names in braces, with a slash between them: orders/{id}.'
    else {
      const other = before.find(
        (item) =>
          item.trigger === 'http' &&
          routeKey(item.route) === routeKey(route) &&
          item.methods.some((method) => fields.methods.includes(method)),
      )
      if (other) {
        const shared = fields.methods.filter((method) => other.methods.includes(method))
        problems.route = `${other.name.trim() || 'Another handler'} already answers ${shared.join(', ')} on this route.`
      }
    }
  } else {
    // A valid schedule has a date in every eight years.
    if (nextPlannedTime(fields.cron, 0) === undefined)
      problems.cron = fields.cron.trim()
        ? 'This is no schedule. Use five fields: minute, hour, day of the month, month, day of the week.'
        : 'Give the timer a schedule.'
    else if (hasLongStep(fields.cron))
      problems.cron =
        'A number after a slash is too large. The most is 60 for minutes, 24 for hours, 31 for days, 12 for months and 8 for days of the week.'
    if (!isWhole(fields.attempts, 1, 10)) problems.attempts = 'Use a whole number from 1 to 10.'
    if (!list(fields.waits).every((wait) => isWhole(wait, 0, 86400)))
      problems.waits = 'Use seconds from 0 to 86400, with commas between them.'
  }
  return problems
}

export const isVariableName = (name: string) => /^[\p{L}_][\p{L}\p{Nd}_]*$/u.test(name)
export const isReserved = (name: string) =>
  /^(?:PoleFunctions__.*|ASPNETCORE_URLS|DOTNET_EnableDiagnostics)$/i.test(name)

/**
 * What the server would refuse, by setting. A problem of one field of a handler has the name of the field
 * after a point. An empty field has a problem too, so a page shows it only after the reader wants to save.
 */
export function problemsOf(saved: FunctionSettings, changed: FunctionDraft) {
  const problems: Record<string, string> = {}
  const value = (name: ScalarName) => scalar(saved, changed, name)
  if (changed.image && !readImage(value('image'), registryOf(saved)))
    problems.image = value('image')
      ? 'Use the registry, the name and a tag, such as ghcr.io/example/jobs:1.5.0.'
      : 'Give the function an image.'

  const number = (name: ScalarName, least: number, most?: number) => {
    if (isWhole(value(name), least, most)) return true
    problems[name] = most
      ? `Use a whole number from ${least} to ${most}.`
      : `Use a whole number from ${least}.`
    return false
  }
  const minimum = number('minInstances', 0)
  // "Scale to zero" is a choice of its own, so the field takes only what is always ready.
  if (!minimum) problems.minInstances = alwaysReadyProblem
  if (
    number('maxInstances', 1) &&
    minimum &&
    Number(value('maxInstances')) < Number(value('minInstances'))
  )
    problems.maxInstances = `Use at least ${Number(value('minInstances'))}, the number that is always ready.`
  const limited = number('maxConcurrency', 1)
  if (
    number('targetConcurrency', 1) &&
    limited &&
    Number(value('targetConcurrency')) > Number(value('maxConcurrency'))
  )
    problems.targetConcurrency = `Use at most ${Number(value('maxConcurrency'))}, the most calls at the same time.`
  number('scaleDownDelay', 0, 3600)
  number('activationTimeout', 1, 120)
  if (changed.compute && !readCompute(changed.compute.to).profile)
    problems.compute =
      'Select a profile. A release records only its CPU and memory, not the profile they came from.'

  const handlers = handlerItems(saved, changed).filter(({ text }) => text)
  if (!handlers.length) problems.handlers = 'A function needs at least one handler.'
  const before: HandlerFields[] = []
  for (const { setting, text } of handlers) {
    const fields = readHandler(text)
    for (const [field, problem] of Object.entries(
      handlerProblems(fields, before, value('maxConcurrency')),
    ))
      problems[`${setting}.${field}`] = problem
    before.push(fields)
  }

  const secrets = secretItems(saved, changed).filter(({ text }) => text)
  for (const { setting, text } of secrets)
    if (readSecret(text).secret === null)
      problems[setting] =
        'This secret no longer exists. Remove the variable, or the function cannot be saved.'
  const fromSecrets = new Set(secrets.map(({ setting }) => secretVariable(setting).toLowerCase()))
  const names = new Set<string>()
  for (const { setting, text } of variableItems(saved, changed).filter((item) => item.text)) {
    const name = readVariable(text).name.trim()
    if (!name) problems[setting] = 'Give the variable a name.'
    else if (!isVariableName(name))
      problems[setting] = 'Use letters, digits and underscores. The first one is no digit.'
    else if (isReserved(name)) problems[setting] = 'vPole sets this variable itself.'
    else if (names.has(name)) problems[setting] = 'Another variable has this name.'
    else if (fromSecrets.has(name.toLowerCase()))
      problems[setting] = 'A secret already fills this variable.'
    names.add(name)
  }
  return problems
}

/** The handlers with a problem in one of their fields, so that their cards can open. */
export const cardsOf = (problems: readonly string[]) =>
  problems
    .filter((setting) => setting.startsWith(handlerPrefix) && setting.includes('.'))
    .map((setting) => setting.slice(0, setting.lastIndexOf('.')))

/** What to send. Call it only when `problemsOf` finds nothing. */
export function specOf(
  saved: FunctionSettings,
  changed: FunctionDraft,
  /** The image of the release that changes. It goes back as it came, also when this form would not take it. */
  current?: Spec['image'],
): FunctionSpec {
  const number = (name: ScalarName) => Number(scalar(saved, changed, name))
  const present = (items: Item[]) => items.filter(({ text }) => text)
  return {
    image:
      current && !changed.image
        ? { server: current.server, name: current.name, tag: current.tag }
        : readImage(scalar(saved, changed, 'image'), registryOf(saved))!,
    configuration: {
      environmentVariables: Object.fromEntries(
        present(variableItems(saved, changed)).map(({ text }) => {
          const { name, value } = readVariable(text)
          // Only the name is trimmed: spaces and line breaks can belong to a value.
          return [name.trim(), value]
        }),
      ),
      secretReferences: Object.fromEntries(
        present(secretItems(saved, changed)).map(({ setting, text }) => {
          const { secret, key } = readSecret(text)
          return [secretVariable(setting), { secret: secret!, key }]
        }),
      ),
    },
    resources: readCompute(scalar(saved, changed, 'compute')).resources,
    scaling: {
      minInstances: number('minInstances'),
      maxInstances: number('maxInstances'),
      targetConcurrencyPerInstance: number('targetConcurrency'),
      maxConcurrencyPerInstance: number('maxConcurrency'),
      scaleDownDelaySeconds: number('scaleDownDelay'),
      activationTimeoutSeconds: number('activationTimeout'),
    },
    handlers: present(handlerItems(saved, changed)).map(({ text }) =>
      writtenHandler(readHandler(text)),
    ),
    internetAccess: Boolean(scalar(saved, changed, 'internetAccess')),
  }
}

/** A schedule in words; a time of the day needs its zone. */
export function scheduleWords(cron: string) {
  const words = cronText(cron)
  return words && !words.includes(':') ? words : [words, 'UTC'].filter(Boolean).join(' ')
}

/** What starts a handler, in one line. */
export function triggerText(fields: HandlerFields) {
  if (fields.trigger === 'http')
    return `HTTP, ${[fields.methods.join(', '), fields.route.trim()].filter(Boolean).join(' ') || 'no route yet'}, ${fields.exposure.toLowerCase()}`
  return fields.cron.trim()
    ? `Timer, ${fields.cron.trim()}, ${scheduleWords(fields.cron).replace(/^Every/, 'every')}`
    : 'Timer, no schedule yet'
}

/** The rules of a handler that its line leaves out. */
export function rulesText(fields: HandlerFields) {
  const concurrency = `At most ${fields.concurrency} at the same time in one instance.`
  if (fields.trigger === 'http') return concurrency
  const waits = list(fields.waits)
  return [
    fields.overlap === 'Forbid'
      ? 'Skips a run while the previous one is still going.'
      : 'Starts a run also while the previous one is still going.',
    fields.missed === 'FireOnce' ? 'Runs once, later, after missed runs.' : 'Skips missed runs.',
    fields.attempts === '1'
      ? 'One attempt.'
      : `${fields.attempts} attempts${waits.length ? `, with ${waits.join(', ')} s between them` : ''}.`,
    concurrency,
  ].join(' ')
}

/** The value of a setting in words. The name of a profile is known only to the page. */
export function settingText(
  setting: string,
  text: string,
  computeName: (text: string) => string,
): string {
  if (setting.startsWith(handlerPrefix)) {
    const fields = readHandler(text)
    // The line of the trigger can be the same when only the rules are new.
    return `${triggerText(fields)}. ${rulesText(fields)}`.replace(/\.$/, '')
  }
  if (setting.startsWith(variablePrefix)) {
    const { name, value } = readVariable(text)
    return `${name}=${value}`
  }
  if (setting.startsWith(secretPrefix)) {
    const { secret, key } = readSecret(text)
    return `${secret ?? 'a deleted secret'}, ${key}`
  }
  if (setting === 'compute') return computeName(text)
  if (setting === 'internetAccess') return text ? 'allowed' : 'not allowed'
  return text || 'nothing'
}

/** The changes in short phrases, for the bar. They hold no value of a variable. */
export function changeTexts(
  saved: FunctionSettings,
  changed: FunctionDraft,
  computeName: (text: string) => string,
) {
  const items = (
    list: Item[],
    kind: string,
    nameOf: (item: { setting: string; text: string }) => string,
  ) =>
    list
      .filter((item) => item.changed)
      .map(({ setting, saved: from, text }) => {
        const name = nameOf({ setting, text: text || from }).trim()
        if (!from) return `new ${kind}${name ? ` ${name}` : ''}`
        if (!text) return `${kind} ${name} removed`
        const before = nameOf({ setting, text: from })
        return before === name ? `${kind} ${name}` : `${kind} ${before} renamed to ${name}`
      })
  const scalars = (Object.keys(scalarLabels) as ScalarName[]).flatMap((name) => {
    const edit = changed[name]
    if (!edit) return []
    if (name === 'internetAccess') return [`Internet access ${edit.to ? 'on' : 'off'}`]
    const [from, to] = [saved[name], edit.to.trim()]
    const colon = from.lastIndexOf(':') + 1
    // Mostly only the tag is new, and the rest of the name is long.
    if (name === 'image' && to.startsWith(from.slice(0, colon)) && to.length > colon)
      return [`Image from ${from.slice(colon)} to ${to.slice(colon)}`]
    return [
      `${scalarLabels[name]} from ${settingText(name, from, computeName)} to ${settingText(name, to, computeName)}`,
    ]
  })
  const [image, others] = changed.image ? [scalars.slice(0, 1), scalars.slice(1)] : [[], scalars]
  return [
    ...image,
    ...items(handlerItems(saved, changed), 'handler', ({ text }) => readHandler(text).name),
    ...others,
    ...items(variableItems(saved, changed), 'variable', ({ text }) => readVariable(text).name),
    ...items(secretItems(saved, changed), 'variable', ({ setting }) => secretVariable(setting)),
  ]
}

const refusals = (attempt: string, kept: string, next: string): Record<string, string> => {
  const outdated = `Somebody else changed the function, ${kept} Look at the page ${next}.`
  return {
    'function-apps.version-changed': outdated,
    'function-apps.revision-changed': outdated,
    'function-apps.pending-revision.exists': `Another release started before this ${attempt}, ${kept}`,
    'function-apps.secret-reference-unavailable': `The function has no access to a secret of one of its variables, ${kept} Remove that variable, or give the function access to the secret again.`,
    // The server does not say which one.
    'secrets.not-found': `A secret of one of the variables no longer exists, ${kept} Look at the variables from secrets.`,
  }
}
const saveRefusals = refusals(
  'save',
  'so nothing was saved. Your changes are kept.',
  'and save again',
)
const repeatRefusals = refusals('attempt', 'so no new release started.', 'before you try again')
/** Why the server did not save the settings, or did not try the same ones again. */
export function saveRefusal(error: unknown, repeated = false) {
  if (!(error instanceof Error)) return undefined
  const known = repeated ? repeatRefusals : saveRefusals
  if (error instanceof ApiError && Object.hasOwn(known, error.code)) return known[error.code]
  // A gateway in front of vPole can also lose the answer after the request arrived.
  if (!(error instanceof ApiError) || [502, 504].includes(error.status))
    return repeated
      ? 'vPole did not answer, so a new release may be starting already. Look at Deployments before you try again.'
      : 'vPole did not answer, so the changes may be saved already. Your changes are kept here. Look at Deployments for a new release before you save again.'
  return error.message
}
