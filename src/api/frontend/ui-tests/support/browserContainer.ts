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
import { chromium } from '@playwright/test'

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
 * on the host's loopback too. Its log goes to a file that the runtime keeps until `stop`, because journald
 * drops lines on a busy host and `--rm` would delete the log of a server that exits early.
 */
export async function startBrowserContainer(cli = containerCli()): Promise<BrowserContainer> {
  const port = await freePort()
  const identity = testRunIdentity()
  const { stdout } = await run(cli, [
    'run',
    '--detach',
    '--init',
    '--network=host',
    '--log-driver',
    'json-file',
    '--label',
    'vpole.cloud/owned-by=pole-tests',
    '--label',
    `test.vpole.cloud/worktree-id=${identity.worktreeId}`,
    '--label',
    `test.vpole.cloud/test-run-id=${identity.runId}`,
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
  const wsEndpoint = `ws://127.0.0.1:${port}/`
  try {
    await waitForServer(cli, id, wsEndpoint)
  } catch (error) {
    await stop()
    throw error
  }
  return { wsEndpoint, stop }
}

export function containerCli() {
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

/** Ready means that a browser can be used through the endpoint; the log is only shown when it is not. */
async function waitForServer(cli: string, id: string, wsEndpoint: string) {
  const deadline = Date.now() + 180_000
  let failure = ''
  while (Date.now() < deadline) {
    try {
      await tryConnection(wsEndpoint, 10_000)
      return
    } catch (error) {
      failure = String(error).split('\n')[0]
    }
    if (await hasExited(cli, id))
      throw new Error(`The browser container exited:\n${await lastLog(cli, id)}`)
    await new Promise((done) => setTimeout(done, 500))
  }
  throw new Error(
    'The browser container did not start its Playwright server within 3 minutes.\n' +
      `Last connection: ${failure}\nLog:\n${await lastLog(cli, id)}`,
  )
}

/** Opens and closes one Playwright connection. A port that is only open, or never answers, is an error. */
export async function tryConnection(wsEndpoint: string, timeout: number) {
  const browser = await chromium.connect(wsEndpoint, { timeout })
  await browser.close()
}

/** False also when the runtime does not answer, so that a busy host is not reported as an exit. */
async function hasExited(cli: string, id: string) {
  const { stdout } = await run(cli, ['inspect', '--format', '{{.State.Running}}', id], {
    timeout: 10_000,
  }).catch(() => ({ stdout: '' }))
  return stdout.trim() === 'false'
}

async function lastLog(cli: string, id: string) {
  const { stdout, stderr } = await run(cli, ['logs', '--tail', '50', id], {
    timeout: 10_000,
  }).catch((error: unknown) => ({ stdout: '', stderr: `The log cannot be read: ${error}` }))
  return `${stdout}${stderr}`.trim() || 'The log is empty.'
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
