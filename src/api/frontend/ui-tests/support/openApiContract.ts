// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { readFileSync } from 'node:fs'
import { Ajv2020, type ValidateFunction } from 'ajv/dist/2020.js'
import addFormats from 'ajv-formats'

const methods = ['get', 'post', 'put', 'patch', 'delete'] as const

type JsonObject = Record<string, unknown>

interface Parameter {
  name: string
  in: 'query' | 'header' | 'path' | 'cookie'
  required?: boolean
  schema?: unknown
}

export interface ContractRequest {
  method: string
  path: string
  query?: URLSearchParams
  headers?: Record<string, string>
  body?: unknown
}

interface Operation {
  template: string
  method: string
  pattern: RegExp
  /** JSON pointer of the operation inside the document. */
  pointer: string
  operation: JsonObject
}

const escapePointer = (segment: string) => segment.replaceAll('~', '~0').replaceAll('/', '~1')

/**
 * The server's committed OpenAPI document (`ui-tests/openapi.json`, kept current by
 * `scripts/openapi_snapshot.py`). The fake API checks every exchange against it: the console may only
 * call operations the server has, send bodies the server accepts, and receive bodies the server could
 * produce. Object schemas are closed, so a fake field the server never sends, or a field the console
 * sends that the server ignores, fails too.
 */
export class OpenApiContract {
  private readonly ajv = new Ajv2020({ strict: false, allErrors: true })
  private readonly operations: Operation[]
  private readonly validators = new Map<string, ValidateFunction>()

  constructor(path = new URL('../openapi.json', import.meta.url)) {
    const document = closeObjects(JSON.parse(readFileSync(path, 'utf8'))) as JsonObject
    addFormats(this.ajv)
    for (const format of ['int32', 'int64', 'float', 'double']) this.ajv.addFormat(format, true)
    this.ajv.addSchema({ ...document, $id: 'openapi' })
    const paths = (document.paths ?? {}) as Record<string, JsonObject>
    this.operations = Object.entries(paths)
      .flatMap(([template, item]) =>
        methods
          .filter((method) => item[method])
          .map((method) => ({
            template,
            method: method.toUpperCase(),
            pattern: new RegExp(
              `^${template.replace(/[.*+?^$()|[\]\\]/g, '\\$&').replace(/\{[^}]+\}/g, '[^/]+')}$`,
            ),
            pointer: `/paths/${escapePointer(template)}/${method}`,
            operation: item[method] as JsonObject,
          })),
      )
      // A literal segment wins over a template one, as in the server's routing.
      .sort((a, b) => a.template.split('{').length - b.template.split('{').length)
  }

  operation(method: string, path: string): Operation | undefined {
    return this.operations.find(
      (candidate) => candidate.method === method && candidate.pattern.test(path),
    )
  }

  /**
   * Problems with a request the console sent: an operation the server lacks, a missing required
   * header such as `X-Pole-Tenant-ID` or query parameter, a query parameter the server does not read
   * or whose value it would reject, or a missing or unacceptable body.
   */
  checkRequest(request: ContractRequest): string[] {
    const { method, path } = request
    const operation = this.operation(method, path)
    if (!operation)
      return [`${method} ${path} is not an operation of the server's OpenAPI document`]
    const subject = `request to ${method} ${operation.template}`
    const parameters = ((operation.operation.parameters ?? []) as Parameter[]).map(
      (parameter, index) => ({ ...parameter, pointer: `${operation.pointer}/parameters/${index}` }),
    )
    const headers = new Map(
      Object.entries(request.headers ?? {}).map(([name, value]) => [name.toLowerCase(), value]),
    )
    const problems = parameters
      .filter((parameter) => parameter.in === 'header' && parameter.required)
      .filter((parameter) => !headers.get(parameter.name.toLowerCase()))
      .map((parameter) => `The ${subject} lacks the required header ${parameter.name}`)
    const query = request.query ?? new URLSearchParams()
    const sent = new Set([...query.keys()].map((name) => name.toLowerCase()))
    problems.push(
      ...parameters
        .filter((parameter) => parameter.in === 'query' && parameter.required)
        .filter((parameter) => !sent.has(parameter.name.toLowerCase()))
        .map((parameter) => `The ${subject} lacks the required query parameter ${parameter.name}`),
    )
    for (const name of new Set(query.keys())) {
      // ASP.NET Core binds query parameters case-insensitively.
      const parameter = parameters.find(
        (candidate) =>
          candidate.in === 'query' && candidate.name.toLowerCase() === name.toLowerCase(),
      )
      if (!parameter) {
        problems.push(
          `The ${subject} sends the query parameter '${name}', which the server ignores`,
        )
        continue
      }
      const schemaType = (parameter.schema as JsonObject | undefined)?.type
      const types = Array.isArray(schemaType) ? schemaType : [schemaType]
      // Query values are text; the server binds `true`/`false` to booleans.
      const values = query
        .getAll(name)
        .map((value) =>
          types.includes('boolean') && !types.includes('string') && /^(true|false)$/i.test(value)
            ? value.toLowerCase() === 'true'
            : value,
        )
      // A scalar parameter sent twice is not bound, so every value must be acceptable.
      for (const value of types.includes('array') ? [values] : values)
        problems.push(
          ...this.check(
            `${parameter.pointer}/schema`,
            value,
            `query parameter '${name}' of the ${subject}`,
          ),
        )
    }
    const requestBody = operation.operation.requestBody as JsonObject | undefined
    if (request.body === undefined)
      return requestBody?.required
        ? [...problems, `The ${subject} lacks its required body`]
        : problems
    const content = requestBody?.content as JsonObject | undefined
    if (!content?.['application/json']) return [...problems, `The ${subject} takes no JSON body`]
    return [
      ...problems,
      ...this.check(
        `${operation.pointer}/requestBody/content/application~1json/schema`,
        request.body,
        subject,
      ),
    ]
  }

  /**
   * Problems with a fake response. Error responses the server does not describe, such as most
   * problem details, are not checked.
   */
  checkResponse(method: string, path: string, status: number, body: unknown): string[] {
    const operation = this.operation(method, path)
    if (!operation) return []
    const responses = (operation.operation.responses ?? {}) as Record<string, JsonObject>
    const code = responses[String(status)] ? String(status) : responses.default ? 'default' : null
    if (code === null)
      return status >= 400
        ? []
        : [`${method} ${operation.template} does not declare a ${status} response`]
    const content = (responses[code].content ?? {}) as JsonObject
    if (body !== undefined && status < 400 && Object.keys(content).length === 0)
      return [`The ${status} response of ${method} ${operation.template} has no body`]
    const mediaType = ['application/json', 'application/problem+json'].find((type) => content[type])
    if (!mediaType || body === undefined) return []
    return this.check(
      `${operation.pointer}/responses/${code}/content/${escapePointer(mediaType)}/schema`,
      body,
      `${status} response of ${method} ${operation.template}`,
    )
  }

  private check(pointer: string, value: unknown, subject: string): string[] {
    let validate = this.validators.get(pointer)
    if (!validate) {
      validate = this.ajv.compile({ $ref: `openapi#${pointer}` })
      this.validators.set(pointer, validate)
    }
    if (validate(value)) return []
    return (validate.errors ?? []).map(
      (error) =>
        `The ${subject} does not match the server: ${error.instancePath || '(body)'} ${error.message}` +
        (error.keyword === 'additionalProperties'
          ? ` '${String((error.params as { additionalProperty?: unknown }).additionalProperty)}'`
          : ''),
    )
  }
}

/**
 * Objects that list properties and say nothing about others accept no others, like the server's DTOs.
 * Problem details stay open: the server adds members such as `code`, which its document does not list.
 */
function closeObjects(value: unknown): unknown {
  if (Array.isArray(value)) return value.map(closeObjects)
  if (!value || typeof value !== 'object') return value
  const result = Object.fromEntries(
    Object.entries(value).map(([key, child]) => [
      key,
      key === 'ProblemDetails' ? child : closeObjects(child),
    ]),
  ) as JsonObject
  const types = Array.isArray(result.type) ? result.type : [result.type]
  if (
    types.includes('object') &&
    result.properties &&
    typeof result.properties === 'object' &&
    !('additionalProperties' in result)
  )
    result.additionalProperties = false
  // ASP.NET wraps a nullable reference as `oneOf: [{ type: null }, { $ref }]`, and a nullable enum
  // also lists null among its values, so null would match both branches and fail `oneOf`. The
  // wrapper means "null or the schema".
  if (
    Array.isArray(result.oneOf) &&
    result.oneOf.some((branch) => (branch as JsonObject | null)?.type === 'null')
  ) {
    result.anyOf = result.oneOf
    delete result.oneOf
  }
  return result
}
