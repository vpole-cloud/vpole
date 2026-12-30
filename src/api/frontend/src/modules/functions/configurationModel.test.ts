// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { describe, expect, it } from 'vitest'
import { ApiError } from '../../api/transport'
import { changeSetting, withoutSettled } from '../../data/settingsDraft'
import {
  alwaysReady,
  changedHandler,
  changeTexts,
  newHandlerItem,
  newTrigger,
  newVariableItems,
  pastedVariables,
  problemsOf,
  readHandler,
  rulesText,
  savedSettings,
  saveRefusal,
  restoredSettings,
  settingsOf,
  showsSettingsOf,
  specOf,
  triggerText,
  variableText,
  type FunctionDraft,
  type HandlerFields,
} from './configurationModel'
import type { FunctionRelease } from './types'

const spec: FunctionRelease['spec'] = {
  image: {
    server: 'ghcr.io',
    name: 'shop/jobs',
    tag: '1.4.0',
    digest: 'sha256:1',
    reference: 'ghcr.io/shop/jobs@sha256:1',
  },
  configuration: {
    environmentVariables: { LOG_LEVEL: 'info', EMPTY: '' },
    secretReferences: { DB_PASSWORD: { secretId: 'id-1', secret: 'orders-db', key: 'password' } },
  },
  resources: {
    requests: { cpuMillis: 100, memoryMi: 128 },
    limits: { cpuMillis: 500, memoryMi: 512 },
  },
  scaling: {
    minInstances: 0,
    maxInstances: 5,
    targetConcurrencyPerInstance: 4,
    maxConcurrencyPerInstance: 8,
    scaleDownDelaySeconds: 60,
    activationTimeoutSeconds: 30,
  },
  handlers: [
    {
      name: 'orders',
      maxConcurrencyPerInstance: 8,
      trigger: {
        type: 'http',
        triggerId: 't1',
        route: 'orders/{id}',
        methods: ['POST', 'GET'],
        exposure: 'Public',
      },
    },
    {
      name: 'report',
      maxConcurrencyPerInstance: 1,
      trigger: {
        type: 'timer',
        triggerId: 't2',
        cron: '0 3 * * *',
        timeZone: 'UTC',
        scheduleVersion: 2,
        concurrencyPolicy: 'Forbid',
        misfirePolicy: 'Skip',
        retry: { maxAttempts: 3, backoffSeconds: [30, 60] },
      },
    },
  ],
  internetAccess: false,
}
const saved = savedSettings(spec)
const draftOf = (changes: Record<string, string>) =>
  Object.entries(changes).reduce<FunctionDraft>(
    (draft, [name, to]) => changeSetting(saved, draft, name, to),
    {},
  )
const handler = (name: string, change: Partial<HandlerFields>) => ({
  [`handler:${name}`]: changedHandler(
    saved[`handler:${name}`],
    saved[`handler:${name}`] ?? newHandlerItem({}, '8')[1],
    change,
  ),
})
const problems = (changes: Record<string, string>) => problemsOf(saved, draftOf(changes))
const sent = (changes: Record<string, string>) => specOf(saved, draftOf(changes), spec.image)

describe('what a save sends', () => {
  it('sends the release back without the fields that only reads have', () => {
    expect(sent({})).toEqual({
      image: { server: 'ghcr.io', name: 'shop/jobs', tag: '1.4.0' },
      configuration: {
        environmentVariables: { LOG_LEVEL: 'info', EMPTY: '' },
        secretReferences: { DB_PASSWORD: { secret: 'orders-db', key: 'password' } },
      },
      resources: spec.resources,
      scaling: spec.scaling,
      handlers: [
        {
          name: 'orders',
          maxConcurrencyPerInstance: 8,
          trigger: {
            type: 'http',
            route: 'orders/{id}',
            methods: ['GET', 'POST'],
            exposure: 'Public',
          },
        },
        {
          name: 'report',
          maxConcurrencyPerInstance: 1,
          trigger: {
            type: 'timer',
            cron: '0 3 * * *',
            concurrencyPolicy: 'Forbid',
            misfirePolicy: 'Skip',
            retry: { maxAttempts: 3, backoffSeconds: [30, 60] },
          },
        },
      ],
      internetAccess: false,
    })
    expect(problems({})).toEqual({})
  })

  it('sends every kind of change', () => {
    const [[added, addedText]] = newVariableItems({}, [{ name: ' NOTE ', value: ' two\nlines ' }])
    const [newHandler, newText] = newHandlerItem({}, '8')
    const changes = {
      image: ' registry:5000/a/b:2 ',
      maxInstances: ' 7 ',
      compute: '500/512/600/700/medium',
      internetAccess: 'yes',
      ...handler('orders', { name: 'all-orders' }),
      'handler:report': '',
      [newHandler]: changedHandler('', newText, {
        name: 'clean',
        trigger: 'timer',
        waits: '',
        attempts: '1',
      }),
      'variable:LOG_LEVEL': '',
      [added]: addedText,
      'secret:DB_PASSWORD': '',
    }
    expect(problems(changes)).toEqual({})
    const result = sent(changes)
    expect(result.image).toEqual({ server: 'registry:5000', name: 'a/b', tag: '2' })
    expect(result.scaling.maxInstances).toBe(7)
    expect(result.resources.limits).toEqual({ cpuMillis: 600, memoryMi: 700 })
    expect(result.internetAccess).toBe(true)
    expect(result.handlers.map(({ name }) => name)).toEqual(['all-orders', 'clean'])
    expect(result.handlers[1].trigger).toMatchObject({
      type: 'timer',
      retry: { maxAttempts: 1, backoffSeconds: [] },
    })
    // Only the name of a variable is trimmed.
    expect(result.configuration).toEqual({
      environmentVariables: { EMPTY: '', NOTE: ' two\nlines ' },
      secretReferences: {},
    })
  })

  it('keeps every character of a handler that is typed, also one that changes nothing yet', () => {
    const text = saved['handler:report']
    for (const change of [{ waits: '30, 60,' }, { cron: '0 3 * * * ' }, { attempts: '03' }])
      expect(readHandler(changedHandler(text, text, change))).toMatchObject(change)
    expect(changedHandler(text, text, { waits: '30, 60' })).toBe(text)
  })

  it('knows a handler that is the same again, also after a look at the other trigger', () => {
    const text = saved['handler:orders']
    const timer = changedHandler(text, text, { trigger: 'timer', cron: '1 1 * * *' })
    expect(readHandler(timer).route).toBe('orders/{id}')
    expect(changedHandler(text, timer, { trigger: 'http' })).toBe(text)
  })
})

describe('what the server would refuse', () => {
  it.each([
    ['jobs:1', true],
    ['shop/jobs:1', true],
    ['ghcr.io/shop/jobs', true],
    ['ghcr.io/shop/jobs@sha256:12', true],
    ['', true],
    ['localhost/jobs:1', false],
    ['docker.io/library/jobs:1.0-rc_1', false],
  ])('image %s', (image, refused) => {
    expect('image' in problems({ image })).toBe(refused)
  })

  it.each([
    ['name', { name: 'Orders' }],
    ['name', { name: '' }],
    ['name', { name: 'report-1'.repeat(8) }],
    ['route', { route: '/orders' }],
    ['route', { route: 'orders//x' }],
    ['route', { route: 'orders/{1}' }],
    ['route', { route: 'a'.repeat(201) }],
    ['route', { route: '' }],
    ['methods', { methods: [] }],
    ['concurrency', { concurrency: '0' }],
    ['concurrency', { concurrency: '9' }],
    ['cron', { trigger: 'timer', cron: '0 24 * * *' }],
    ['cron', { trigger: 'timer', cron: '*/61 * * * *' }],
    ['cron', { trigger: 'timer', cron: '0 0 31 2 *' }],
    ['attempts', { trigger: 'timer', attempts: '11' }],
    ['waits', { trigger: 'timer', waits: '30; 60' }],
    ['waits', { trigger: 'timer', waits: '86401' }],
  ] as const)('%s of a handler: %o', (field, change) => {
    expect(Object.keys(problems(handler('orders', change as Partial<HandlerFields>)))).toEqual([
      `handler:orders.${field}`,
    ])
  })

  it('finds two handlers with one name, or with one method on the same route', () => {
    expect(problems(handler('report', { name: 'orders' }))).toEqual({
      'handler:report.name': 'Another handler has this name.',
    })
    const other = { trigger: 'http', route: 'Orders/{number}' } as const
    expect(problems(handler('report', { ...other, methods: ['GET', 'PUT'] }))).toEqual({
      'handler:report.route': 'orders already answers GET on this route.',
    })
    expect(problems(handler('report', { ...other, methods: ['PUT'] }))).toEqual({})
  })

  it('needs a handler', () => {
    expect(problems({ 'handler:orders': '', 'handler:report': '' })).toHaveProperty('handlers')
  })

  it.each([
    [{ maxInstances: '0' }, 'maxInstances'],
    [{ minInstances: '6' }, 'maxInstances'],
    [{ minInstances: '' }, 'minInstances'],
    [{ targetConcurrency: '9' }, 'targetConcurrency'],
    [{ scaleDownDelay: '3601' }, 'scaleDownDelay'],
    [{ activationTimeout: '0' }, 'activationTimeout'],
    [{ activationTimeout: '1.5' }, 'activationTimeout'],
    // The limit of the whole function is now below the one of a handler.
    [{ maxConcurrency: '7' }, 'handler:orders.concurrency'],
  ])('number %o', (changes, setting) => {
    expect(Object.keys(problems(changes))).toEqual([setting])
  })

  it.each([
    ['1A', true],
    ['A-B', true],
    ['aspnetcore_urls', true],
    ['PoleFunctions__Name', true],
    ['LOG_LEVEL', true],
    ['db_password', true],
    ['log_level', false],
    ['_x1', false],
  ])('variable %s', (name, refused) => {
    const [[setting, text]] = newVariableItems({}, [{ name, value: '' }])
    expect(setting in problems({ [setting]: text })).toBe(refused)
  })

  it('names a variable whose secret is gone, until the variable is removed', () => {
    const configuration = {
      environmentVariables: {},
      secretReferences: { TOKEN: { secretId: 'id-2', secret: null, key: 'token' } },
    }
    const gone = savedSettings({ ...spec, configuration })
    expect(Object.keys(problemsOf(gone, {}))).toEqual(['secret:TOKEN'])
    expect(problemsOf(gone, changeSetting(gone, {}, 'secret:TOKEN', ''))).toEqual({})
  })
})

describe('the settings of another release', () => {
  it('brings back what the newest one changed, added and removed', () => {
    const newest: FunctionRelease['spec'] = {
      ...spec,
      image: { ...spec.image, tag: '1.5.0' },
      handlers: [{ ...spec.handlers[0], name: 'new-orders' }, spec.handlers[1]],
      resources: { ...spec.resources, requests: { cpuMillis: 200, memoryMi: 128 } },
    }
    const now = savedSettings(newest)
    const draft = settingsOf(now, {}, saved).reduce<FunctionDraft>(
      (changes, [name, to]) => changeSetting(now, changes, name, to),
      {},
    )
    expect(Object.keys(draft).sort()).toEqual([
      'compute',
      'handler:new-orders',
      'handler:orders',
      'image',
    ])
    const { handlers, ...others } = specOf(now, draft, newest.image)
    const { handlers: before, ...expected } = sent({})
    expect(others).toEqual(expected)
    expect(handlers).toHaveLength(2)
    expect(handlers).toEqual(expect.arrayContaining(before))
  })
})

describe('the compute profile of an older release', () => {
  const newest = savedSettings({
    ...spec,
    resources: { ...spec.resources, requests: { cpuMillis: 100, memoryMi: 300 } },
  })
  const profile = (technicalName: string, resources = spec.resources) => ({
    id: technicalName,
    technicalName,
    displayName: technicalName,
    description: '',
    architecture: 'amd64',
    extendedResources: [],
    revision: 1,
    isDefault: false,
    resources,
  })
  const restored = (
    profiles: Parameters<typeof restoredSettings>[3],
    changed: FunctionDraft = {},
    from = newest,
  ) =>
    restoredSettings(from, changed, saved, profiles).reduce<FunctionDraft>(
      (draft, [name, value]) => changeSetting(from, draft, name, value),
      changed,
    )

  it('replaces the changes that the reader made before', () => {
    const [added, addedText] = newHandlerItem({}, '8')
    const changed = Object.entries({
      maxInstances: '50',
      compute: '500/512/600/700/medium',
      [added]: addedText,
      'variable:LOG_LEVEL': '',
    }).reduce<FunctionDraft>((draft, [name, to]) => changeSetting(newest, draft, name, to), {})
    const draft = restored([profile('small')], changed)
    expect(showsSettingsOf(newest, draft, saved)).toBe(true)
    expect(Object.keys(withoutSettled(newest, draft))).toEqual(['compute'])
  })

  it('is not chosen when the newest release has the same CPU and memory', () => {
    const larger = savedSettings({ ...spec, internetAccess: !spec.internetAccess })
    const changed = changeSetting(larger, {}, 'compute', '500/512/600/700/medium')
    const draft = restored([profile('small')], changed, larger)
    expect(Object.keys(withoutSettled(larger, draft))).toEqual(['internetAccess'])
  })

  it('is the only one with the same CPU and memory', () => {
    const larger = profile('large', {
      ...spec.resources,
      limits: { cpuMillis: 4000, memoryMi: 512 },
    })
    const draft = restored([profile('small'), larger])
    expect(draft.compute?.to).toBe('100/128/500/512/small')
    expect(problemsOf(newest, draft)).toEqual({})
    expect(showsSettingsOf(newest, draft, saved)).toBe(true)
  })

  it.each([
    ['none has them', []],
    ['several have them', [profile('small'), profile('batch')]],
  ])('must be selected when %s', (_, profiles) => {
    const draft = restored(profiles)
    expect(problemsOf(newest, draft).compute).toMatch('Select a profile')
    const chosen = changeSetting(newest, draft, 'compute', '100/128/500/512/batch')
    expect(problemsOf(newest, chosen)).toEqual({})
    expect(showsSettingsOf(newest, chosen, saved)).toBe(true)
  })

  it('is no longer that release after another change', () => {
    const draft = restored([profile('small')])
    expect(showsSettingsOf(newest, {}, saved)).toBe(false)
    expect(showsSettingsOf(newest, changeSetting(newest, draft, 'maxInstances', '9'), saved)).toBe(
      false,
    )
  })
})

describe('instances that are always ready', () => {
  it.each([
    ['0', null, false],
    ['0', '5', false],
    ['0', '0', true],
    ['00', '00', true],
    ['', '', true],
    ['3', null, true],
  ])('%j after %j was typed: %s', (value, typed, always) => {
    const state = alwaysReady(value, typed)
    expect(state.always).toBe(always)
    expect('minInstances' in state.problems).toBe(always && /^0+$/.test(value))
  })
})

describe('another trigger for a new handler', () => {
  const fields = readHandler(newHandlerItem({}, '8')[1])

  it('has one run at a time as a timer, and the limit of the function for calls', () => {
    const timer = { ...fields, ...newTrigger(fields, 'timer', '8') }
    expect(timer).toMatchObject({ trigger: 'timer', concurrency: '1' })
    expect(newTrigger(timer, 'http', '8')).toEqual({ trigger: 'http', concurrency: '8' })
  })

  it('keeps a number that the reader typed', () => {
    expect(newTrigger({ ...fields, concurrency: '3' }, 'timer', '8')).toEqual({ trigger: 'timer' })
  })

  it('has one run at a time also when the limit of the function changed before', () => {
    expect(newTrigger({ ...fields, concurrency: '10' }, 'timer', '20')).toEqual({
      trigger: 'timer',
      concurrency: '1',
    })
  })
})

describe('words', () => {
  const texts = (changes: Record<string, string>) =>
    changeTexts(saved, draftOf(changes), (text) => text)

  it('names the changes without values of variables', () => {
    const [[added, addedText]] = newVariableItems({}, [{ name: 'KEY', value: 'private' }])
    expect(
      texts({
        [added]: addedText,
        'variable:LOG_LEVEL': variableText({ name: 'LEVEL', value: 'private' }),
        'variable:EMPTY': variableText({ name: 'EMPTY', value: 'private' }),
        'secret:DB_PASSWORD': '',
        internetAccess: 'yes',
        maxInstances: '6',
        ...handler('orders', { route: 'x' }),
        'handler:report': '',
        image: 'ghcr.io/shop/jobs:1.5.0',
      }),
    ).toEqual([
      'Image from 1.4.0 to 1.5.0',
      'handler orders',
      'handler report removed',
      'Max instances from 5 to 6',
      'Internet access on',
      'variable EMPTY',
      'variable LOG_LEVEL renamed to LEVEL',
      'new variable KEY',
      'variable DB_PASSWORD removed',
    ])
    expect(texts({ image: 'ghcr.io/other/jobs:1.4.0' })).toEqual([
      'Container image from ghcr.io/shop/jobs:1.4.0 to ghcr.io/other/jobs:1.4.0',
    ])
  })

  it('says what starts a handler and by which rules', () => {
    const [orders, report] = ['orders', 'report'].map((name) =>
      readHandler(saved[`handler:${name}`]),
    )
    expect(triggerText(orders)).toBe('HTTP, GET, POST orders/{id}, public')
    expect(triggerText(report)).toBe('Timer, 0 3 * * *, every day at 03:00 UTC')
    expect(triggerText({ ...report, cron: '0 6 * * 1-5' })).toContain('Monday to Friday')
    expect(rulesText(report)).toBe(
      'Skips a run while the previous one is still going. Skips missed runs. 3 attempts, with 30, 60 s between them. At most 1 at the same time in one instance.',
    )
  })

  it('takes pasted lines only when every one is a variable', () => {
    expect(pastedVariables('# note\nexport A=1\n\nB=x=y')).toEqual([
      { name: 'A', value: '1' },
      { name: 'B', value: 'x=y' },
    ])
    expect(pastedVariables('A=1\nplain')).toBeUndefined()
    expect(pastedVariables('')).toBeUndefined()
  })

  it('gives two new variables different settings', () => {
    const blank = { name: '', value: '' }
    const [[first, text], [second]] = newVariableItems({}, [blank, blank])
    expect(second).not.toBe(first)
    expect(newVariableItems(draftOf({ [first]: text }), [blank])[0][0]).toBe(second)
  })
})

describe('why a save was refused', () => {
  const refusal = (status: number, code: string) =>
    saveRefusal(new ApiError('The words of the server.', status, {}, code))
  it('explains the known codes and keeps the words of the server for others', () => {
    expect(refusal(412, 'function-apps.version-changed')).toContain('Somebody else changed')
    expect(refusal(409, 'function-apps.pending-revision.exists')).toContain('Another release')
    expect(refusal(404, 'secrets.not-found')).toContain('A secret of one of the variables')
    expect(refusal(409, 'function-apps.git-owned')).toBe('The words of the server.')
    expect(saveRefusal(null)).toBeUndefined()
  })
  it('mentions no changes when the same settings were sent again', () => {
    for (const [status, code] of [
      [412, 'function-apps.version-changed'],
      [409, 'function-apps.pending-revision.exists'],
      [504, ''],
    ] as const) {
      const text = saveRefusal(new ApiError('', status, {}, code), true)
      expect(text).toContain('new release')
      expect(text).not.toContain('Your changes')
    }
  })
  it('does not claim that nothing was saved when the answer got lost', () => {
    for (const error of [refusal(502, ''), refusal(504, ''), saveRefusal(new TypeError('x'))])
      expect(error).toContain('may be saved already')
  })
})
