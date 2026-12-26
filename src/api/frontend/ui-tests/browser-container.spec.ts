// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// These tests start their own browser containers and never use the one that serves the other tests.
import { execFileSync } from 'node:child_process'
import { randomBytes } from 'node:crypto'
import { once } from 'node:events'
import { writeFileSync } from 'node:fs'
import { createServer, type AddressInfo, type Socket } from 'node:net'
import { chromium, expect, test as base } from '@playwright/test'
import { containerCli, startBrowserContainer, tryConnection } from './support/browserContainer'

interface TestRuntime {
  /** A container CLI like the real one, except for what the test changes. */
  cli(changes: { serverOption?: string; log?: 'lost' }): string
  /** The containers this test started that still exist, running or not. */
  containers(): string[]
}

const test = base.extend<{ runtime: TestRuntime }>({
  runtime: async ({}, use, testInfo) => {
    const real = containerCli()
    const label = `test.vpole.cloud/ui-test-case=${randomBytes(6).toString('hex')}`
    const containers = () =>
      execFileSync(real, ['ps', '--all', '--quiet', '--filter', `label=${label}`], {
        encoding: 'utf8',
      })
        .split('\n')
        .filter(Boolean)
    await use({
      containers,
      cli: ({ serverOption = '', log }) => {
        const path = testInfo.outputPath('container-cli')
        const script = [
          '#!/bin/sh',
          `if [ "$1" = run ]; then shift; exec '${real}' run --label '${label}' "$@" ${serverOption}; fi`,
          ...(log === 'lost' ? ['if [ "$1" = logs ]; then exit 0; fi'] : []),
          `exec '${real}' "$@"`,
        ]
        writeFileSync(path, `${script.join('\n')}\n`, { mode: 0o755 })
        return path
      },
    })
    // A test that ran out of time has not stopped its container.
    for (const id of containers()) execFileSync(real, ['rm', '--force', id], { stdio: 'ignore' })
  },
})

// One after the other, so that this file adds one container at a time.
test.describe.configure({ mode: 'default', timeout: 60_000 })

test('a server whose log is lost is recognized', async ({ runtime }) => {
  const container = await startBrowserContainer(runtime.cli({ log: 'lost' }))
  const browser = await chromium.connect(container.wsEndpoint)
  await browser.close()

  await container.stop()
  expect(runtime.containers()).toEqual([])
})

test('a server that exits early is reported with its log', async ({ runtime }) => {
  const start = startBrowserContainer(runtime.cli({ serverOption: '--not-an-option' }))

  await expect(start).rejects.toThrow(/browser container exited[^]*--not-an-option/)
  expect(runtime.containers()).toEqual([])
})

test('an open port without a Playwright server is not ready, and its connection is closed', async () => {
  const connections: Socket[] = []
  // As a runtime's port proxy can do: it accepts the connection before anything behind it answers.
  const silent = createServer((socket) => connections.push(socket.resume()))
  await once(silent.listen(0, '127.0.0.1'), 'listening')
  const { port } = silent.address() as AddressInfo

  await expect(tryConnection(`ws://127.0.0.1:${port}/`, 1_000)).rejects.toThrow(/Timeout 1000ms/)
  expect(connections).toHaveLength(1)
  await expect.poll(() => connections[0].destroyed).toBe(true)

  silent.close()
})
