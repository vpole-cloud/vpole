// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { Page } from '@playwright/test'
import { deploymentsOf } from './support/deployments'
import { expect, test } from './support/fixtures'
import { desktop, expectFitsViewport, expectReadableText, mobile, useTheme } from './support/layout'
import { logLines, openLogStreams } from './support/liveLog'
import { ada, alpha, memberOf } from './support/world'

const requests = (count: number) =>
  Array.from({ length: count }, (_, index) => `GET /cart/${index} 200 in 18 ms`)

/** The scroll event of a new place comes with the next frame. */
const frames = (page: Page) =>
  page.evaluate(
    () => new Promise((done) => requestAnimationFrame(() => requestAnimationFrame(done))),
  )

test.beforeEach(async ({ api, signIn }) => {
  await signIn(ada)
  memberOf(api, alpha)
})

for (const theme of ['light', 'dark'] as const)
  test(`the live log in the ${theme} theme is readable and as wide as the screen`, async ({
    page,
    api,
  }) => {
    const { logs } = deploymentsOf(api, 'rollingOut')
    const log = await openLogStreams(page)
    await useTheme(page, theme)
    await page.goto(logs)
    await log.write(logLines([...requests(3), `token=${'x'.repeat(300)}`]))
    const main = page.getByRole('main')
    await expect(main.getByRole('log')).toContainText('GET /cart/2 200')
    await expect(main.getByRole('status')).toContainText('Following live.')
    for (const size of [mobile, desktop]) {
      await page.setViewportSize(size)
      await expectFitsViewport(page)
      await expectReadableText(main)
    }
    await log.end('InstanceRemoved')
    await expect(main.getByRole('status')).toContainText('This instance is gone.')
    await expectReadableText(main)
  })

test('new lines never move a reader who scrolled up', async ({ page, api }) => {
  const { logs } = deploymentsOf(api, 'succeeded')
  const log = await openLogStreams(page)
  await page.goto(logs)
  await log.write(logLines(requests(100)))
  const output = page.getByRole('log')
  const newest = page.getByRole('button', { name: 'Go to the newest lines' })
  await expect(output.getByText('GET /cart/99 ')).toBeInViewport()
  await expect(newest).toHaveCount(0)

  // The keyboard scrolls the output like any other text.
  await output.focus()
  await page.keyboard.press('Home')
  await expect(output.getByText('GET /cart/0 ')).toBeInViewport()
  await expect(newest).toBeVisible()
  await log.write(logLines(['the newest line'], 100))
  await expect(output.getByText('the newest line')).toBeAttached()
  await expect(output.getByText('GET /cart/0 ')).toBeInViewport()

  await newest.press('Enter')
  await expect(output.getByText('the newest line')).toBeInViewport()
  await log.write(logLines(['one more'], 101))
  await expect(output.getByText('one more')).toBeInViewport()
})

test('the output follows its end while the oldest lines leave the view', async ({ page, api }) => {
  const { logs } = deploymentsOf(api, 'succeeded')
  const log = await openLogStreams(page)
  await page.goto(logs)
  // The view keeps 2000 lines. The old ones are higher than the new ones, so the output becomes shorter.
  const long = requests(2000).map((line) => line + ' word'.repeat(40))
  for (let sent = 0; sent < long.length; sent += 50)
    await log.write(logLines(long.slice(sent, sent + 50), sent))
  const output = page.getByRole('log')
  const newest = page.getByRole('button', { name: 'Go to the newest lines' })
  await expect(output.getByText('GET /cart/1999 ')).toBeInViewport()
  for (let part = 0; part < 5; part++) {
    await log.write(logLines([`first ${part}`, ...requests(40), `last ${part}`], 2000 + part * 50))
    await expect(output.getByText(`last ${part}`)).toBeInViewport()
    await expect(newest).toHaveCount(0)
  }
  // The first one of the start is gone.
  await expect(output.getByText('GET /cart/0 ')).toHaveCount(5)

  // Who scrolled up keeps the lines that they read, also when older ones leave.
  await output.evaluate((box) => (box.scrollTop -= 200))
  await expect(newest).toBeVisible()
  const read = output.getByText('last 3')
  const before = (await read.boundingBox())!.y
  await log.write(logLines([...requests(40), 'after the reader left'], 3000))
  await expect(output.getByText('after the reader left')).toHaveCount(1)
  expect(Math.abs((await read.boundingBox())!.y - before)).toBeLessThan(2)
})

test('a zoomed output that becomes shorter keeps following its end', async ({ page, api }) => {
  const { logs } = deploymentsOf(api, 'succeeded')
  const log = await openLogStreams(page)
  await page.goto(logs)
  await page.evaluate(() => (document.documentElement.style.zoom = '0.75'))
  const lines = requests(600).map((line, index) => line + ' word'.repeat(index % 90))
  for (let sent = 0; sent < lines.length; sent += 10)
    await log.write(logLines(lines.slice(sent, sent + 10), sent))
  const output = page.getByRole('log')
  const newest = page.getByRole('button', { name: 'Go to the newest lines' })
  await expect(output.getByText('GET /cart/599 ')).toBeInViewport()

  // Each search leaves another height, and only some of them are rounded so that a rest of the end stays.
  const find = page.getByRole('searchbox', { name: 'Find in these lines' })
  const lost: string[] = []
  for (let part = 0; part < 40; part++) {
    await find.fill(`/cart/${part}`)
    await frames(page)
    if (await newest.count()) lost.push(`/cart/${part}`)
    await find.fill('')
    await output.evaluate((box) => (box.scrollTop = box.scrollHeight))
    await frames(page)
  }
  expect(lost).toEqual([])
})

test('the button to the newest lines works also when lines are drawn before its scroll is heard', async ({
  page,
  api,
}) => {
  const { logs } = deploymentsOf(api, 'succeeded')
  const log = await openLogStreams(page)
  await page.goto(logs)
  const long = requests(2000).map((line) => line + ' word'.repeat(40))
  for (let sent = 0; sent < long.length; sent += 50)
    await log.write(logLines(long.slice(sent, sent + 50), sent))
  const output = page.getByRole('log')
  const newest = page.getByRole('button', { name: 'Go to the newest lines' })
  await expect(output.getByText('GET /cart/1999 ')).toBeInViewport()
  await output.evaluate((box) => (box.scrollTop -= 30))
  await expect(newest).toBeVisible()

  // The page draws new lines from a timer. The test holds it back and runs it in the task of the click.
  await page.evaluate(() => {
    const { setTimeout: later } = window
    const held: (() => void)[] = []
    window.setTimeout = ((callback: () => void, delay?: number, ...values: unknown[]) =>
      delay === 100
        ? held.push(callback)
        : later(callback, delay, ...values)) as typeof window.setTimeout
    Object.assign(window, { held, later })
  })
  await log.write(logLines([...requests(40), 'the newest of all'], 3000))
  await page.waitForFunction(() => (window as unknown as { held: unknown[] }).held.length > 0)
  await newest.evaluate(async (button: HTMLButtonElement) => {
    const { held, later } = window as unknown as {
      held: (() => void)[]
      later: typeof window.setTimeout
    }
    window.setTimeout = later
    // Right after a frame, so that the lines are drawn before the next one brings the scroll event.
    await new Promise((done) => requestAnimationFrame(() => later(done, 0)))
    button.click()
    held.forEach((draw) => draw())
  })
  await expect(output.getByText('the newest of all')).toHaveCount(1)
  await frames(page)
  await expect(output.getByText('the newest of all')).toBeInViewport()
  await expect(newest).toHaveCount(0)
})

test('Pause frees the stream, and Continue shows where lines may be missing', async ({
  page,
  api,
}) => {
  const { logs } = deploymentsOf(api, 'succeeded')
  const log = await openLogStreams(page)
  await page.goto(logs)
  await log.write(logLines(['one', 'two']))
  await expect(page.getByText('two')).toBeVisible()
  await page.getByRole('button', { name: 'Pause' }).press('Enter')
  await expect(page.getByRole('status')).toContainText('Paused.')
  await expect.poll(async () => (await log.streams()).map(({ closed }) => closed)).toEqual([true])
  await page.getByRole('button', { name: 'Continue' }).press('Enter')
  await expect.poll(async () => (await log.streams()).length).toBe(2)
  await log.write(logLines(['much later'], 50))
  await expect(page.getByText('Lines may be missing here.')).toBeVisible()
  await expect(page.getByText('two')).toHaveCount(1)
})

test('the loaded lines can be saved as a file', async ({ page, api }) => {
  const { logs } = deploymentsOf(api, 'succeeded')
  const log = await openLogStreams(page)
  await page.goto(logs)
  await log.write(logLines(['one', 'two']))
  const [file] = await Promise.all([
    page.waitForEvent('download'),
    page.getByRole('button', { name: 'Download these lines' }).click(),
  ])
  expect(file.suggestedFilename()).toMatch(/^checkout-checkout-1-checkout-[\dT-]+\.log$/)
})

test('a service without an image has no log', async ({ page, api }) => {
  const { logs } = deploymentsOf(api, 'empty')
  await page.goto(logs)
  await expect(page.getByText('This service does not run yet.')).toBeVisible()
})
