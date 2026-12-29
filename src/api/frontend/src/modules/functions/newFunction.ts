// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { validationMessage } from '../../api'
import { ApiError } from '../../api/transport'
import { quotaRefusal } from '../../data/quotaRefusal'
import { isResourceName, resourceNameRule } from '../../data/resourceName'
import { changeSetting, withoutSettled } from '../../data/settingsDraft'
import {
  handlerItems,
  newHandlerItem,
  problemsOf,
  readHandler,
  scheduleWords,
  type FunctionDraft,
  type FunctionSettings,
} from './configurationModel'
import { cronText } from './cronText'

/** What a new function has until the reader changes it. The compute profile comes from the choices of the tenant. */
export const newSettings: FunctionSettings = {
  image: '',
  minInstances: '0',
  maxInstances: '5',
  compute: '',
  internetAccess: '',
  // A little lower than the limit, so the next instance starts before the calls have to wait for it.
  targetConcurrency: '8',
  maxConcurrency: '10',
  scaleDownDelay: '60',
  activationTimeout: '60',
}

const change = (draft: FunctionDraft, setting: string, to: string) =>
  withoutSettled(newSettings, changeSetting(newSettings, draft, setting, to))
export { change as changeNewFunction }

/** The form starts with one empty handler, because a function needs one. */
export const [firstHandler, firstHandlerText] = newHandlerItem({}, newSettings.maxConcurrency)
export const firstDraft = change({}, firstHandler, firstHandlerText)
/** Whether the form has something to lose. A change that was taken back is none. */
export const isChanged = (draft: FunctionDraft) =>
  Object.keys(draft).length !== Object.keys(firstDraft).length ||
  Object.entries(firstDraft).some(([setting, edit]) => draft[setting]?.to !== edit!.to)

/** The server's `FunctionRoute`: a DNS label that is not a path of vPole itself. */
export const longestRoute = 63
const reservedRoutes = ['api', 'functions', 'health', 'internal']
export function routeProblem(route: string) {
  if (!route) return 'Give the function a route.'
  if (reservedRoutes.includes(route)) return 'vPole uses this route itself. Use another one.'
  return route.length >= 3 &&
    route.length <= longestRoute &&
    /^[a-z][a-z0-9-]*[a-z0-9]$/.test(route)
    ? ''
    : `Use 3 to ${longestRoute} lowercase letters, digits or hyphens. Start with a letter and end with a letter or digit.`
}
export const nameProblem = (name: string) =>
  !name ? 'Give the function a name.' : isResourceName(name) ? '' : resourceNameRule

export const newFunctionProblems = (draft: FunctionDraft) => ({
  ...(!draft.image && { image: 'Give the function an image.' }),
  ...problemsOf(newSettings, draft),
})

/** The refusals that belong to the name or to the route. */
export function identityRefusal(error: unknown, field: 'Name' | 'FunctionRoute') {
  const code = error instanceof ApiError ? error.code : undefined
  if (field === 'Name' && code === 'function-apps.name-already-exists')
    return 'Another function of this tenant has this name.'
  if (field === 'FunctionRoute' && code === 'function-apps.route-already-exists')
    return 'Another function of this vPole installation has this route. Use another one.'
  return validationMessage(error, field)
}

/** Why the server did not create the function. */
export function creationRefusal(error: unknown) {
  if (!(error instanceof Error)) return undefined
  // A gateway in front of vPole can also lose the answer after the request arrived.
  if (!(error instanceof ApiError) || [502, 504].includes(error.status))
    return 'vPole did not answer, so the function may exist already. Look at the list of functions before you create it again.'
  return (
    identityRefusal(error, 'Name') ||
    identityRefusal(error, 'FunctionRoute') ||
    quotaRefusal(error, ['FunctionAppCount', 'WorkloadInstances', 'CpuMillis', 'MemoryMi']) ||
    error.message
  )
}

/** How long an idle instance stays, as a part of a sentence. */
export function pauseText(seconds: string) {
  const number = Number(seconds)
  if (!seconds.trim() || !Number.isInteger(number) || number < 0) return ''
  if (!number) return 'scales down at once'
  const [amount, unit] = number % 60 ? [number, 'second'] : [number / 60, 'minute']
  return `scales down after ${amount} ${unit}${amount === 1 ? '' : 's'}`
}

const scheduleSummary = (cron: string) => {
  if (!cron) return 'no schedule yet'
  return cronText(cron) ? scheduleWords(cron).replace(/^Every/, 'every') : `${cron} UTC`
}

const exposureSummary = (open: number, internal: number) => {
  if (open && internal) return `${open} public, ${internal} internal`
  return `${open + internal > 1 ? 'all ' : ''}${open ? 'public' : 'internal'}`
}

/** What starts the function, for the summary beside the form. */
export function handlersSummary(draft: FunctionDraft): { title: string; text: string }[] {
  const handlers = handlerItems(newSettings, draft).map(({ text }) => readHandler(text))
  const count = (number: number, kind: string) =>
    `${number} ${kind} handler${number === 1 ? '' : 's'}`
  const http = handlers.filter(({ trigger }) => trigger === 'http')
  const timers = handlers.filter(({ trigger }) => trigger === 'timer')
  const open = http.filter(({ exposure }) => exposure === 'Public').length
  if (!handlers.length) return [{ title: 'No handlers yet', text: 'at least one is needed' }]
  return [
    ...(http.length
      ? [
          {
            title: count(http.length, 'HTTP'),
            text: exposureSummary(open, http.length - open),
          },
        ]
      : []),
    ...(timers.length
      ? [
          {
            title: count(timers.length, 'timer'),
            text: timers.map(({ cron }) => scheduleSummary(cron.trim())).join(', '),
          },
        ]
      : []),
  ]
}
