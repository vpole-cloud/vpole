// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { Page } from '@playwright/test'
import { expect, test } from './support/fixtures'
import type { WrittenService } from './support/connections'
import type { FakePoleApi } from './support/fakePoleApi'
import { expectFitsViewport, expectReadableText, mobile, useTheme } from './support/layout'
import {
  availableComputeProfile,
  resourceGroup,
  serviceWorkspace,
  webService,
} from './support/resources'
import { buildConfiguration, buildJob, sourceRepository } from './support/sourceBuilds'
import { ada, alpha, memberOf } from './support/world'

test.beforeEach(async ({ signIn }) => {
  await signIn(ada)
})

const group = resourceGroup('group-apps', { name: 'Applications' })
const base = webService('svc-checkout', group)
const checkout = {
  ...base,
  name: 'checkout',
  spec: {
    ...base.spec,
    autoscaling: null,
    config: {
      ...base.spec.config,
      environmentVariables: { LOG_LEVEL: 'Information', FEATURE_OLD: 'false' },
      connectionEnvironmentReferences: {
        ORDERS_DB_HOST: {
          connectionId: 'd'.repeat(24),
          connection: 'checkout-orders-db',
          valueKind: 'Host' as const,
        },
      },
    },
  },
  placement: { ...base.placement, fixedReplicas: 2 },
}
type Service = typeof checkout
const address = `/api/v1/web-services/${checkout.id}`
const written = `/api/v1/web-services/${checkout.name}`
const settingsPage = `/web-services/${checkout.id}/configuration`

const world = (api: FakePoleApi, service: object = checkout, tenant = alpha) => {
  memberOf(api, tenant)
  serviceWorkspace(api, group, [service as Service])
  api.json('GET', '/api/v1/compute-profiles/available', [
    availableComputeProfile,
    {
      ...availableComputeProfile,
      id: 'large',
      technicalName: 'large-profile',
      displayName: 'Large',
      isDefault: false,
      resources: {
        ...availableComputeProfile.resources,
        requests: { cpuMillis: 500, memoryMi: 512 },
      },
    },
  ])
}
/** Accepts an update as the server does: the next read has it. */
const accepts = (api: FakePoleApi) =>
  api.on('PUT', written, ({ body }) => {
    const { spec, replicas } = body as WrittenService & { replicas: number }
    api.json('GET', address, {
      ...checkout,
      activeRevision: 2,
      configurationRevision: 3,
      spec: {
        ...checkout.spec,
        ...spec,
        config: { ...checkout.spec.config, environmentVariables: spec.config.environmentVariables },
      },
      placement: { ...checkout.placement, fixedReplicas: replicas },
    })
    return {
      status: 202,
      body: { id: checkout.id, resourceRevision: 2, placement: checkout.placement },
    }
  })
const saveButton = (page: Page) => page.getByRole('button', { name: 'Save and roll out' })

for (const theme of ['light', 'dark'] as const)
  test(`the page fits a phone and is readable, ${theme}`, async ({ page, api }) => {
    world(api)
    await useTheme(page, theme)
    await page.setViewportSize(mobile)
    await page.goto(settingsPage)
    await page.getByLabel('Instances').fill('3')
    await page.getByText('Advanced: start, health check, ports').click()
    await expect(page.getByLabel('Service port')).toBeVisible()
    await expect(saveButton(page)).toBeInViewport()
    await expectFitsViewport(page)
    await expectReadableText(page.locator('.save-bar'))
    await expectReadableText(page.locator('.settings'))
  })

test('one save sends all changes, with the keyboard alone, and names them before', async ({
  page,
  api,
}) => {
  world(api)
  accepts(api)
  await page.goto(settingsPage)
  await expect(saveButton(page)).toHaveCount(0)

  await page.getByLabel('Instances').focus()
  await page.keyboard.press('ControlOrMeta+a')
  await page.keyboard.type('3')
  await page.getByRole('button', { name: 'Add variable' }).focus()
  await page.keyboard.press('Enter')
  // The new row is ready for its name.
  await page.keyboard.type('NOTE')
  await page.keyboard.press('Tab')
  await page.keyboard.type(' two')
  await page.keyboard.press('Enter')
  await page.keyboard.type('lines ')
  await page.getByRole('button', { name: 'Remove FEATURE_OLD' }).press('Enter')
  await expect(page.locator('.save-bar')).toContainText(
    '3 changes Instances from 2 to 3, new variable NOTE, variable FEATURE_OLD removed',
  )
  await saveButton(page).press('Enter')

  await expect(page.getByText('The changes of checkout are saved and roll out now.')).toBeVisible()
  await expect(saveButton(page)).toHaveCount(0)
  await expect(page.getByLabel('Instances')).toHaveValue('3')
  const [{ body, headers }] = api.requestsTo('PUT', written)
  expect(headers['if-match']).toBe(`"${checkout.id}.${checkout.configurationRevision}"`)
  expect(body).toMatchObject({ replicas: 3, exposure: 'Private' })
  expect((body as WrittenService).spec).toEqual({
    ...checkout.spec,
    config: {
      ...checkout.spec.config,
      connectionEnvironmentReferences: {
        ORDERS_DB_HOST: {
          connection: 'checkout-orders-db',
          valueKind: 'Host',
          configurationKey: null,
        },
      },
      secretEnvironmentReferences: {},
      environmentVariables: { LOG_LEVEL: 'Information', NOTE: ' two\nlines ' },
    },
  })
  expect(body).not.toHaveProperty('placement')
})

test('a new variable gets the focus also when the page is just drawing something else', async ({
  page,
  api,
}) => {
  world(api)
  await page.goto(settingsPage)
  const add = page.getByRole('button', { name: 'Add variable' })
  // The first edit marks the section as unsaved. The press comes right after that is drawn.
  await add.evaluate((button: HTMLElement) => {
    const sections = document.querySelector('[data-testid="section-links"]')!
    const observer = new MutationObserver(() => {
      if (!sections.textContent?.includes('unsaved changes')) return
      observer.disconnect()
      button.click()
    })
    observer.observe(sections, { childList: true, subtree: true, characterData: true })
  })
  await page.getByLabel('Instances').fill('3')
  await expect(page.getByLabel('Name of the new variable')).toBeFocused()
})

test('pasted lines become variables, and a name that is taken cannot be saved', async ({
  page,
  api,
}) => {
  world(api)
  accepts(api)
  await page.goto(settingsPage)
  await page.getByRole('button', { name: 'Add variable' }).click()
  await page.getByLabel('Name of the new variable').evaluate((input) => {
    const clipboardData = new DataTransfer()
    clipboardData.setData('text', 'FIRST=1\nLOG_LEVEL=Debug\nORDERS_DB_HOST=here')
    input.dispatchEvent(
      new ClipboardEvent('paste', { clipboardData, bubbles: true, cancelable: true }),
    )
  })
  await expect(page.getByLabel('Value of FIRST')).toHaveValue('1')
  // Both rows with one name are there; the new one says what is wrong.
  await expect(page.getByText('Another variable has this name.')).toHaveCount(1)
  await expect(page.getByText('A connection or a secret already sets this variable.')).toBeVisible()
  await saveButton(page).click()
  await expect(page.getByLabel('Name of LOG_LEVEL').last()).toBeFocused()
  expect(api.requestsTo('PUT', written)).toEqual([])

  await page.getByRole('button', { name: 'Remove LOG_LEVEL' }).last().click()
  await page.getByRole('button', { name: 'Remove ORDERS_DB_HOST' }).click()
  await saveButton(page).click()
  await expect.poll(() => api.requestsTo('PUT', written).length).toBe(1)
})

test('a field under Advanced opens when it stops the save', async ({ page, api }) => {
  world(api)
  await page.goto(settingsPage)
  await page.getByText('Advanced: start, health check, ports').click()
  await page.getByLabel('Service port').fill('70000')
  await page.getByText('Advanced: start, health check, ports').click()
  await expect(page.getByLabel('Service port')).toBeHidden()
  await saveButton(page).click()
  await expect(page.getByLabel('Service port')).toBeFocused()
  await expect(page.getByText('Use a port from 1 to 65535.')).toBeVisible()
  expect(api.requestsTo('PUT', written)).toEqual([])
})

test('the health check moves with the application port, and the bar says so', async ({
  page,
  api,
}) => {
  world(api)
  accepts(api)
  await page.goto(settingsPage)
  await page.getByLabel('Application port').fill('3000')
  await expect(page.locator('.save-bar')).toContainText(
    'Application port from 80 to 3000, Health check port from 80 to 3000',
  )
  await page.getByText('Advanced: start, health check, ports').click()
  await page.getByLabel('Port', { exact: true }).fill('9000')
  await expect(page.getByText('The application has to listen on both.')).toBeVisible()
})

test('a check can ask for a connection, and a connected port cannot go away', async ({
  page,
  api,
}) => {
  world(api)
  accepts(api)
  await page.goto(settingsPage)
  await page.getByText('Advanced: start, health check, ports').click()
  await page.getByLabel('Check', { exact: true }).selectOption('TCP connection')
  await expect(page.getByLabel('Path', { exact: true })).toHaveCount(0)
  await saveButton(page).click()
  await expect.poll(() => api.requestsTo('PUT', written).length).toBe(1)
  expect(api.requestsTo('PUT', written)[0].body).toMatchObject({
    spec: {
      probes: {
        startup: { tcp: { port: '80' } },
        liveness: { tcp: { port: '80' } },
        readiness: { tcp: { port: '80' } },
      },
    },
  })

  api.on('PUT', written, () => ({
    status: 409,
    body: {
      title: 'Web service change would break a resource connection',
      status: 409,
      code: 'web-services.connection-conflict',
      reasonCode: 'EndpointMissing',
    },
  }))
  await page.getByRole('radio', { name: 'Works in the background' }).check()
  await saveButton(page).click()
  await expect(page.getByText('Other resources are connected to a port')).toBeVisible()
  await expect(page.getByRole('radio', { name: 'Works in the background' })).toBeChecked()
})

test('a quota refusal is shown at the number of instances and keeps the draft', async ({
  page,
  api,
}) => {
  world(api)
  api.on('PUT', written, () => ({
    status: 409,
    body: {
      title: 'Quota exceeded',
      status: 409,
      code: 'quotas.exceeded',
      quota: 'WorkloadInstances',
      limit: 5,
      // The server counts only what comes on top of the two instances of now.
      requested: 7,
    },
  }))
  await page.goto(settingsPage)
  await page.getByLabel('Instances').fill('9')
  await saveButton(page).click()
  await expect(
    page.getByText('This needs 7 instances more than now. The tenant quota for instances is 5'),
  ).toBeVisible()
  await expect(page.getByLabel('Instances')).toHaveValue('9')
  await expect(saveButton(page)).toBeEnabled()

  // The refusal is about nine instances, not about the next number.
  await page.getByLabel('Instances').fill('4')
  await expect(page.getByText('This needs 7 instances')).toHaveCount(0)
})

test('a refusal without a field is said at the save bar, and the page stays usable', async ({
  page,
  api,
}) => {
  world(api)
  api.on('PUT', written, () => ({
    status: 412,
    body: {
      title: 'The service changed.',
      status: 412,
      code: 'web-services.revision-changed',
    },
  }))
  await page.goto(settingsPage)
  await page.getByLabel('Instances').fill('3')
  // Somebody else changes another setting, so there is nothing to choose between.
  api.json('GET', address, {
    ...checkout,
    activeRevision: 2,
    configurationRevision: 2,
    spec: { ...checkout.spec, internetAccess: true },
  })
  await saveButton(page).click()
  const refusal = page.locator('.save-bar').getByRole('alert')
  await expect(refusal).toContainText('Somebody else changed the service, so nothing was saved.')
  await expect(refusal).toBeInViewport()
  await expect(page.getByLabel('The application may call addresses on the internet')).toBeChecked()

  accepts(api)
  await saveButton(page).click()
  await expect(saveButton(page)).toHaveCount(0)
  const last = api.requestsTo('PUT', written).at(-1)!
  expect(last.headers['if-match']).toBe(`"${checkout.id}.2"`)
  expect(last.body).toMatchObject({
    replicas: 3,
    spec: { internetAccess: true },
  })
})

test('the page is ready for the next change when it reads the new version before the answer', async ({
  page,
  api,
  realtime,
}) => {
  world(api)
  let answer = () => {}
  const answered = new Promise<void>((resolve) => (answer = resolve))
  api.on('PUT', written, async () => {
    api.json('GET', address, {
      ...checkout,
      activeRevision: 2,
      placement: { ...checkout.placement, fixedReplicas: 3 },
    })
    await answered
    return {
      status: 202,
      body: { id: checkout.id, resourceRevision: 2, placement: checkout.placement },
    }
  })
  await realtime.enable()
  await page.goto(settingsPage)
  await page.getByLabel('Instances').fill('3')
  await saveButton(page).click()
  await expect.poll(() => api.requestsTo('PUT', written).length).toBe(1)
  await realtime.change({ topic: 'web-services', tenantId: alpha.id, resourceId: checkout.id })
  // The new version has nothing left to save, so the bar is gone although the answer is not here yet.
  await expect(page.locator('.save-bar')).toHaveCount(0)
  answer()
  await expect(page.getByText('The changes of checkout are saved')).toBeVisible()
  await expect(page.getByLabel('Instances')).toBeEnabled()
})

test('discarding asks first and names what is lost', async ({ page, api }) => {
  world(api)
  await page.goto(settingsPage)
  await page.getByLabel('Who can open it').selectOption('Public')
  await page.locator('.save-bar').getByRole('button', { name: 'Discard' }).click()
  const question = page.getByRole('dialog', { name: 'Discard the changes?' })
  await expect(question).toContainText('Who can open it from only connected resources to everyone')
  await question.getByRole('button', { name: 'Discard changes' }).click()
  await expect(page.getByLabel('Who can open it')).toHaveValue('Private')
  await expect(page.locator('.save-bar')).toHaveCount(0)
})

test('a reader sees every value and no control', async ({ page, api }) => {
  world(api, checkout, { ...alpha, role: 'Viewer' })
  await page.goto(settingsPage)
  const settings = page.locator('.settings')
  await page.getByText('Advanced: start, health check, ports').click()
  for (const text of ['library/nginx', 'Small: 100 mCPU, 128 MiB', 'LOG_LEVEL', 'ORDERS_DB_HOST'])
    await expect(settings).toContainText(text)
  await expect(settings.locator('input, select, textarea, button')).toHaveCount(0)
})

test('Git changes the settings of its service, so the page only shows them', async ({
  page,
  api,
}) => {
  world(api, {
    ...checkout,
    gitOps: {
      sourceId: 'source',
      sourceUrl: 'https://github.com/example-org/configuration',
      blocker: null,
      pendingRemoval: false,
      configurationApplied: true,
    },
  })
  await page.goto(settingsPage)
  await expect(page.getByText('Git manages this configuration')).toBeVisible()
  await expect(page.locator('.settings').locator('input, select, textarea, button')).toHaveCount(0)
})

test('autoscaling decides the number of instances', async ({ page, api }) => {
  const autoscaling = { ...base.spec.autoscaling, minReplicas: 2, maxReplicas: 5 }
  world(api, { ...checkout, spec: { ...checkout.spec, autoscaling } })
  accepts(api)
  await page.goto(settingsPage)
  await expect(page.getByText('2 to 5. Autoscaling sets the number')).toBeVisible()
  await page.getByLabel('Tag').fill('next')
  await saveButton(page).click()
  await expect.poll(() => api.requestsTo('PUT', written).length).toBe(1)
  expect(api.requestsTo('PUT', written)[0].body).toMatchObject({ spec: { autoscaling } })
})

test('autoscaling with one possible number names it once', async ({ page, api }) => {
  const autoscaling = { ...base.spec.autoscaling, minReplicas: 3, maxReplicas: 3 }
  world(api, { ...checkout, spec: { ...checkout.spec, autoscaling } })
  await page.goto(settingsPage)
  await expect(
    page.getByText('3. Autoscaling sets the number, so it cannot change here.', { exact: true }),
  ).toBeVisible()
})

/** The service is built from a repository. */
const builtFromSource = (api: FakePoleApi) => {
  const repository = sourceRepository({
    repositoryFullName: 'example-org/checkout',
    branch: 'main',
  })
  const configuration = buildConfiguration(checkout, repository, {
    recipe: { dockerfile: 'FROM scratch' },
  })
  world(api, {
    ...checkout,
    spec: {
      ...checkout.spec,
      imageAuthority: {
        mode: 'DeliveredSourceBuild',
        configurationId: configuration.id,
        jobId: null,
        generation: 1,
        digest: null,
      },
    },
  })
  api.json('GET', '/api/v1/source-repositories', [repository])
  api.json('GET', '/api/v1/source-build-configurations', [configuration])
  return configuration
}

test('the Dockerfile saves on its own and starts no rollout', async ({ page, api }) => {
  const configuration = builtFromSource(api)
  const recipe = `/api/v1/source-build-configurations/${configuration.id}`
  api.on('PUT', recipe, ({ body }) => {
    const saved = { ...configuration, revision: 2, recipe: (body as typeof configuration).recipe }
    api.json('GET', '/api/v1/source-build-configurations', [saved])
    return { body: saved }
  })

  await page.goto(settingsPage)
  await expect(page.locator('.settings')).toContainText('example-org/checkout')
  // The service uses this configuration, so there is no button that the server would refuse.
  await expect(page.getByRole('button', { name: 'Remove build configuration' })).toHaveCount(0)
  await page.locator('summary', { hasText: 'Dockerfile' }).click()
  await page.getByLabel('Dockerfile').fill('FROM busybox')
  await expect(saveButton(page)).toHaveCount(0)
  await page.getByRole('button', { name: 'Save Dockerfile' }).click()
  await expect(page.locator('.settings')).toContainText('revision 2')
  expect(api.requestsTo('PUT', written)).toEqual([])
})

test('a Dockerfile draft survives a look at another section', async ({ page, api }) => {
  builtFromSource(api)
  await page.goto(settingsPage)
  await page.locator('summary', { hasText: 'Dockerfile' }).click()
  const dockerfile = page.getByRole('textbox', { name: 'Dockerfile', exact: true })
  await dockerfile.fill('FROM busybox')

  const sections = page.getByTestId('section-links')
  await sections.getByRole('link', { name: 'Deployments' }).click()
  await expect(dockerfile).toHaveCount(0)
  await sections.getByRole('link', { name: 'Configuration' }).click()
  await expect(dockerfile).toHaveValue('FROM busybox')
})

test('a saved Dockerfile is not unsaved while the page still reads', async ({ page, api }) => {
  const configuration = builtFromSource(api)
  api.on('PUT', `/api/v1/source-build-configurations/${configuration.id}`, ({ body }) => {
    const saved = { ...configuration, revision: 2, recipe: (body as typeof configuration).recipe }
    api.json('GET', '/api/v1/source-build-configurations', [saved])
    return { body: saved }
  })
  await page.goto(settingsPage)
  await page.locator('summary', { hasText: 'Dockerfile' }).click()
  await page.getByLabel('Dockerfile').fill('FROM busybox')
  const section = page.getByTestId('section-links').getByRole('link', { name: 'Configuration' })
  await expect(section).toContainText('unsaved changes')

  const reads = api.holdReads()
  await page.getByRole('button', { name: 'Save Dockerfile' }).click()
  await expect.poll(reads.count).toBeGreaterThan(0)
  await expect(section).not.toContainText('unsaved changes')
  await expect(page.getByText('The saved Dockerfile changed')).toHaveCount(0)
  reads.release()
  await expect(page.locator('.settings')).toContainText('revision 2')
})

test('a deployment asks first while changes are not saved, and keeps them', async ({
  page,
  api,
}) => {
  const configuration = builtFromSource(api)
  const builds = `/api/v1/source-build-configurations/${configuration.id}/builds`
  const job = buildJob('c'.repeat(24), configuration, sourceRepository())
  api.on('POST', builds, () => ({ status: 202, body: job }))
  // The page of the new deployment opens; what it shows is the subject of deployments.spec.ts.
  api.on('GET', `${address}/changes/${job.id}`, () => ({
    status: 404,
    body: { title: 'Not found', status: 404 },
  }))
  await page.goto(settingsPage)
  await page.getByLabel('Instances').fill('3')
  await page.getByRole('button', { name: 'Deploy latest commit' }).click()
  const question = page.getByRole('dialog', { name: 'Deploy without the unsaved changes?' })
  await expect(question).toContainText('The unsaved changes on Configuration are not part of it')
  expect(api.requestsTo('POST', builds)).toEqual([])
  await question.getByRole('button', { name: 'Deploy latest commit' }).click()
  await expect.poll(() => api.requestsTo('POST', builds).length).toBe(1)

  await page.getByTestId('section-links').getByRole('link', { name: 'Configuration' }).click()
  await expect(page.getByLabel('Instances')).toHaveValue('3')
  await page.getByRole('button', { name: 'More actions' }).click()
  await page.getByRole('menuitem', { name: 'Deploy again' }).click()
  await expect(page.getByRole('dialog')).toContainText('The unsaved changes on Configuration')
})

test('an address that is not added yet survives the save of the settings', async ({
  page,
  api,
}) => {
  const open = { ...checkout, exposure: { ...checkout.exposure, mode: 'Public' } }
  world(api, open)
  api.on('PUT', written, () => {
    api.json('GET', address, { ...open, activeRevision: 2 })
    return { status: 202, body: { id: open.id, resourceRevision: 2, placement: open.placement } }
  })
  await page.goto(settingsPage)
  await page.getByRole('button', { name: 'Add an address' }).click()
  await page
    .getByRole('group', { name: 'New address' })
    .getByLabel('Name', { exact: true })
    .fill('shop')
  // The bar names only what its button saves.
  await expect(page.locator('.save-bar')).toHaveCount(0)
  await page.getByLabel('Tag').fill('next')
  await expect(page.locator('.save-bar')).toContainText('1 change Tag from')
  await saveButton(page).click()
  await expect(page.getByText('The changes of checkout are saved and roll out now.')).toBeVisible()
  await expect(
    page.getByRole('group', { name: 'New address' }).getByLabel('Name', { exact: true }),
  ).toHaveValue('shop')
  await expect(
    page.getByTestId('section-links').getByRole('link', { name: 'Configuration' }),
  ).toContainText('unsaved changes')
})

test('the command, the arguments and the user are saved, and go back to those of the image', async ({
  page,
  api,
}) => {
  world(api)
  accepts(api)
  await page.goto(settingsPage)
  await page.getByText('Advanced: start, health check, ports').click()
  const warning = page.getByText('Everyone who can see this service can read the command')
  await expect(warning).toHaveCount(0)
  await page.getByLabel('User ID').fill('0')
  await page.getByLabel('Command', { exact: true }).fill('node')
  await page.getByLabel('Arguments').fill('worker.js\n--queue=mail and more')
  await expect(warning).toBeVisible()
  await saveButton(page).click()
  await expect(page.getByText('An application cannot run as root.')).toBeVisible()
  await expect(page.getByLabel('User ID')).toBeFocused()
  expect(api.requestsTo('PUT', written)).toEqual([])

  await page.getByLabel('User ID').fill('1000')
  await expect(page.locator('.save-bar')).toContainText(
    'Command changed, Arguments changed, User ID from the one of the image to 1000',
  )
  await saveButton(page).click()
  await expect(page.getByText('The changes of checkout are saved and roll out now.')).toBeVisible()
  expect(api.requestsTo('PUT', written)[0].body).toMatchObject({
    spec: { command: ['node'], args: ['worker.js', '--queue=mail and more'], userId: 1000 },
  })
})

test('a refused command is explained at its field', async ({ page, api }) => {
  world(api)
  api.on('PUT', written, () => ({
    status: 400,
    body: { title: 'Invalid', status: 400, errors: { 'spec.command': ['Name a program first.'] } },
  }))
  await page.goto(settingsPage)
  await page.getByText('Advanced: start, health check, ports').click()
  await page.getByLabel('Command', { exact: true }).fill('node')
  await saveButton(page).click()
  await expect(page.getByText('Name a program first.', { exact: true })).toBeVisible()
})

test('the save bar never covers the field with the focus', async ({ page, api }) => {
  world(api)
  await page.setViewportSize(mobile)
  await page.goto(settingsPage)
  await page.getByText('Advanced: start, health check, ports').click()
  const covered = () =>
    page.evaluate(() => {
      const field = document.activeElement!.getBoundingClientRect()
      const bar = document.querySelector('.save-bar')?.getBoundingClientRect()
      return Boolean(bar) && field.bottom > bar!.top && field.top < bar!.bottom
    })
  // The bar appears while the reader types at the very end of the window.
  const instances = page.getByLabel('Instances')
  await instances.evaluate((field) => field.scrollIntoView({ block: 'end' }))
  await instances.focus()
  await page.keyboard.type('1')
  await expect(saveButton(page)).toBeVisible()
  expect(await covered()).toBe(false)

  const fields = page.locator('.settings__form').locator('input, select, textarea')
  const last = page.getByLabel('Port name')
  for (let step = await fields.count(); step > 0; step--) {
    await page.keyboard.press('Tab')
    expect(await covered()).toBe(false)
    if (await last.evaluate((field) => field === document.activeElement)) break
  }
  expect(await covered()).toBe(false)
})
