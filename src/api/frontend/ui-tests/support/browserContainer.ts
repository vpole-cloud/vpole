// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { execFile, execFileSync } from 'node:child_process'
import { createHash, randomBytes } from 'node:crypto'
import { existsSync, readFileSync, statSync } from 'node:fs'
import { createRequire } from 'node:module'
import { createServer } from 'node:net'
import { dirname, resolve } from 'node:path'
import { fileURLToPath } from 'node:url'
import { promisify } from 'node:util'

const run = promisify(execFile)
const repositoryRoot = resolve(dirname(fileURLToPath(import.meta.url)), '../../../../..')
const playwrightVersion = (
  createRequire(import.meta.url)('@playwright/test/package.json') as { version: string }
).version

export interface BrowserContainer {
  wsEndpoint: string
  stop(): Promise<void>
}

/**
 * Starts the pinned Playwright browser image, so every machine renders with the same browser and fonts.
 * The container shares the host network and listens on loopback only; the console under test is served
 * on the host's loopback too.
 */
export async function startBrowserContainer(): Promise<BrowserContainer> {
  const cli = containerCli()
  const port = await freePort()
  const identity = testRunIdentity()
  const { stdout } = await run(cli, [
    'run',
    '--detach',
    '--rm',
    '--init',
    '--network=host',
    '--label',
    'pole.dev/owned-by=pole-tests',
    '--label',
    `pole.dev/worktree-id=${identity.worktreeId}`,
    '--label',
    `pole.dev/test-run-id=${identity.runId}`,
    `mcr.microsoft.com/playwright:v${playwrightVersion}-noble`,
    'npx',
    '-y',
    `playwright@${playwrightVersion}`,
    'run-server',
    '--port',
    String(port),
    '--host',
    '127.0.0.1',
  ])
  const id = stdout.trim()
  const stop = async () => {
    await run(cli, ['rm', '--force', id]).catch(() => undefined)
  }
  try {
    await waitForListening(cli, id)
  } catch (error) {
    await stop()
    throw error
  }
  return { wsEndpoint: `ws://127.0.0.1:${port}/`, stop }
}

function containerCli() {
  const configured = process.env.POLE_UI_CONTAINER_CLI
  if (configured) return configured
  for (const candidate of ['podman', 'docker']) {
    try {
      execFileSync(candidate, ['--version'], { stdio: 'ignore' })
      return candidate
    } catch {
      // Try the next runtime.
    }
  }
  throw new Error('UI tests need podman or docker to run the pinned browser container.')
}

async function waitForListening(cli: string, id: string) {
  const deadline = Date.now() + 180_000
  while (Date.now() < deadline) {
    const { stdout, stderr } = await run(cli, ['logs', id]).catch(() => ({
      stdout: '',
      stderr: '',
    }))
    if (`${stdout}${stderr}`.includes('Listening on')) return
    const { stdout: state } = await run(cli, [
      'inspect',
      '--format',
      '{{.State.Running}}',
      id,
    ]).catch(() => ({ stdout: 'false' }))
    if (state.trim() !== 'true')
      throw new Error(`The browser container exited:\n${stdout}${stderr}`)
    await new Promise((done) => setTimeout(done, 500))
  }
  throw new Error('The browser container did not start its Playwright server within 3 minutes.')
}

function freePort(): Promise<number> {
  return new Promise((accept, fail) => {
    const server = createServer()
    server.once('error', fail)
    server.listen(0, '127.0.0.1', () => {
      const address = server.address()
      server.close(() =>
        typeof address === 'object' && address ? accept(address.port) : fail(new Error('No port')),
      )
    })
  })
}

/** Matches `Pole.Testing.TestRunIdentity`, so the resource audit attributes the container to this worktree. */
function testRunIdentity() {
  const worktreeId = process.env.POLE_TEST_WORKTREE_ID?.trim() || computeWorktreeId()
  const runId = process.env.POLE_TEST_RUN_ID?.trim() || randomBytes(6).toString('hex')
  return { worktreeId, runId }
}

function computeWorktreeId() {
  const dotGit = resolve(repositoryRoot, '.git')
  if (!existsSync(dotGit))
    throw new Error(`Repository Git metadata was not found beneath '${repositoryRoot}'.`)
  let gitDirectory = dotGit
  if (!statSync(dotGit).isDirectory()) {
    const marker = readFileSync(dotGit, 'utf8').trim()
    if (!marker.toLowerCase().startsWith('gitdir:'))
      throw new Error(`Git worktree marker '${dotGit}' is malformed.`)
    gitDirectory = resolve(repositoryRoot, marker.slice('gitdir:'.length).trim())
  }
  return createHash('sha256').update(gitDirectory, 'utf8').digest('hex').slice(0, 12)
}
