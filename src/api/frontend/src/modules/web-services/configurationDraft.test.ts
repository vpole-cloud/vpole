// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { describe, expect, it } from 'vitest'
import { webService } from '../../test/fixtures'
import {
  addVariables,
  changeSettings,
  changeVariable,
  conflictsOf,
  describeChanges,
  editedSettings,
  emptyDraft,
  hasOneHealthCheck,
  oneCheckForAll,
  pastedVariables,
  problemsOf,
  resolveConflict,
  specOf,
  variableRows,
  withoutSettled,
  type ConfigurationDraft,
} from './configurationDraft'
import type { WebService } from './types'

const base = webService()
const check = (path: string, port: string, initialDelaySeconds: number) => ({
  http: { path, port },
  initialDelaySeconds,
  periodSeconds: 20,
})
const spec: WebService['spec'] = {
  ...base.spec,
  config: {
    environmentVariables: { GREETING: '  hello  ', CERTIFICATE: 'first\nsecond' },
    portMappings: [
      { servicePort: 80, targetPort: '8080', protocol: 'TCP', name: 'web' },
      { servicePort: 5353, targetPort: '5353', protocol: 'UDP', name: 'names' },
    ],
    connectionEnvironmentReferences: {
      DB_HOST: { connectionId: 'c', connection: 'db', valueKind: 'Host' },
    },
    secretEnvironmentReferences: {},
  },
  probes: {
    startup: check('/ready', '8080', 60),
    liveness: check('/ready', '8080', 30),
    readiness: check('/ready', '8080', 5),
  },
  metrics: { port: 9090, path: '/metrics' },
}
const service: WebService = { ...base, spec }
const withVariables = (environmentVariables: Record<string, string>): WebService => ({
  ...service,
  spec: { ...spec, config: { ...spec.config, environmentVariables } },
})
const idOf = (draft: ConfigurationDraft, name: string, of = service) =>
  variableRows(of, draft).find((row) => row.name === name)!.id
const profile = (id: string) => `profile ${id}`

describe('the specification to send', () => {
  it('is the one of the server when nothing changed', () => {
    expect(specOf(service, emptyDraft)).toEqual(spec)
  })

  it('keeps the other ports, the times of the checks and the values of variables', () => {
    const draft = changeSettings(service, emptyDraft, { imageTag: ' 2 ', servicePort: '81' })
    expect(specOf(service, draft)).toEqual({
      ...spec,
      image: { ...spec.image, tag: '2' },
      config: {
        ...spec.config,
        portMappings: [
          { ...spec.config.portMappings[0], servicePort: 81 },
          spec.config.portMappings[1],
        ],
      },
    })
  })

  it('has a port only when the reader gives one to a service without ports', () => {
    const none = { ...service, spec: { ...spec, config: { ...spec.config, portMappings: [] } } }
    expect(specOf(none, emptyDraft).config.portMappings).toEqual([])
    const draft = changeSettings(none, emptyDraft, { listens: true, targetPort: '3000' })
    expect(specOf(none, draft).config.portMappings).toEqual([
      { servicePort: 80, targetPort: '3000', protocol: 'TCP', name: 'http' },
    ])
  })

  it('has metrics only with a port, on the usual path unless the reader names another', () => {
    const none = { ...service, spec: { ...spec, metrics: null } }
    expect(specOf(none, emptyDraft).metrics).toBeNull()
    const port = changeSettings(none, emptyDraft, { metricsPort: ' 9100 ' })
    expect(specOf(none, port).metrics).toEqual({ port: 9100, path: '/metrics' })
    const path = changeSettings(none, port, { metricsPath: '/stats' })
    expect(specOf(none, path).metrics).toEqual({ port: 9100, path: '/stats' })
    const off = changeSettings(service, emptyDraft, { metricsPort: '' })
    expect(specOf(service, off).metrics).toBeNull()
  })

  it('changes, renames, removes and adds variables, and keeps spaces and line breaks', () => {
    let draft = changeVariable(service, emptyDraft, idOf(emptyDraft, 'GREETING'), {
      name: 'WELCOME',
    })
    draft = addVariables(draft, [
      { id: 'new', name: ' KEY ', value: ' a\nb ' },
      { id: 'empty', name: '', value: '' },
    ])
    expect(specOf(service, draft).config.environmentVariables).toEqual({
      WELCOME: '  hello  ',
      CERTIFICATE: 'first\nsecond',
      KEY: ' a\nb ',
    })
    draft = changeVariable(service, draft, idOf(draft, 'CERTIFICATE'), { removed: true })
    expect(Object.keys(specOf(service, draft).config.environmentVariables)).not.toContain(
      'CERTIFICATE',
    )
  })
})

describe('the health check', () => {
  it('moves with the application port, but not when it had its own', () => {
    const draft = changeSettings(service, emptyDraft, { targetPort: '3000' })
    expect(editedSettings(service, draft).readinessPort).toBe('3000')
    expect(describeChanges(service, draft, profile)).toEqual([
      'Application port from 8080 to 3000',
      'Health check port from 8080 to 3000',
    ])

    const own = {
      ...service,
      spec: { ...spec, probes: { ...spec.probes, liveness: check('/alive', '8081', 30) } },
    }
    const moved = editedSettings(own, changeSettings(own, emptyDraft, { targetPort: '3000' }))
    expect(moved.livenessPort).toBe('8081')
    expect(moved.readinessPort).toBe('3000')
    expect(hasOneHealthCheck(moved)).toBe(false)
  })

  /** The port as the reader types it: every key is a change. */
  const typed = (of: WebService, texts: string[], start = emptyDraft) =>
    texts.reduce((draft, targetPort) => changeSettings(of, draft, { targetPort }), start)
  const withChecksOn = (application: string, port: string): WebService => ({
    ...service,
    spec: {
      ...spec,
      config: {
        ...spec.config,
        portMappings: [{ ...spec.config.portMappings[0], targetPort: application }],
      },
      probes: {
        startup: check('/', port, 1),
        liveness: check('/', port, 1),
        readiness: check('/', port, 1),
      },
    },
  })

  it('follows a port that is deleted and typed again', () => {
    const draft = typed(service, ['808', '80', '8', '', '3', '30', '300', '3000'])
    expect(editedSettings(service, draft).readinessPort).toBe('3000')
  })

  it('keeps its own port when the typed one looks the same for a moment', () => {
    const saved = withChecksOn('8081', '80')
    const draft = typed(saved, ['808', '80', '809', '8090'])
    expect(Object.keys(draft.settings)).toEqual(['targetPort'])

    // Also when the reader chose it in this draft.
    const own = changeSettings(service, emptyDraft, {
      startupPort: '80',
      livenessPort: '80',
      readinessPort: '80',
    })
    const moved = typed(service, ['808', '80', '809', '8090'], own)
    expect(editedSettings(service, moved).readinessPort).toBe('80')
  })

  it('stays where the reader put it back, and follows again from the application port', () => {
    const moved = changeSettings(service, emptyDraft, { targetPort: '3000' })
    const back = changeSettings(service, moved, { readinessPort: '8080' })
    expect(editedSettings(service, typed(service, ['3001'], back)).readinessPort).toBe('8080')
    const joined = changeSettings(service, back, { readinessPort: '3000' })
    expect(editedSettings(service, typed(service, ['3001'], joined)).readinessPort).toBe('3001')
  })

  it('comes back when the application port does', () => {
    let draft = changeSettings(service, emptyDraft, { targetPort: '80801' })
    draft = changeSettings(service, draft, { targetPort: '8080' })
    expect(draft).toEqual(emptyDraft)
  })
})

describe('checks of another kind', () => {
  const command = ['cat', '/tmp/is ready']
  const readiness = { command, initialDelaySeconds: 5, periodSeconds: 20 }
  const mixed: WebService = {
    ...service,
    spec: { ...spec, probes: { startup: null, liveness: spec.probes.liveness, readiness } },
  } as WebService

  it('all get the readiness command, each with its own times', () => {
    const one = oneCheckForAll(editedSettings(mixed, emptyDraft), mixed.spec)
    const { probes } = specOf(mixed, changeSettings(mixed, emptyDraft, one))
    expect([probes.startup, probes.liveness, probes.readiness].map((it) => it!.command)).toEqual([
      command,
      command,
      command,
    ])
    expect(probes.liveness).toEqual({ command, initialDelaySeconds: 30, periodSeconds: 20 })
  })

  it('never get a command that lines cannot show, also after another kind was chosen', () => {
    const script = { ...readiness, command: ['sh', '-c', 'if true\nthen exit 0\nfi'] }
    const written = {
      ...mixed,
      spec: { ...spec, probes: { ...mixed.spec.probes, readiness: script } },
    } as WebService
    const kinds = (kind: 'http' | 'command') => ({
      startupKind: kind,
      livenessKind: kind,
      readinessKind: kind,
    })
    const http = changeSettings(written, emptyDraft, { readinessKind: 'http' })
    const one = changeSettings(
      written,
      http,
      oneCheckForAll(editedSettings(written, http), written.spec),
    )
    expect(hasOneHealthCheck(editedSettings(written, one))).toBe(true)
    const back = changeSettings(written, one, kinds('command'))
    const { probes } = specOf(written, back)
    expect([probes.startup, probes.liveness, probes.readiness].map((it) => it!.command)).toEqual([
      [],
      [],
      script.command,
    ])
    expect(hasOneHealthCheck(editedSettings(written, back))).toBe(false)
    expect(problemsOf(written, back).settings).toMatchObject({
      startupCommand: expect.any(String),
      livenessCommand: expect.any(String),
    })
  })

  it('come back with public access when a worker gets its port again', () => {
    const open = { ...service, exposure: { ...service.exposure, mode: 'Public' as const } }
    const worker = changeSettings(open, emptyDraft, { listens: false })
    expect(editedSettings(open, worker)).toMatchObject({
      exposure: 'Private',
      startupKind: 'none',
      livenessKind: 'none',
      readinessKind: 'none',
    })
    expect(specOf(open, worker).config.portMappings).toEqual([])
    const again = changeSettings(open, worker, { listens: true })
    expect(editedSettings(open, again)).toEqual(editedSettings(open, emptyDraft))
    expect(specOf(open, again)).toEqual(spec)
  })
})

describe('the command, the arguments and the user', () => {
  const script = ['sh', '-c', 'if true\nthen exit 0\nfi']
  const own: WebService = {
    ...service,
    spec: { ...spec, command: script, args: ['work', '--queue=mail'], userId: 1000 },
  }
  const sent = (of: WebService, change: Parameters<typeof changeSettings>[2]) => {
    const { command, args, userId } = specOf(of, changeSettings(of, emptyDraft, change))
    return { command, args, userId }
  }

  it('have one argument in each line, without a shell', () =>
    expect(
      sent(service, { command: 'node\n', args: 'worker.js\r\n\n two words ', userId: ' 1000 ' }),
    ).toEqual({ command: ['node'], args: ['worker.js', ' two words '], userId: 1000 }))

  it('are those of the image when they are empty', () => {
    expect(specOf(service, emptyDraft)).toEqual(spec)
    expect(sent(own, { command: '', args: ' ', userId: '' })).toEqual({
      command: null,
      args: null,
      userId: null,
    })
    const draft = changeSettings(own, emptyDraft, { command: '', args: '', userId: '' })
    expect(problemsOf(own, draft).settings).toEqual({})
  })

  it('keep what lines cannot show when another setting changes', () =>
    expect(sent(own, { args: 'work' })).toEqual({ command: script, args: ['work'], userId: 1000 }))

  it.each(['0', '-1', '1.5', 'node', '2147483648'])('refuse the user %s', (userId) =>
    expect(problemsOf(service, changeSettings(service, emptyDraft, { userId })).settings).toEqual({
      userId: expect.stringContaining('cannot run as root'),
    }),
  )
})

describe('a draft while somebody else changes the service', () => {
  const later = (change: Partial<WebService['spec']>) => ({
    ...service,
    activeRevision: 2,
    spec: { ...spec, ...change },
  })

  it('takes the untouched settings from the server', () => {
    const draft = changeSettings(service, emptyDraft, { exposure: 'Public' })
    const now = later({ internetAccess: true, image: { ...spec.image!, tag: 'theirs' } })
    expect(conflictsOf(now, draft)).toEqual([])
    expect(specOf(now, draft)).toEqual(now.spec)
    expect(editedSettings(now, draft)).toMatchObject({ exposure: 'Public', imageTag: 'theirs' })
  })

  it('asks when both changed one setting, and not when both did the same', () => {
    const draft = changeSettings(service, emptyDraft, { imageTag: 'mine' })
    const theirs = later({ image: { ...spec.image!, tag: 'theirs' } })
    const [conflict] = conflictsOf(theirs, draft)
    expect(conflict).toMatchObject({ name: 'imageTag', server: 'theirs', mine: 'mine' })
    const mine = resolveConflict(draft, conflict, 'mine')
    expect(conflictsOf(theirs, mine)).toEqual([])
    expect(specOf(theirs, mine).image!.tag).toBe('mine')
    expect(resolveConflict(draft, conflict, 'server')).toEqual(emptyDraft)

    const same = later({ image: { ...spec.image!, tag: 'mine' } })
    expect(conflictsOf(same, draft)).toEqual([])
    expect(withoutSettled(same, draft)).toEqual(emptyDraft)
  })

  it('asks about a variable that both changed, or that one removed', () => {
    const id = idOf(emptyDraft, 'GREETING')
    const changed = changeVariable(service, emptyDraft, id, { value: 'mine' })
    const removed = changeVariable(service, emptyDraft, id, { removed: true })
    const theirs = withVariables({ GREETING: 'theirs' })
    const gone = withVariables({})

    const [both] = conflictsOf(theirs, changed)
    expect(both).toMatchObject({ kind: 'variable', name: 'GREETING', server: 'theirs' })
    expect(
      specOf(theirs, resolveConflict(changed, both, 'mine')).config.environmentVariables,
    ).toEqual({ GREETING: 'mine' })
    expect(resolveConflict(changed, both, 'server')).toEqual(emptyDraft)

    const [deleted] = conflictsOf(gone, changed)
    expect(deleted).toMatchObject({ server: null })
    const kept = resolveConflict(changed, deleted, 'mine')
    expect(conflictsOf(gone, kept)).toEqual([])
    expect(specOf(gone, kept).config.environmentVariables).toEqual({ GREETING: 'mine' })

    expect(conflictsOf(theirs, removed)).toHaveLength(1)
    expect(conflictsOf(gone, removed)).toEqual([])
    expect(withoutSettled(gone, removed)).toEqual(emptyDraft)
  })

  it('has nothing left after its own save', () => {
    let draft = changeSettings(service, emptyDraft, { imageTag: 'next' })
    draft = changeVariable(service, draft, idOf(draft, 'GREETING'), { name: 'WELCOME' })
    draft = changeVariable(service, draft, idOf(draft, 'CERTIFICATE'), { removed: true })
    draft = addVariables(draft, [{ id: 'new', name: 'KEY', value: '1' }])
    const saved = { ...service, spec: specOf(service, draft) }
    expect(withoutSettled(saved, draft)).toEqual(emptyDraft)
    // An edit that is not on the server stays.
    expect(withoutSettled(service, draft)).toBe(draft)
  })
})

describe('what the server would refuse', () => {
  it('is said at the setting', () => {
    const draft = changeSettings(service, emptyDraft, {
      instances: '0',
      servicePort: '70000',
      imageTag: ' ',
      portName: '',
    })
    expect(Object.keys(problemsOf(service, draft).settings).sort()).toEqual([
      'imageTag',
      'instances',
      'servicePort',
    ])
  })

  it.each([
    ['0', '/metrics', ['metricsPort']],
    ['65536', '/metrics', ['metricsPort']],
    ['9100', 'metrics', ['metricsPath']],
    ['9100', '/metrics?all=1', ['metricsPath']],
    ['9100', `/${'a'.repeat(200)}`, ['metricsPath']],
    ['9100', `/${'a'.repeat(199)}`, []],
    ['', '/metrics', []],
    // Without a port nothing reads the path, so an empty one is no mistake.
    ['', '', []],
    ['', ' ', []],
    // A new path would be lost without a word.
    ['', '/stats', ['metricsPort']],
    ['9100', '', ['metricsPath']],
  ])('is said for metrics on port %j and path %j', (metricsPort, metricsPath, refused) => {
    const draft = changeSettings(service, emptyDraft, { metricsPort, metricsPath })
    expect(Object.keys(problemsOf(service, draft).settings)).toEqual(refused)
  })

  it('is said at the variable', () => {
    const draft = addVariables(emptyDraft, [
      { id: 'used', name: 'GREETING', value: '' },
      { id: 'bound', name: 'DB_HOST', value: '' },
      { id: 'nameless', name: '', value: 'x' },
      { id: 'empty', name: '', value: '' },
      { id: 'fine', name: 'FINE', value: '' },
    ])
    expect(problemsOf(service, draft).variables).toEqual({
      used: 'Another variable has this name.',
      bound: 'A connection or a secret already sets this variable.',
      nameless: 'Give the variable a name.',
    })
    // A name is free again when its variable leaves in the same save.
    const freed = changeVariable(service, draft, idOf(emptyDraft, 'GREETING'), { removed: true })
    expect(problemsOf(service, freed).variables).not.toHaveProperty('used')
  })
})

it('names every change without the values of variables', () => {
  let draft = changeSettings(service, emptyDraft, {
    instances: '3',
    exposure: 'Public',
    computeProfileId: 'large',
  })
  draft = changeVariable(service, draft, idOf(draft, 'GREETING'), { value: 'secret value' })
  draft = changeVariable(service, draft, idOf(draft, 'CERTIFICATE'), { removed: true })
  draft = addVariables(draft, [{ id: 'new', name: 'KEY', value: 'other value' }])
  const changes = describeChanges(service, draft, profile)
  expect(changes).toContain('Who can open it from only connected resources to everyone')
  expect(changes.slice(-3)).toEqual([
    'variable GREETING changed',
    'variable CERTIFICATE removed',
    'new variable KEY',
  ])
  expect(changes.join()).not.toMatch(/value/)
})

it.each([
  [{ metricsPort: '9100' }, 'Metrics from port 9100, path /metrics'],
  [{ metricsPath: '/stats' }, 'Metrics from port 9090, path /stats'],
  [{ metricsPort: '9100', metricsPath: '/stats' }, 'Metrics from port 9100, path /stats'],
  [{ metricsPort: '' }, 'no metrics of the application'],
])('names the port and the path of metrics as one change: %j', (settings, change) => {
  const draft = changeSettings(service, emptyDraft, settings)
  expect(describeChanges(service, draft, profile)).toEqual([change])
})

it('makes variables only of lines that all look like them', () => {
  expect(pastedVariables('A=1\n\n# note\nexport B=x=y\r\nC=')).toEqual([
    { name: 'A', value: '1' },
    { name: 'B', value: 'x=y' },
    { name: 'C', value: '' },
  ])
  expect(pastedVariables('LOG_LEVEL')).toBeNull()
  expect(pastedVariables('A=1\nsome text')).toBeNull()
})
