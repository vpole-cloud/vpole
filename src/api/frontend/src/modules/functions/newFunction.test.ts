// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { describe, expect, it } from 'vitest'
import { ApiError } from '../../api/transport'
import { changedHandler, specOf, type HandlerFields } from './configurationModel'
import {
  changeNewFunction,
  creationRefusal,
  firstDraft,
  firstHandler,
  firstHandlerText,
  handlersSummary,
  identityRefusal,
  nameProblem,
  newFunctionProblems,
  newSettings,
  pauseText,
  routeProblem,
} from './newFunction'

const handler = (fields: Partial<HandlerFields>) => changedHandler('', firstHandlerText, fields)
const draftOf = (changes: Record<string, string>) =>
  Object.entries(changes).reduce(
    (draft, [setting, to]) => changeNewFunction(draft, setting, to),
    firstDraft,
  )
const image = 'ghcr.io/shop/jobs:1.0.0'
const report = handler({ name: 'report', trigger: 'timer' })

describe('a new function', () => {
  it('starts with one empty handler and says what is missing', () => {
    expect(newFunctionProblems(firstDraft)).toEqual({
      image: 'Give the function an image.',
      [`${firstHandler}.name`]: expect.any(String),
      [`${firstHandler}.route`]: expect.any(String),
    })
    expect(newFunctionProblems(draftOf({ image, [firstHandler]: '' }))).toEqual({
      handlers: 'A function needs at least one handler.',
    })
  })

  it('needs only an image and one handler besides the defaults', () => {
    const draft = draftOf({ image, [firstHandler]: report })
    expect(newFunctionProblems(draft)).toEqual({})
    expect(specOf({ ...newSettings, compute: '100/128/500/512/small' }, draft)).toEqual({
      image: { server: 'ghcr.io', name: 'shop/jobs', tag: '1.0.0' },
      configuration: { environmentVariables: {}, secretReferences: {} },
      resources: {
        requests: { cpuMillis: 100, memoryMi: 128 },
        limits: { cpuMillis: 500, memoryMi: 512 },
      },
      scaling: {
        minInstances: 0,
        maxInstances: 5,
        targetConcurrencyPerInstance: 8,
        maxConcurrencyPerInstance: 10,
        scaleDownDelaySeconds: 60,
        activationTimeoutSeconds: 60,
      },
      handlers: [
        {
          name: 'report',
          maxConcurrencyPerInstance: 10,
          trigger: {
            type: 'timer',
            cron: '0 3 * * *',
            concurrencyPolicy: 'Forbid',
            misfirePolicy: 'FireOnce',
            retry: { maxAttempts: 3, backoffSeconds: [30, 60] },
          },
        },
      ],
      internetAccess: false,
    })
  })

  it.each(['docker', 'shop/jobs:1.0.0', 'ghcr.io/shop/jobs'])('refuses the image %s', (text) => {
    expect(newFunctionProblems(draftOf({ image: text })).image).toMatch('Use the registry')
  })
})

describe('the name and the route', () => {
  it.each(['jobs', 'a', 'shop-jobs-2', 'a'.repeat(30)])('takes the name %s', (name) =>
    expect(nameProblem(name)).toBe(''),
  )
  it.each(['', 'Jobs', '2jobs', 'jobs-', 'a'.repeat(31)])('refuses the name "%s"', (name) =>
    expect(nameProblem(name)).not.toBe(''),
  )
  it.each(['shop', 'abc', 'a'.repeat(63), 'my-api'])('takes the route %s', (route) =>
    expect(routeProblem(route)).toBe(''),
  )
  it.each(['', 'ab', 'Shop', 'shop/jobs', 'shop-', 'a'.repeat(64), 'api', 'health'])(
    'refuses the route "%s"',
    (route) => expect(routeProblem(route)).not.toBe(''),
  )
})

describe('what is said about it', () => {
  it('counts the handlers by what starts them', () => {
    const http = (exposure: 'Public' | 'Internal') => handler({ exposure })
    expect(
      handlersSummary(
        draftOf({
          'handler:+2': http('Internal'),
          'handler:+3': report,
          'handler:+4': handler({ trigger: 'timer', cron: '0 * * * *' }),
          'handler:+5': handler({ trigger: 'timer', cron: '' }),
          'handler:+6': handler({ trigger: 'timer', cron: '5 4 * 2 1' }),
        }),
      ),
    ).toEqual([
      { title: '2 HTTP handlers', text: '1 public, 1 internal' },
      {
        title: '4 timer handlers',
        text: 'every day at 03:00 UTC, every hour, no schedule yet, 5 4 * 2 1 UTC',
      },
    ])
    expect(handlersSummary(firstDraft)).toEqual([{ title: '1 HTTP handler', text: 'public' }])
    expect(
      handlersSummary(
        draftOf({ [firstHandler]: http('Internal'), 'handler:+2': http('Internal') }),
      ),
    ).toEqual([{ title: '2 HTTP handlers', text: 'all internal' }])
    expect(handlersSummary(draftOf({ [firstHandler]: '' }))).toEqual([
      { title: 'No handlers yet', text: 'at least one is needed' },
    ])
  })

  it.each([
    ['60', 'scales down after 1 minute'],
    ['90', 'scales down after 90 seconds'],
    ['1', 'scales down after 1 second'],
    ['0', 'scales down at once'],
    ['soon', ''],
  ])('says how long an idle instance stays: %s', (seconds, text) =>
    expect(pauseText(seconds)).toBe(text),
  )
})

describe('why it was refused', () => {
  const taken = (code: string) => new ApiError('Refused', 409, {}, code)

  it('names the field that is taken', () => {
    const name = taken('function-apps.name-already-exists')
    expect(identityRefusal(name, 'Name')).toMatch('this tenant')
    expect(identityRefusal(name, 'FunctionRoute')).toBeFalsy()
    const route = taken('function-apps.route-already-exists')
    expect(identityRefusal(route, 'FunctionRoute')).toMatch('this vPole installation')
    expect(creationRefusal(route)).toBe(identityRefusal(route, 'FunctionRoute'))
  })

  it('does not say that nothing happened when the answer was lost', () => {
    for (const lost of [new TypeError('Failed to fetch'), new ApiError('Bad gateway', 502)])
      expect(creationRefusal(lost)).toMatch('may exist already')
    expect(creationRefusal(new ApiError('Not allowed', 403))).toBe('Not allowed')
  })
})
