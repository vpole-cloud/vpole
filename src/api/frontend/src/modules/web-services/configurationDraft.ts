// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { WebService, WebServiceSpec } from './types'

const probeNames = ['startup', 'liveness', 'readiness'] as const
export type ProbeName = (typeof probeNames)[number]

/** Every setting except the variables, as text in its field. */
export interface Settings {
  imageServer: string
  imageName: string
  imageTag: string
  instances: string
  /** The profile that the service uses now, or another one. */
  computeProfileId: string
  /** The port of the web traffic: the first one. Empty for a service without ports. */
  targetPort: string
  servicePort: string
  portName: string
  exposure: 'Private' | 'Public'
  internetAccess: boolean
  startupPath: string
  startupPort: string
  livenessPath: string
  livenessPort: string
  readinessPath: string
  readinessPort: string
  /** Empty for an application without metrics. */
  metricsPort: string
  metricsPath: string
}
export type SettingName = keyof Settings

interface Edit<T> {
  /** What the server had when the edit began. */
  from: T
  to: T
}

export interface VariableEdit {
  id: string
  /** The variable that the row changes; none in a new row. */
  saved: { name: string; value: string } | null
  name: string
  value: string
  removed: boolean
}

/**
 * Only what the reader changed. Everything else is read from the service, so it follows the server while
 * the draft is open, and a save cannot put an old value back.
 */
export interface ConfigurationDraft {
  settings: { [Name in SettingName]?: Edit<Settings[Name]> }
  /** The checks that the reader gave another port than the application has; they stay on it. */
  ownPorts: ProbeName[]
  variables: VariableEdit[]
}

export const emptyDraft: ConfigurationDraft = { settings: {}, ownPorts: [], variables: [] }

const defaultMetricsPath = '/metrics'
/** As the server checks it: the whole value is a path, so it has no query. */
const metricsPathPattern = /^\/[A-Za-z0-9\-._~!$&'()*+,;=:@%/]{0,199}$/

export function savedSettings({ spec, exposure, placement }: WebService): Settings {
  const port = spec.config.portMappings.at(0)
  const { startup, liveness, readiness } = spec.probes
  return {
    imageServer: spec.image?.server ?? '',
    imageName: spec.image?.name ?? '',
    imageTag: spec.image?.tag ?? '',
    instances: String(placement?.fixedReplicas ?? 1),
    computeProfileId: placement?.compute.profile.computeProfileId ?? '',
    targetPort: port?.targetPort ?? '',
    servicePort: String(port?.servicePort ?? 80),
    portName: port?.name ?? 'http',
    exposure: exposure.mode,
    internetAccess: spec.internetAccess,
    startupPath: startup.path,
    startupPort: startup.port,
    livenessPath: liveness.path,
    livenessPort: liveness.port,
    readinessPath: readiness.path,
    readinessPort: readiness.port,
    metricsPort: String(spec.metrics?.port ?? ''),
    metricsPath: spec.metrics?.path ?? defaultMetricsPath,
  }
}

/** The settings as the fields show them. */
export function editedSettings(service: WebService, draft: ConfigurationDraft): Settings {
  const edits = Object.entries(draft.settings).map(([name, edit]) => [name, edit.to])
  return { ...savedSettings(service), ...Object.fromEntries(edits) }
}

/** One path and one port stand for the three checks while all of them have the same. */
export function hasOneHealthCheck(settings: Settings) {
  return (
    settings.startupPath === settings.livenessPath &&
    settings.livenessPath === settings.readinessPath &&
    settings.startupPort === settings.livenessPort &&
    settings.livenessPort === settings.readinessPort
  )
}

export function changeSettings(
  service: WebService,
  draft: ConfigurationDraft,
  change: Partial<Settings>,
): ConfigurationDraft {
  const saved = savedSettings(service)
  const next = { ...change }
  const targetPort = change.targetPort ?? editedSettings(service, draft).targetPort
  const ownPorts = probeNames.filter((probe) => {
    const port = change[`${probe}Port`]
    return port === undefined ? draft.ownPorts.includes(probe) : port !== targetPort
  })
  if (change.targetPort !== undefined)
    // A check of the port that the application leaves would fail every rollout, so it moves along. The
    // saved ports decide: a port that is half typed can be empty, or look like the port of a check.
    for (const probe of probeNames) {
      const port = `${probe}Port` as const
      if (saved[port] === saved.targetPort && !ownPorts.includes(probe) && !(port in change))
        next[port] = change.targetPort
    }
  const settings: Record<string, Edit<unknown>> = { ...draft.settings }
  for (const [name, to] of Object.entries(next)) {
    const current = saved[name as SettingName]
    if (to === current) delete settings[name]
    else settings[name] = { from: settings[name]?.from ?? current, to }
  }
  return { ...draft, ownPorts, settings: settings as ConfigurationDraft['settings'] }
}

export interface VariableRow extends VariableEdit {
  changed: boolean
}

const savedRowId = (name: string) => `saved:${name}`

/** The variables of the service with the edits in their places, then those that are only in the draft. */
export function variableRows(service: WebService, draft: ConfigurationDraft): VariableRow[] {
  const variables = service.spec.config.environmentVariables
  const edits = new Map(draft.variables.map((edit) => [edit.id, edit]))
  const rows = Object.entries(variables)
    .sort(([left], [right]) => left.localeCompare(right))
    .map(([name, value]) => {
      const edit = edits.get(savedRowId(name))
      edits.delete(savedRowId(name))
      return edit
        ? { ...edit, changed: true }
        : {
            id: savedRowId(name),
            saved: { name, value },
            name,
            value,
            removed: false,
            changed: false,
          }
    })
  return [...rows, ...[...edits.values()].map((edit) => ({ ...edit, changed: true }))]
}

const isNoChange = ({ saved, name, value, removed }: VariableEdit) =>
  saved ? !removed && name === saved.name && value === saved.value : removed

export function changeVariable(
  service: WebService,
  draft: ConfigurationDraft,
  id: string,
  change: Partial<Pick<VariableEdit, 'name' | 'value' | 'removed'>>,
): ConfigurationDraft {
  const row = variableRows(service, draft).find((item) => item.id === id)
  if (!row) return draft
  const { saved, name, value, removed } = { ...row, ...change }
  const edit = { id, saved, name, value, removed }
  const known = draft.variables.some((item) => item.id === id)
  return {
    ...draft,
    variables: (known
      ? draft.variables.map((item) => (item.id === id ? edit : item))
      : [...draft.variables, edit]
    ).filter((item) => !isNoChange(item)),
  }
}

export const addVariables = (
  draft: ConfigurationDraft,
  added: { id: string; name: string; value: string }[],
): ConfigurationDraft => ({
  ...draft,
  variables: [...draft.variables, ...added.map((row) => ({ ...row, saved: null, removed: false }))],
})

/** Several `NAME=value` lines from the clipboard, or nothing when the text is something else. */
export function pastedVariables(text: string) {
  const lines = text.split(/\r?\n/).filter((line) => line.trim() && !line.trim().startsWith('#'))
  const pairs = lines.map((line) => /^\s*(?:export\s+)?([^\s=]+)\s*=(.*)$/.exec(line))
  if (pairs.length === 0 || pairs.some((pair) => !pair)) return null
  return pairs.map((pair) => ({ name: pair![1], value: pair![2] }))
}

/** A new row that nobody filled in changes nothing. */
const isEmpty = ({ saved, name, value }: VariableEdit) => !saved && name === '' && value === ''

export type Conflict =
  | { kind: 'setting'; name: SettingName; server: Settings[SettingName]; mine: unknown }
  /** `server` is null when somebody else removed the variable. */
  | { kind: 'variable'; id: string; name: string; server: string | null; edit: VariableEdit }

/** What the reader and somebody else both changed, to different values. */
export function conflictsOf(service: WebService, draft: ConfigurationDraft): Conflict[] {
  const saved = savedSettings(service)
  const variables = service.spec.config.environmentVariables
  return [
    ...Object.entries(draft.settings).flatMap(([key, edit]): Conflict[] => {
      const name = key as SettingName
      return edit.from !== saved[name] && edit.to !== saved[name]
        ? [{ kind: 'setting', name, server: saved[name], mine: edit.to }]
        : []
    }),
    ...draft.variables.flatMap((edit): Conflict[] => {
      if (!edit.saved) return []
      const server = Object.hasOwn(variables, edit.saved.name) ? variables[edit.saved.name] : null
      const settled =
        server === edit.saved.value ||
        (edit.removed ? server === null : edit.name === edit.saved.name && edit.value === server)
      return settled ? [] : [{ kind: 'variable', id: edit.id, name: edit.saved.name, server, edit }]
    }),
  ]
}

export function resolveConflict(
  draft: ConfigurationDraft,
  conflict: Conflict,
  keep: 'mine' | 'server',
): ConfigurationDraft {
  if (conflict.kind === 'setting') {
    const settings: Record<string, Edit<unknown>> = { ...draft.settings }
    if (keep === 'server') delete settings[conflict.name]
    else settings[conflict.name] = { from: conflict.server, to: conflict.mine }
    return { ...draft, settings: settings as ConfigurationDraft['settings'] }
  }
  const { edit, server } = conflict
  const others = draft.variables.filter((item) => item.id !== edit.id)
  if (keep === 'server') return { ...draft, variables: others }
  return {
    ...draft,
    variables: [
      ...others,
      server === null
        ? // The variable is gone, so keeping mine adds it again.
          { ...edit, id: `again:${edit.id}`, saved: null }
        : { ...edit, saved: { name: edit.saved!.name, value: server } },
    ],
  }
}

/** Drops the edits that the server already has, for example after a save or when somebody did the same. */
export function withoutSettled(service: WebService, draft: ConfigurationDraft): ConfigurationDraft {
  const saved = savedSettings(service)
  const variables = service.spec.config.environmentVariables
  const settings = Object.entries(draft.settings).filter(
    ([name, edit]) => edit.to !== saved[name as SettingName],
  )
  const rows = draft.variables.filter((edit) => {
    const before = edit.saved && Object.hasOwn(variables, edit.saved.name)
    if (edit.removed) return before
    const renamed = edit.saved && edit.saved.name !== edit.name
    return !(
      Object.hasOwn(variables, edit.name) &&
      variables[edit.name] === edit.value &&
      !(renamed && before)
    )
  })
  return settings.length === Object.keys(draft.settings).length &&
    rows.length === draft.variables.length
    ? draft
    : {
        ...draft,
        settings: Object.fromEntries(settings) as ConfigurationDraft['settings'],
        variables: rows,
      }
}

export interface Problems {
  settings: Partial<Record<SettingName, string>>
  /** By the ID of the row. */
  variables: Record<string, string>
}

const isWholeNumber = (text: string, least: number, most: number) =>
  /^\d+$/.test(text.trim()) && Number(text) >= least && Number(text) <= most

/** What the server would refuse, only for what the reader changed. */
export function problemsOf(service: WebService, draft: ConfigurationDraft): Problems {
  const settings: Problems['settings'] = {}
  const hasMetrics = Boolean(editedSettings(service, draft).metricsPort.trim())
  for (const [key, { to }] of Object.entries(draft.settings)) {
    const name = key as SettingName
    if (name === 'instances' && !isWholeNumber(String(to), 1, 1000))
      settings[name] = 'Use a whole number from 1 to 1000.'
    // Without a port there are no metrics, so an empty path is no mistake either.
    else if (/^metrics/.test(name) && !hasMetrics && !String(to).trim()) continue
    else if (
      (name === 'servicePort' || name === 'metricsPort') &&
      !isWholeNumber(String(to), 1, 65535)
    )
      settings[name] = 'Use a port from 1 to 65535.'
    else if (name === 'metricsPath' && !metricsPathPattern.test(String(to).trim()))
      settings[name] = 'Use a path that starts with / and has no query, up to 200 characters.'
    else if (name !== 'portName' && typeof to === 'string' && !to.trim())
      settings[name] = 'This cannot be empty.'
  }
  // Nothing would read a new path without a port, so it would be lost.
  if (!hasMetrics && draft.settings.metricsPath?.to.trim())
    settings.metricsPort = 'Enter the port that answers on this path.'
  const { connectionEnvironmentReferences, secretEnvironmentReferences } = service.spec.config
  const bound = new Set([
    ...Object.keys(connectionEnvironmentReferences ?? {}),
    ...Object.keys(secretEnvironmentReferences ?? {}),
  ])
  const rows = variableRows(service, draft).filter((row) => !row.removed && !isEmpty(row))
  const uses = new Map<string, number>()
  for (const { name } of rows) uses.set(name.trim(), (uses.get(name.trim()) ?? 0) + 1)
  const variables: Problems['variables'] = {}
  for (const { id, name } of rows.filter((row) => row.changed)) {
    if (!name.trim()) variables[id] = 'Give the variable a name.'
    else if (name.includes('=')) variables[id] = 'A name cannot contain “=”.'
    else if (uses.get(name.trim())! > 1) variables[id] = 'Another variable has this name.'
    else if (bound.has(name.trim()))
      variables[id] = 'A connection or a secret already sets this variable.'
  }
  return { settings, variables }
}

/** The specification to send: the one of the server with the edits in it. */
export function specOf(service: WebService, draft: ConfigurationDraft): WebServiceSpec {
  const { spec } = service
  const settings = editedSettings(service, draft)
  const text = (name: Exclude<SettingName, 'internetAccess'>) =>
    name in draft.settings ? settings[name].trim() : settings[name]
  const [port, ...otherPorts] = spec.config.portMappings.length
    ? spec.config.portMappings
    : [{ protocol: 'TCP', name: '', servicePort: 80, targetPort: '' }]
  const targetPort = text('targetPort')
  const probe = (name: ProbeName) => ({
    ...spec.probes[name],
    path: text(`${name}Path`),
    port: text(`${name}Port`),
  })
  return {
    ...spec,
    image: spec.image && {
      ...spec.image,
      server: text('imageServer'),
      name: text('imageName'),
      tag: text('imageTag'),
    },
    internetAccess: settings.internetAccess,
    metrics: text('metricsPort')
      ? { port: Number(text('metricsPort')), path: text('metricsPath') }
      : null,
    config: {
      ...spec.config,
      environmentVariables: Object.fromEntries(
        variableRows(service, draft)
          .filter((row) => !row.removed && !isEmpty(row))
          // Only the name is trimmed: spaces and line breaks can belong to a value.
          .map(({ name, value, changed }) => [changed ? name.trim() : name, value]),
      ),
      portMappings: targetPort
        ? [
            {
              ...port,
              servicePort: Number(text('servicePort')),
              targetPort,
              name: text('portName'),
            },
            ...otherPorts,
          ]
        : spec.config.portMappings,
    },
    probes: {
      startup: probe('startup'),
      liveness: probe('liveness'),
      readiness: probe('readiness'),
    },
  }
}

const names: Record<SettingName, string> = {
  imageServer: 'Registry',
  imageName: 'Image',
  imageTag: 'Tag',
  instances: 'Instances',
  computeProfileId: 'Compute profile',
  targetPort: 'Application port',
  servicePort: 'Service port',
  portName: 'Port name',
  exposure: 'Who can open it',
  internetAccess: 'Calls to the internet',
  startupPath: 'Startup check path',
  startupPort: 'Startup check port',
  livenessPath: 'Liveness check path',
  livenessPort: 'Liveness check port',
  readinessPath: 'Readiness check path',
  readinessPort: 'Readiness check port',
  metricsPort: 'Metrics port',
  metricsPath: 'Metrics path',
}
export const settingLabel = (name: SettingName) => names[name]

/** The value of a setting in words; a profile is known only to the page. */
export function settingText(
  name: SettingName,
  value: unknown,
  profileName: (id: string) => string,
): string {
  if (name === 'exposure') return value === 'Public' ? 'everyone' : 'only connected resources'
  if (name === 'internetAccess') return value ? 'allowed' : 'not allowed'
  if (name === 'computeProfileId') return profileName(String(value))
  return String(value) || 'none'
}

/** Names every change for the save bar. Values of variables are not repeated there. */
export function describeChanges(
  service: WebService,
  draft: ConfigurationDraft,
  profileName: (id: string) => string,
): string[] {
  const saved = savedSettings(service)
  const after = editedSettings(service, draft)
  const oneCheck = hasOneHealthCheck(saved) && hasOneHealthCheck(after)
  const settings = (Object.keys(names) as SettingName[]).flatMap((name) => {
    if (!(name in draft.settings)) return []
    // Three equal checks are one field, so they are one change.
    if (oneCheck && /^(startup|liveness)/.test(name)) return []
    // The port and the path are one place.
    if (name === 'metricsPath' && 'metricsPort' in draft.settings) return []
    if (name === 'metricsPort' || name === 'metricsPath')
      return after.metricsPort.trim()
        ? [`Metrics from port ${after.metricsPort}, path ${after.metricsPath}`]
        : ['no metrics of the application']
    const label = oneCheck ? names[name].replace('Readiness', 'Health') : names[name]
    const [from, to] = [saved[name], after[name]].map((value) =>
      settingText(name, value, profileName),
    )
    return [`${label} from ${from} to ${to}`]
  })
  const variables = draft.variables
    .filter((edit) => !isEmpty(edit))
    .map(({ saved: before, name, removed }) => {
      if (!before) return `new variable ${name.trim() || 'without a name'}`
      if (removed) return `variable ${before.name} removed`
      return name.trim() === before.name
        ? `variable ${name.trim()} changed`
        : `variable ${before.name} renamed to ${name.trim() || 'nothing'}`
    })
  return [...settings, ...variables]
}
