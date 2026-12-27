// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { Page } from '@playwright/test'

interface Stream {
  url: string
  closed: boolean
  write: (frame: { kind: string; text?: string; reason?: string }) => void
}
type LogWindow = Window & { logStreams: Stream[] }

/**
 * Log streams that stay open. A fake answer of the API is always complete, so the page gets these from
 * the browser itself. Call it before the page opens.
 */
export async function openLogStreams(page: Page) {
  await page.addInitScript(() => {
    const streams: Stream[] = []
    Object.assign(window, { logStreams: streams })
    const real = window.fetch
    window.fetch = (input, init) => {
      const url = input instanceof Request ? input.url : String(input)
      if (!url.includes('/runtime-logs?')) return real(input, init)
      let bytes = 0
      const body = new ReadableStream<Uint8Array>({
        start(controller) {
          const stream: Stream = {
            url,
            closed: false,
            write({ kind, text = null, reason = null }: { [key: string]: string | null }) {
              bytes += text?.length ?? 0
              const frame = { kind, text, reason, outputBytes: bytes }
              controller.enqueue(new TextEncoder().encode(`${JSON.stringify(frame)}\n`))
            },
          }
          streams.push(stream)
          stream.write({ kind: 'Opened' })
        },
        cancel() {
          streams.at(-1)!.closed = true
        },
      })
      return Promise.resolve(
        new Response(body, { headers: { 'Content-Type': 'application/x-ndjson' } }),
      )
    }
  })
  const toNewest = async (frame: Parameters<Stream['write']>[0]) => {
    await page.waitForFunction(() => (window as unknown as LogWindow).logStreams.length > 0)
    await page.evaluate(
      (value) => (window as unknown as LogWindow).logStreams.at(-1)!.write(value),
      frame,
    )
  }
  return {
    write: (text: string) => toNewest({ kind: 'Output', text }),
    end: (reason: string) => toNewest({ kind: 'Ended', reason }),
    streams: () =>
      page.evaluate(() =>
        (window as unknown as LogWindow).logStreams.map(({ url, closed }) => ({ url, closed })),
      ),
  }
}

/** Lines with the time that Kubernetes puts before them, one per second. */
export const logLines = (texts: readonly string[], firstSecond = 0) =>
  texts
    .map((text, index) => {
      const time = new Date(Date.UTC(2026, 11, 26, 20, 41, firstSecond + index)).toISOString()
      return `${time.replace('Z', '000000Z')} ${text}\n`
    })
    .join('')
