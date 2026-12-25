// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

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

/** A fake response as it goes over the wire. */
export interface FakeAnswer {
  status: number
  headers: Record<string, string>
  body: string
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
 * The Pole API as the console sees it in a UI test or the sandbox. The caller declares the answers
 * the console needs; any other request is a problem, and every request is recorded for assertions.
 * It knows nothing of the transport: `playwrightApi.ts` and `sandbox/` connect it to a browser.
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
    problem: {
      detail: string
      code?: string
      errors?: Record<string, string[]>
      [field: string]: unknown
    },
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

  /**
   * Requests nobody declared an answer for, and requests or fake responses that do not match the
   * server's OpenAPI document.
   */
  problems(): string[] {
    return [
      ...(this.unexpected.length
        ? [`The console sent requests without a declared answer:\n${this.unexpected.join('\n')}`]
        : []),
      ...this.violations,
    ]
  }

  /** Fails when there are `problems`. */
  verify() {
    const problems = this.problems()
    if (problems.length) throw new Error(problems.join('\n'))
  }

  /** Records a request and answers it as the latest matching registration says. */
  async answer(request: RecordedRequest): Promise<FakeAnswer> {
    this.recorded.push(request)
    const handler = this.handlers.findLast(
      (candidate) =>
        candidate.remaining > 0 &&
        candidate.method === request.method &&
        matches(candidate.path, request.path) &&
        (candidate.accepts?.(request) ?? true),
    )
    if (!handler) {
      const query = request.query.toString()
      const name = `${request.method} ${request.path}${query && `?${query}`}`
      this.unexpected.push(name)
      return {
        status: 501,
        headers: { 'Content-Type': 'application/problem+json' },
        body: JSON.stringify({ status: 501, title: `The fake API has no answer for ${name}` }),
      }
    }
    if (request.method === 'GET' && this.heldReads) {
      this.heldReads.count++
      await this.heldReads.released
    }
    handler.remaining--
    if (this.contract) this.violations.push(...this.contract.checkRequest(request))
    const response = await handler.respond(request)
    if (response.delayMs) await new Promise((done) => setTimeout(done, response.delayMs))
    const status = response.status ?? 200
    if (this.contract)
      this.violations.push(
        ...this.contract.checkResponse(request.method, request.path, status, response.body),
      )
    return {
      status,
      headers: { 'Content-Type': 'application/json', ...response.headers },
      body: response.text ?? (response.body === undefined ? '' : JSON.stringify(response.body)),
    }
  }
}

/** A request as the fake API records it, from what a browser sent. */
export const recordRequest = (
  method: string,
  url: URL,
  headers: Record<string, string>,
  text: string | null,
): RecordedRequest => ({
  method,
  // ASP.NET routes ignore a trailing slash, so `/api/v1/secrets/` is `/api/v1/secrets`.
  path: url.pathname.replace(/(.)\/$/, '$1'),
  query: url.searchParams,
  headers,
  body: text ? parse(text) : undefined,
})

const matches = (pattern: string | RegExp, path: string) =>
  typeof pattern === 'string' ? pattern === path : pattern.test(path)

function parse(text: string): unknown {
  try {
    return JSON.parse(text)
  } catch {
    return text
  }
}
