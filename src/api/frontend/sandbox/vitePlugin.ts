// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { IncomingMessage } from 'node:http'
import type { Plugin } from 'vite'
import { problemHeader } from './state.ts'

const isApi = (url: string) =>
  /^\/(sandbox\/with\/[^/]*\/)?api\//.test(url) || /^\/test-keycloak(\?|$)/.test(url)

const readBody = async (request: IncomingMessage) => {
  const chunks: Buffer[] = []
  for await (const chunk of request) chunks.push(chunk as Buffer)
  return Buffer.concat(chunks).toString('utf8')
}

/**
 * Runs the console on fake data in the Vite dev server: it starts `main.tsx` of this folder, and
 * answers API requests from `server.ts`. That module is loaded per request, so an edited fixture
 * applies without a restart.
 */
export const sandbox = (): Plugin => ({
  name: 'pole-sandbox',
  apply: 'serve',
  config: () => ({
    // Found up front, so the first page does not reload when Vite meets a new dependency.
    optimizeDeps: { entries: ['index.html', 'sandbox/main.tsx'] },
    server: {
      warmup: {
        clientFiles: ['sandbox/*.tsx', 'src/main.tsx', 'src/modules/*/*View.tsx'].map(
          (path) => `./${path}`,
        ),
        ssrFiles: ['./sandbox/server.ts'],
      },
    },
  }),
  transformIndexHtml: {
    order: 'pre',
    handler(html) {
      if (!html.includes('/src/main.tsx'))
        throw new Error('index.html no longer loads /src/main.tsx, which the sandbox replaces.')
      return html.replace('/src/main.tsx', '/sandbox/main.tsx')
    },
  },
  configureServer(server) {
    server.middlewares.use(async (request, response, next) => {
      const url = request.url ?? '/'
      if (!isApi(url)) return next()
      const report = (problems: string[]) => {
        const text = problems.join('\n')
        server.config.logger.warn(`[sandbox] ${request.method} ${url}\n${text}`, {
          timestamp: true,
        })
        response.setHeader(problemHeader, encodeURIComponent(text))
      }
      try {
        const { answerRequest } = (await server.ssrLoadModule(
          '/sandbox/server.ts',
        )) as typeof import('./server')
        const { answer, problems } = await answerRequest(
          request.method ?? 'GET',
          url,
          request.headers as Record<string, string>,
          await readBody(request),
        )
        if (problems.length) report(problems)
        response.writeHead(answer.status, answer.headers)
        response.end(answer.body)
      } catch (error) {
        if (error instanceof Error) server.ssrFixStacktrace(error)
        report([error instanceof Error ? (error.stack ?? error.message) : String(error)])
        response.writeHead(500, { 'Content-Type': 'application/problem+json' })
        response.end(JSON.stringify({ status: 500, title: 'The sandbox failed to answer' }))
      }
    })
  },
})
