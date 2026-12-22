// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { Page, Route } from '@playwright/test'
import type { OpenApiContract } from './openApiContract'

export type HttpMethod = 'GET' | 'POST' | 'PUT' | 'PATCH' | 'DELETE'

export interface RecordedRequest {
  method: string
  path: string
  query: URLSearchParams
  headers: Record<string, string>
  body?: unknown
}

export interface FakeResponse {
  status?: number
  body?: unknown
  /** A body sent as is instead of JSON, such as an NDJSON log stream. */
  text?: string
  headers?: Record<string, string>
  /** Holds the response, for example to observe a loading state. */
  delayMs?: number
}

type Responder = (request: RecordedRequest) => FakeResponse | Promise<FakeResponse>

interface Handler {
  method: HttpMethod
  path: string | RegExp
  respond: Responder
  accepts?: (request: RecordedRequest) => boolean
  remaining: number
}

/**
 * The Pole API as the console sees it in a UI test. A test declares the answers it expects the
 * console to need; any other request fails the test, and every request is recorded for assertions.
 */
export class FakePoleApi {
  private readonly handlers: Handler[] = []
  private readonly recorded: RecordedRequest[] = []
  private readonly unexpected: string[] = []
  private readonly violations: string[] = []
  private readonly contract?: OpenApiContract
  private heldReads?: { count: number; released: Promise<void> }

  /** @param contract checks every request and fake response against the server's OpenAPI document. */
  constructor(contract?: OpenApiContract) {
    this.contract = contract
  }

  /** The requests received so far, in arrival order. */
  get requests(): readonly RecordedRequest[] {
    return this.recorded
  }

  /**
   * Answers matching requests. The latest matching registration wins, so a test can replace a
   * default answer; `times` limits how many requests it answers.
   */
  on(
    method: HttpMethod,
    path: string | RegExp,
    respond: Responder,
    times = Number.POSITIVE_INFINITY,
  ) {
    this.handlers.push({ method, path, respond, remaining: times })
    return this
  }

  /** Like `on`, for the requests `accepts` picks, such as one resource ID in the query. */
  onlyFor(
    method: HttpMethod,
    path: string | RegExp,
    accepts: (request: RecordedRequest) => boolean,
    respond: Responder,
  ) {
    this.handlers.push({ method, path, respond, accepts, remaining: Number.POSITIVE_INFINITY })
    return this
  }

  /** Answers matching requests with a JSON body. */
  json(method: HttpMethod, path: string | RegExp, body: unknown, status = 200) {
    return this.on(method, path, () => ({ status, body }))
  }

  /** Answers matching requests with an RFC 7807 problem, as the API reports expected failures. */
  problem(
    method: HttpMethod,
    path: string | RegExp,
    status: number,
    problem: { detail: string; code?: string; errors?: Record<string, string[]> },
    times?: number,
  ) {
    return this.on(
      method,
      path,
      () => ({
        status,
        headers: { 'Content-Type': 'application/problem+json' },
        body: { status, title: problem.detail, ...problem },
      }),
      times,
    )
  }

  /**
   * Holds the answers to GET requests, so the console stays in the middle of a refresh. Returns the
   * number of held requests and a function that answers them and stops holding.
   */
  holdReads() {
    let release = () => {}
    this.heldReads = { count: 0, released: new Promise<void>((resolve) => (release = resolve)) }
    const held = this.heldReads
    return {
      count: () => held.count,
      release: () => {
        this.heldReads = undefined
        release()
      },
    }
  }

  /** The recorded requests to a method and path. */
  requestsTo(method: HttpMethod, path: string | RegExp): RecordedRequest[] {
    return this.recorded.filter(
      (request) => request.method === method && matches(path, request.path),
    )
  }

  async attach(page: Page) {
    await page.route(
      (url) => url.pathname.startsWith('/api/'),
      (route) => this.handle(route),
    )
  }

  /**
   * Fails when the console sent a request the test did not expect, or when a request or fake
   * response does not match the server's OpenAPI document.
   */
  verify() {
    const problems = [
      ...(this.unexpected.length
        ? [`The console sent requests this test did not expect:\n${this.unexpected.join('\n')}`]
        : []),
      ...this.violations,
    ]
    if (problems.length) throw new Error(problems.join('\n'))
  }

  private async handle(route: Route) {
    const request = route.request()
    const url = new URL(request.url())
    const text = request.postData()
    const recorded: RecordedRequest = {
      method: request.method(),
      // ASP.NET routes ignore a trailing slash, so `/api/v1/secrets/` is `/api/v1/secrets`.
      path: url.pathname.replace(/(.)\/$/, '$1'),
      query: url.searchParams,
      headers: await request.allHeaders(),
      body: text ? parse(text) : undefined,
    }
    this.recorded.push(recorded)
    const handler = this.handlers.findLast(
      (candidate) =>
        candidate.remaining > 0 &&
        candidate.method === recorded.method &&
        matches(candidate.path, recorded.path) &&
        (candidate.accepts?.(recorded) ?? true),
    )
    if (!handler) {
      this.unexpected.push(`${recorded.method} ${recorded.path}${url.search}`)
      await route.fulfill({
        status: 501,
        contentType: 'application/problem+json',
        body: JSON.stringify({ status: 501, title: 'Unexpected request in a UI test' }),
      })
      return
    }
    if (recorded.method === 'GET' && this.heldReads) {
      this.heldReads.count++
      await this.heldReads.released
    }
    handler.remaining--
    if (this.contract) this.violations.push(...this.contract.checkRequest(recorded))
    const response = await handler.respond(recorded)
    if (response.delayMs) await new Promise((done) => setTimeout(done, response.delayMs))
    const status = response.status ?? 200
    if (this.contract)
      this.violations.push(
        ...this.contract.checkResponse(recorded.method, recorded.path, status, response.body),
      )
    await route.fulfill({
      status,
      headers: { 'Content-Type': 'application/json', ...response.headers },
      body: response.text ?? (response.body === undefined ? '' : JSON.stringify(response.body)),
    })
  }
}

const matches = (pattern: string | RegExp, path: string) =>
  typeof pattern === 'string' ? pattern === path : pattern.test(path)

function parse(text: string): unknown {
  try {
    return JSON.parse(text)
  } catch {
    return text
  }
}
