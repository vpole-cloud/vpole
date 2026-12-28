// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { readFile } from 'node:fs/promises'
import type { Locator } from '@playwright/test'
import { expect, test } from './support/fixtures'
import { deploymentScenes, deploymentsOf, type DeploymentScene } from './support/deployments'
import type { FakePoleApi } from './support/fakePoleApi'
import { desktop, expectFitsViewport, expectReadableText, mobile, useTheme } from './support/layout'
import { buildLog } from './support/sourceBuilds'
import { ada, alpha, memberOf } from './support/world'

test.beforeEach(async ({ api, signIn }) => {
  await signIn(ada)
  memberOf(api, alpha)
})

/** A sentence that each scene has to show on its list. */
const says: Record<DeploymentScene, string> = {
  succeeded: '2 of 2 instances ready',
  building: 'building the image',
  failedBuild: 'BuildKit could not pull a required base image.',
  failedRollout: 'credential does not belong to the registry of the image',
  failedButRuns: 'Kubernetes already has a network rule',
  failedCheck: '2 of 2 instances ready',
  rollingOut: 'Release 14 still serves requests.',
  managedByGit: 'Git manages this configuration.',
  withoutBuilds: 'Your access does not include builds here.',
  fromImage: 'Roll back to this',
  publicAddress: 'checkout.example.com',
  empty: 'Deploy latest commit',
}

for (const scene of Object.keys(deploymentScenes) as DeploymentScene[])
  for (const theme of ['light', 'dark'] as const)
    test(`deployments, ${scene}, ${theme}: readable and as wide as the screen`, async ({
      page,
      api,
    }) => {
      const { address } = deploymentsOf(api, scene)
      await useTheme(page, theme)
      await page.goto(address)
      const main = page.getByRole('main')
      await expect(main).toContainText(says[scene])
      await expectReadableText(main)
      for (const size of [mobile, desktop]) {
        await page.setViewportSize(size)
        await expectFitsViewport(page)
      }
    })

test('a deployment opens and closes by keyboard, and Reload and Back keep the place', async ({
  page,
  api,
}) => {
  const { address, changes } = deploymentsOf(api, 'failedBuild')
  await page.goto(address)
  const heading = page.getByRole('link', { name: 'Speed up the cart query' })
  await heading.focus()
  await page.keyboard.press('Enter')
  await expect(page).toHaveURL(new RegExp(`${address}/${changes[0].id}$`))
  await expect(page.getByRole('log', { name: 'Build log output' })).toContainText('failed to pull')
  await expectReadableText(page.getByRole('main'))
  await page.reload()
  await expect(page.getByRole('log', { name: 'Build log output' })).toContainText('failed to pull')
  await page.goBack()
  await expect(page).toHaveURL(new RegExp(`${address}$`))
  await expect(heading).toBeVisible()
})

/** The log of the newest build, as the server hands it out: 32 parts at a time. */
function storedLog(api: FakePoleApi, buildId: string, lines: string[], ended = true) {
  const log = { lines, ended }
  api.on('GET', `/api/v1/source-build-jobs/${buildId}/logs`, ({ query }) => {
    const after = Number(query.get('afterSequence'))
    const part = log.lines.slice(after, after + 32)
    const next = after + part.length
    return {
      body: {
        ...buildLog({ id: buildId, webServiceId: query.get('webServiceId')! }, []),
        captureState: log.ended ? 'Completed' : 'Open',
        entries: part.map((text, index) => ({
          sequence: after + index + 1,
          stream: 'stdout',
          text: `${text}\n`,
          recordedAtUtc: new Date().toISOString(),
        })),
        nextSequence: next,
        lastSequence: log.lines.length,
        hasMore: next < log.lines.length,
      },
    }
  })
  return log
}
const steps = (from: number, count: number) =>
  Array.from({ length: count }, (_, index) => `Step ${from + index}`)

test('a build log starts at its end, stays where the reader scrolled, and does not move the page', async ({
  page,
  api,
}) => {
  const { address, changes } = deploymentsOf(api, 'building')
  const log = storedLog(api, changes[0].id, steps(1, 70), false)
  await page.goto(`${address}/${changes[0].id}`)
  const output = page.getByRole('log', { name: 'Build log output' })
  const text = output.locator('.log__text')
  await expect(text).toContainText('Step 70')
  const fromEnd = () =>
    output.evaluate((box) => box.scrollHeight - box.scrollTop - box.clientHeight)
  await expect.poll(fromEnd).toBeLessThan(2)
  const place = await output.boundingBox()

  log.lines.push(...steps(71, 10))
  await expect(text).toContainText('Step 80')
  await expect.poll(fromEnd).toBeLessThan(2)

  await output.focus()
  await page.keyboard.press('Home')
  await expect.poll(() => output.evaluate((box) => box.scrollTop)).toBe(0)
  log.lines.push(...steps(81, 10))
  await expect(text).toContainText('Step 90')
  expect(await output.evaluate((box) => box.scrollTop)).toBe(0)

  await page.getByRole('button', { name: 'Go to the newest lines' }).press('Enter')
  await expect.poll(fromEnd).toBeLessThan(2)
  log.ended = true
  await expect(page.getByText('This is the whole log.')).toBeVisible()
  expect((await output.boundingBox())!.height).toBe(place!.height)
})

test('a page that draws while the reader leaves the end of a log does not hold them back', async ({
  page,
  api,
}) => {
  const { address, changes } = deploymentsOf(api, 'building')
  const log = storedLog(api, changes[0].id, steps(1, 70), false)
  await page.goto(`${address}/${changes[0].id}`)
  const output = page.getByRole('log', { name: 'Build log output' })
  await expect(output).toContainText('Step 70')
  const place = () => output.evaluate((box) => box.scrollTop)
  await expect.poll(place).toBeGreaterThan(100)

  // The browser moves to the top in many small steps. The page draws right after the first one.
  await output.focus()
  await output.evaluate((box) => {
    const drawing = [...document.querySelectorAll('button')].find(
      ({ textContent }) => textContent === 'Download the whole log',
    )!
    box.addEventListener('scroll', () => drawing.click(), { once: true })
  })
  await page.keyboard.press('Home')
  await expect.poll(place).toBe(0)

  // A few pixels are enough to leave the end, and coming back to it follows the log again.
  await page.getByRole('button', { name: 'Go to the newest lines' }).press('Enter')
  await expect.poll(place).toBeGreaterThan(100)
  const left = await output.evaluate((box) => (box.scrollTop -= 10))
  log.lines.push(...steps(71, 10))
  await expect(output).toContainText('Step 80')
  expect(await place()).toBe(left)
  await output.evaluate((box) => (box.scrollTop = box.scrollHeight))
  log.lines.push(...steps(81, 10))
  await expect(output).toContainText('Step 90')
  await expect
    .poll(() => output.evaluate((box) => box.scrollHeight - box.scrollTop - box.clientHeight))
    .toBeLessThan(2)
})

test('a page that draws before it hears of a scroll does not take the reader back to the end', async ({
  page,
  api,
}) => {
  const { address, changes } = deploymentsOf(api, 'building')
  const log = storedLog(api, changes[0].id, steps(1, 70), false)
  await page.goto(`${address}/${changes[0].id}`)
  const output = page.getByRole('log', { name: 'Build log output' })
  await expect(output).toContainText('Step 70')
  const place = () => output.evaluate((box) => box.scrollTop)
  await expect.poll(place).toBeGreaterThan(100)

  // The scroll event comes with the next frame. The click makes the page draw in the same task.
  const left = await output.evaluate((box) => {
    box.scrollTop -= 10
    const moved = box.scrollTop
    ;[...document.querySelectorAll('button')]
      .find(({ textContent }) => textContent === 'Download the whole log')!
      .click()
    return moved
  })
  await page.evaluate(
    () => new Promise((done) => requestAnimationFrame(() => requestAnimationFrame(done))),
  )
  expect(await place()).toBe(left)
  log.lines.push(...steps(71, 10))
  await expect(output).toContainText('Step 80')
  expect(await place()).toBe(left)
  await expect(page.getByRole('button', { name: 'Go to the newest lines' })).toBeVisible()
})

test('a log that follows its end keeps following when its box becomes larger', async ({
  page,
  api,
}) => {
  const { address, changes } = deploymentsOf(api, 'building')
  const long = steps(1, 200).map((line, index) => line + ' word'.repeat(index % 60))
  const log = storedLog(api, changes[0].id, long, false)
  await page.setViewportSize({ width: 1000, height: 400 })
  await page.goto(`${address}/${changes[0].id}`)
  // With zoom the place of the box is a fraction, and its heights are rounded.
  await page.evaluate(() => (document.documentElement.style.zoom = '0.75'))
  const output = page.getByRole('log', { name: 'Build log output' })
  await expect(output).toContainText('Step 200')
  const toEnd = () => output.evaluate((box) => (box.scrollTop = box.scrollHeight))
  await toEnd()
  const newest = page.getByRole('button', { name: 'Go to the newest lines' })
  await expect(newest).toHaveCount(0)

  const lost: number[] = []
  for (let width = 1005; width <= 1300; width += 5) {
    await page.setViewportSize({ width, height: 400 })
    // The scroll event comes with the next frame, and the page draws after it.
    await page.evaluate(
      () => new Promise((done) => requestAnimationFrame(() => requestAnimationFrame(done))),
    )
    if (await newest.count()) lost.push(width)
    // Each width starts at the end of the log.
    await toEnd()
  }
  expect(lost).toEqual([])
  log.lines.push('the last step')
  await expect(output).toContainText('the last step')
  await expect
    .poll(() => output.evaluate((box) => box.scrollHeight - box.scrollTop - box.clientHeight))
    .toBeLessThan(2)
})

for (const [change, size] of [
  ['lower', { width: 1440, height: 420 }],
  ['narrower', mobile],
] as const)
  test(`a reader who scrolls up once after the window became ${change} stays there`, async ({
    page,
    api,
  }) => {
    const { address, changes } = deploymentsOf(api, 'building')
    const long = steps(1, 200).map((line, index) => line + ' word'.repeat(index % 60))
    const log = storedLog(api, changes[0].id, long, false)
    await page.setViewportSize({ width: 1440, height: 900 })
    await page.goto(`${address}/${changes[0].id}`)
    const output = page.getByRole('log', { name: 'Build log output' })
    await expect(output).toContainText('Step 200')
    await page.setViewportSize(size)
    await page.evaluate(
      () => new Promise((done) => requestAnimationFrame(() => requestAnimationFrame(done))),
    )
    // One step, as a short drag of the scrollbar makes it.
    const left = await output.evaluate((box) => (box.scrollTop -= 60))
    log.lines.push('the last step')
    await expect(output).toContainText('the last step')
    expect(await output.evaluate((box) => box.scrollTop)).toBe(left)
  })

/** The line at the top of what the reader sees. */
const topLine = (output: Locator) =>
  output.evaluate((box) => {
    const text = box.querySelector('.log__text')!
    const lines = text.textContent!.trimEnd().split('\n')
    const place = text.getBoundingClientRect()
    const above = box.getBoundingClientRect().top - place.top
    return lines[Math.max(0, Math.ceil(above / (place.height / lines.length)))]
  })

test('a long build log does not move under a reader who scrolled up', async ({ page, api }) => {
  const { address, changes } = deploymentsOf(api, 'building')
  const log = storedLog(api, changes[0].id, steps(1, 500), false)
  await page.goto(`${address}/${changes[0].id}`)
  const output = page.getByRole('log', { name: 'Build log output' })
  await expect(output).toContainText('Step 500')
  await output.evaluate((box) => (box.scrollTop = box.scrollHeight / 2))
  const newest = page.getByRole('button', { name: 'Go to the newest lines' })
  await expect(newest).toBeVisible()
  const place = await topLine(output)
  log.lines.push(...steps(501, 100))
  await expect(output).toContainText('Step 600')
  expect(await topLine(output)).toBe(place)

  // At the end nobody reads the old lines, so they leave.
  await newest.press('Enter')
  log.lines.push('the last step')
  await expect(output).toContainText('the last step')
  await expect(page.getByText('Older lines are not kept on this page.')).toBeAttached()
})

test('"Show more lines" adds them below what the reader sees', async ({ page, api }) => {
  const { address, changes } = deploymentsOf(api, 'failedBuild')
  storedLog(api, changes[0].id, steps(1, 1200))
  await page.goto(`${address}/${changes[0].id}`)
  const output = page.getByRole('log', { name: 'Build log output' })
  await expect(output).toContainText('Step 1200')
  await output.focus()
  await page.keyboard.press('Home')
  await page.getByRole('button', { name: 'Show from the beginning' }).press('Enter')
  await expect(output).toContainText('Step 32')
  await expect(output).not.toContainText('Step 33')
  // More parts than the page keeps of a log that it follows.
  for (let last = 32; last < 640; last += 32) {
    await output.evaluate((box) => (box.scrollTop = box.scrollHeight))
    const place = await topLine(output)
    await page.getByRole('button', { name: 'Show more lines' }).press('Enter')
    await expect(output).toContainText(`Step ${last + 32}`)
    expect(await topLine(output)).toBe(place)
  }
})

test('the whole build log can be saved, also the lines that the page does not keep', async ({
  page,
  api,
}, info) => {
  const { address, changes } = deploymentsOf(api, 'failedBuild')
  const lines = steps(1, 100).map((line) => `${line} ${'x'.repeat(4000)}`)
  storedLog(api, changes[0].id, lines)
  await page.goto(`${address}/${changes[0].id}`)
  const output = page.getByRole('log', { name: 'Build log output' })
  await expect(output).toContainText('Step 100')
  await expect(output).not.toContainText('Step 2 ')
  const [file] = await Promise.all([
    page.waitForEvent('download'),
    page.getByRole('button', { name: 'Download the whole log' }).click(),
  ])
  expect(file.suggestedFilename()).toMatch(/^build-main-9be21d0-[\dT-]+\.log$/)
  const copy = info.outputPath('build.log')
  await file.saveAs(copy)
  const saved = await readFile(copy, 'utf8')
  expect(saved).toBe(lines.map((line) => `${line}\n`).join(''))

  await output.focus()
  await page.keyboard.press('Home')
  await page.getByRole('button', { name: 'Show from the beginning' }).press('Enter')
  await expect(output).toContainText('Step 2 ')
  await expect(output).not.toContainText('Step 40')
  expect(await output.evaluate((box) => box.scrollTop)).toBe(0)
})

test('the current release names the pods of its instances, ready to copy', async ({
  page,
  api,
}) => {
  const { address, changes } = deploymentsOf(api, 'succeeded')
  await page.goto(`${address}/${changes[0].id}`)
  await page.getByText('Deployment details').press('Enter')
  await expect(page.getByText('Pod of instance 2')).toBeVisible()
  await expect(page.getByRole('button', { name: 'Copy pod of instance 1' })).toBeVisible()
  // An earlier release has no instances of its own any more.
  await page.goto(`${address}/${changes[1].id}`)
  await page.getByText('Deployment details').press('Enter')
  await expect(page.getByText('Pod of instance 1')).toHaveCount(0)
})

test('no build starts while another one runs, and the page leads to that one', async ({
  page,
  api,
}) => {
  const { address, changes } = deploymentsOf(api, 'building')
  await page.goto(address)
  const button = page.getByRole('button', { name: 'Deploy latest commit' })
  await expect(button).toBeDisabled()
  await expect(button).toHaveAccessibleDescription('A build is running.')
  await page.getByRole('link', { name: 'A build is running.' }).click()
  await expect(page).toHaveURL(new RegExp(`${address}/${changes[0].id}$`))
})

test('a rollback asks first, and its button follows the facts on a phone', async ({
  page,
  api,
}) => {
  const { address } = deploymentsOf(api, 'fromImage')
  await page.setViewportSize(mobile)
  await page.goto(address)
  const row = page.getByTestId('change-release-13')
  const button = row.getByRole('button', { name: 'Roll back to this: release 13' })
  const [action, facts] = await Promise.all([
    button.boundingBox(),
    row.getByText('Release 13, vera').boundingBox(),
  ])
  expect(action!.y).toBeGreaterThanOrEqual(facts!.y + facts!.height)
  await button.focus()
  await page.keyboard.press('Enter')
  const dialog = page.getByRole('dialog', { name: 'Roll back to release 13?' })
  await expect(dialog).toContainText('do not change back')
  await expectReadableText(dialog)
  await expectFitsViewport(page)
  await page.keyboard.press('Escape')
  await expect(dialog).toHaveCount(0)
})
