// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { ProbeConfig, WebService, WebServiceSpec } from './types'

export const probeNames = ['startup', 'liveness', 'readiness'] as const
export type ProbeName = (typeof probeNames)[number]
/** How a check asks the application. */
export type ProbeKind = 'http' | 'tcp' | 'command' | 'none'

/** The times of a check that the console adds. */
export const defaultProbeTimes = {
  initialDelaySeconds: 10,
  periodSeconds: 10,
  timeoutSeconds: 5,
  failureThreshold: 3,
  successThreshold: 1,
}

/** Every setting except the variables, as text in its field. */
export interface Settings {
  imageServer: string
  imageName: string
  imageTag: string
  instances: string
  /** The profile that the service uses now, or another one. */
  computeProfileId: string
  /** Whether the service has ports. Without them it is a worker that nothing can connect to. */
  listens: boolean
  /** The port of the web traffic: the first one. Empty for a service without ports. */
  targetPort: string
  servicePort: string
  portName: string
  exposure: 'Private' | 'Public'
  internetAccess: boolean
  /** One argument in each line. Empty for what the image has. */
  command: string
  args: string
  /** Empty for the user of the image. */
  userId: string
  startupKind: ProbeKind
  startupPath: string
  startupPort: string
  /** One argument in each line. */
  startupCommand: string
  livenessKind: ProbeKind
  livenessPath: string
  livenessPort: string
  livenessCommand: string
  readinessKind: ProbeKind
  readinessPath: string
  readinessPort: string
  readinessCommand: string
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
  /** What the reader had in the settings that went away with the ports; it comes back with them. */
  withoutPorts: { [Name in SettingName]?: Edit<Settings[Name]> | null }
  variables: VariableEdit[]
}

export const emptyDraft: ConfigurationDraft = {
  settings: {},
  ownPorts: [],
  withoutPorts: {},
  variables: [],
}

const defaultMetricsPath = '/metrics'
/** As the server checks it: the whole value is a path, so it has no query. */
const metricsPathPattern = /^\/[A-Za-z0-9\-._~!$&'()*+,;=:@%/]{0,199}$/

const kindOf = (probe: ProbeConfig | null | undefined): ProbeKind =>
  probe?.http ? 'http' : probe?.tcp ? 'tcp' : probe?.command ? 'command' : 'none'

/** Whether a field with one argument in each line can show the command. Only the API writes another one. */
export const fitsLines = (command: readonly string[] | null | undefined) =>
  (command ?? []).every((argument) => argument.trim() && !/[\r\n]/.test(argument))
/**
 * Whether a page has no field for a command. It needs one while the text is edited: somebody can save such a command
 * meanwhile, and then the reader has to choose between the two.
 */
export const isOnlyForApi = (command: readonly string[] | null | undefined, text: string) =>
  !fitsLines(command) && text === (command ?? []).join('\n')
const linesOf = (text: string) => text.split(/\r?\n/).filter((line) => line.trim())

export function savedSettings({ spec, exposure, placement }: WebService): Settings {
  const port = spec.config.portMappings.at(0)
  const { startup, liveness, readiness } = spec.probes
  const path = (probe: typeof startup) => probe?.http?.path ?? '/'
  // The port of the application is the first guess for a check that has none yet.
  const checkPort = (probe: typeof startup) =>
    probe?.http?.port ?? probe?.tcp?.port ?? port?.targetPort ?? ''
  const command = (probe: typeof startup) => (probe?.command ?? []).join('\n')
  return {
    imageServer: spec.image?.server ?? '',
    imageName: spec.image?.name ?? '',
    imageTag: spec.image?.tag ?? '',
    instances: String(placement?.fixedReplicas ?? 1),
    computeProfileId: placement?.compute.profile.computeProfileId ?? '',
    listens: port !== undefined,
    targetPort: port?.targetPort ?? '',
    servicePort: String(port?.servicePort ?? 80),
    portName: port?.name ?? 'http',
    exposure: exposure.mode,
    internetAccess: spec.internetAccess,
    command: (spec.command ?? []).join('\n'),
    args: (spec.args ?? []).join('\n'),
    userId: String(spec.userId ?? ''),
    startupKind: kindOf(startup),
    startupPath: path(startup),
    startupPort: checkPort(startup),
    startupCommand: command(startup),
    livenessKind: kindOf(liveness),
    livenessPath: path(liveness),
    livenessPort: checkPort(liveness),
    livenessCommand: command(liveness),
    readinessKind: kindOf(readiness),
    readinessPath: path(readiness),
    readinessPort: checkPort(readiness),
    readinessCommand: command(readiness),
    metricsPort: String(spec.metrics?.port ?? ''),
    metricsPath: spec.metrics?.path ?? defaultMetricsPath,
  }
}

/** The settings as the fields show them. */
export function editedSettings(service: WebService, draft: ConfigurationDraft): Settings {
  const edits = Object.entries(draft.settings).map(([name, edit]) => [name, edit.to])
  return { ...savedSettings(service), ...Object.fromEntries(edits) }
}

const partsOf = {
  http: ['Path', 'Port'],
  tcp: ['Port'],
  command: ['Command'],
  none: [],
} as const satisfies Record<ProbeKind, readonly string[]>

/** The settings that a check of this kind has. */
export const checkParts = (settings: Settings, probe: ProbeName) =>
  partsOf[settings[`${probe}Kind`]].map((part) => `${probe}${part}` as const)

/** One set of fields stands for the three checks while all of them are the same. */
export function hasOneHealthCheck(settings: Settings) {
  const [first, ...others] = probeNames.map((probe) =>
    JSON.stringify([
      settings[`${probe}Kind`],
      ...checkParts(settings, probe).map((name) => settings[name]),
    ]),
  )
  return others.every((check) => check === first)
}

/** The three checks as the readiness check is. A command that lines cannot show would change on the way, so it stays. */
export const oneCheckForAll = (settings: Settings, { probes }: WebServiceSpec): Partial<Settings> =>
  Object.fromEntries(
    (['Kind', 'Path', 'Port', 'Command'] as const)
      .filter((part) => part !== 'Command' || fitsLines(probes.readiness?.command))
      .flatMap((part) =>
        probeNames.map((probe) => [`${probe}${part}`, settings[`readiness${part}`]]),
      ),
  )

/** The checks in a few words, for a summary. */
export function healthCheckText(settings: Settings) {
  if (!hasOneHealthCheck(settings)) return 'a health check of its own for each purpose'
  switch (settings.readinessKind) {
    case 'http':
      return `health check on ${settings.readinessPath}`
    case 'tcp':
      return `health check on port ${settings.readinessPort}`
    case 'command':
      return 'health check with a command'
    case 'none':
      return 'no health check'
  }
}

export function changeSettings(
  service: WebService,
  draft: ConfigurationDraft,
  change: Partial<Settings>,
): ConfigurationDraft {
  const saved = savedSettings(service)
  const before = editedSettings(service, draft)
  const next = { ...change }
  const targetPort = change.targetPort ?? before.targetPort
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
  let { withoutPorts } = draft
  if (change.listens === false && before.listens) {
    // Nobody can open a service without ports, and a check of the application port would never succeed.
    if (before.exposure === 'Public') next.exposure = 'Private'
    for (const probe of probeNames)
      if (/^(http|tcp)$/.test(before[`${probe}Kind`]) && before[`${probe}Port`] === targetPort)
        next[`${probe}Kind`] = 'none'
    withoutPorts = Object.fromEntries(
      Object.keys(next)
        .filter((name) => !(name in change))
        .map((name) => [name, draft.settings[name as SettingName] ?? null]),
    )
  } else if (change.listens) {
    for (const [name, edit] of Object.entries(withoutPorts)) {
      // What the reader chose since then stays.
      if (before[name as SettingName] !== (name === 'exposure' ? 'Private' : 'none')) continue
      if (edit) settings[name] = edit
      else delete settings[name]
    }
    withoutPorts = {}
  }
  for (const [name, to] of Object.entries(next)) {
    const current = saved[name as SettingName]
    if (to === current) delete settings[name]
    else settings[name] = { from: settings[name]?.from ?? current, to }
  }
  return {
    ...draft,
    ownPorts,
    withoutPorts,
    settings: settings as ConfigurationDraft['settings'],
  }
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
  const after = editedSettings(service, draft)
  const hasMetrics = Boolean(after.metricsPort.trim())
  for (const [key, { to }] of Object.entries(draft.settings)) {
    const name = key as SettingName
    // The checks follow below, and a service without ports has no settings of a port.
    if (/^(startup|liveness|readiness)/.test(name)) continue
    if (!after.listens && /^(targetPort|servicePort|portName)$/.test(name)) continue
    if (name === 'instances' && !isWholeNumber(String(to), 1, 1000))
      settings[name] = 'Use a whole number from 1 to 1000.'
    // Empty means what the image has.
    else if (/^(command|args|userId)$/.test(name) && !String(to).trim()) continue
    else if (name === 'userId' && !isWholeNumber(String(to), 1, 2147483647))
      settings[name] = 'Use a whole number from 1 to 2147483647. An application cannot run as root.'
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
  if (after.listens && 'listens' in draft.settings && !after.targetPort.trim())
    settings.targetPort = 'Enter the port that the application listens on.'
  for (const probe of probeNames) {
    const parts = checkParts(after, probe)
    if (![`${probe}Kind` as const, ...parts].some((name) => name in draft.settings)) continue
    for (const name of parts) {
      const value = after[name].trim()
      if (!value) settings[name] = 'This cannot be empty.'
      else if (/Port$/.test(name) && !isWholeNumber(value, 1, 65535))
        settings[name] = 'Use a port from 1 to 65535.'
      else if (/Path$/.test(name) && !value.startsWith('/'))
        settings[name] = 'Use a path that starts with /.'
    }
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
  const text = (name: Exclude<SettingName, 'internetAccess' | 'listens'>) =>
    name in draft.settings ? settings[name].trim() : settings[name]
  const [port, ...otherPorts] = spec.config.portMappings.length
    ? spec.config.portMappings
    : [{ protocol: 'TCP', name: '', servicePort: 80, targetPort: '' }]
  const targetPort = text('targetPort')
  const probe = (name: ProbeName): ProbeConfig | null => {
    const kind = settings[`${name}Kind`]
    const { http, tcp, command, ...times } = (spec.probes[name] ?? defaultProbeTimes) as ProbeConfig
    const port = text(`${name}Port`)
    switch (kind) {
      case 'http':
        return { ...times, http: { ...http, path: text(`${name}Path`), port } }
      case 'tcp':
        return { ...times, tcp: { ...tcp, port } }
      case 'command': {
        const field = `${name}Command` as const
        return {
          ...times,
          command: field in draft.settings ? linesOf(settings[field]) : (command ?? []),
        }
      }
      case 'none':
        return null
    }
  }
  const lines = (name: 'command' | 'args') => {
    const values = linesOf(settings[name])
    return values.length ? values : null
  }
  return {
    ...spec,
    // An untouched list keeps what lines cannot show.
    ...('command' in draft.settings && { command: lines('command') }),
    ...('args' in draft.settings && { args: lines('args') }),
    ...('userId' in draft.settings && {
      userId: text('userId') ? Number(text('userId')) : null,
    }),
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
      portMappings: !settings.listens
        ? []
        : targetPort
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
  listens: 'What the application does',
  targetPort: 'Application port',
  servicePort: 'Service port',
  portName: 'Port name',
  exposure: 'Who can open it',
  internetAccess: 'Calls to the internet',
  command: 'Command',
  args: 'Arguments',
  userId: 'User ID',
  startupKind: 'Startup check',
  startupPath: 'Startup check path',
  startupPort: 'Startup check port',
  startupCommand: 'Startup check command',
  livenessKind: 'Liveness check',
  livenessPath: 'Liveness check path',
  livenessPort: 'Liveness check port',
  livenessCommand: 'Liveness check command',
  readinessKind: 'Readiness check',
  readinessPath: 'Readiness check path',
  readinessPort: 'Readiness check port',
  readinessCommand: 'Readiness check command',
  metricsPort: 'Metrics port',
  metricsPath: 'Metrics path',
}
export const settingLabel = (name: SettingName) => names[name]

const kindText: Record<ProbeKind, string> = {
  http: 'HTTP',
  tcp: 'TCP',
  command: 'a command',
  none: 'none',
}

/** The value of a setting in words; a profile is known only to the page. */
export function settingText(
  name: SettingName,
  value: unknown,
  profileName: (id: string) => string,
): string {
  if (name === 'exposure') return value === 'Public' ? 'everyone' : 'only connected resources'
  if (name === 'internetAccess') return value ? 'allowed' : 'not allowed'
  if (name === 'listens') return value ? 'answers requests' : 'works in the background'
  if (/Kind$/.test(name)) return kindText[value as ProbeKind]
  if (name === 'computeProfileId') return profileName(String(value))
  if (name === 'userId' || name === 'command') return String(value) || 'the one of the image'
  if (name === 'args') return String(value) || 'those of the image'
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
    // Without ports nobody can open the service, and its port settings are gone.
    if (!after.listens && /^(exposure|targetPort|servicePort|portName)$/.test(name)) return []
    const probe = probeNames.find((item) => name.startsWith(item))
    // Another kind of check brings its own settings, so it is one change.
    if (
      probe &&
      name !== `${probe}Kind` &&
      (`${probe}Kind` in draft.settings || !checkParts(after, probe).some((part) => part === name))
    )
      return []
    // Three equal checks are one field, so they are one change.
    if (oneCheck && /^(startup|liveness)/.test(name)) return []
    // The port and the path are one place.
    if (name === 'metricsPath' && 'metricsPort' in draft.settings) return []
    if (name === 'metricsPort' || name === 'metricsPath')
      return after.metricsPort.trim()
        ? [`Metrics from port ${after.metricsPort}, path ${after.metricsPath}`]
        : ['no metrics of the application']
    const label = oneCheck ? names[name].replace('Readiness', 'Health') : names[name]
    if (/Command$|^(command|args)$/.test(name)) return [`${label} changed`]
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
