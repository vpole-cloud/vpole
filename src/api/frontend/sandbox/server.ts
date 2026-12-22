// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { recordRequest, type FakeAnswer } from '../ui-tests/support/fakePoleApi'
import { OpenApiContract } from '../ui-tests/support/openApiContract'
import { answerDelay, scenario } from './scenario'
import { parseState, stateFromCookies } from './state'

const contract = new OpenApiContract()

/** Answers one HTTP request of the console, with what is wrong with the request or its answer. */
export const answerRequest = async (
  method: string,
  url: string,
  headers: Record<string, string>,
  body: string,
): Promise<{ answer: FakeAnswer; problems: string[] }> => {
  // The component page puts a state into the API base path; every other request takes the cookie's.
  const override = /^\/sandbox\/with\/([^/]*)(\/.*)$/.exec(url)
  const state = override
    ? parseState(decodeURIComponent(override[1]))
    : stateFromCookies(headers.cookie ?? '')
  const request = recordRequest(
    method,
    new URL(override ? override[2] : url, 'http://sandbox.invalid'),
    headers,
    body,
  )
  const api = scenario(state, request, contract)
  const answer = await api.answer(request)
  const delay = answerDelay(state)
  if (delay) await new Promise((done) => setTimeout(done, delay))
  return { answer, problems: api.problems() }
}
