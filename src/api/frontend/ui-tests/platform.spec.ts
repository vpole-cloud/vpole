// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { expect, test } from './support/fixtures'
import { desktop, expectFitsViewport, expectReadableText, mobile, useTheme } from './support/layout'
import { storageProfile } from './support/resources'
import { ada, alpha, memberOf, noResourceGroups } from './support/world'

const capabilities = {
  canGet: true,
  canCreate: true,
  canUpdate: true,
  canPatch: true,
  canDelete: true,
}

const deploymentTarget = {
  id: 'target-1',
  displayName: 'Primary cluster in europe-west with a long display name',
  clusterIdentity: 'cluster-' + 'f'.repeat(32),
  connection: { kind: 'InCluster', version: 1 },
  health: {
    status: 'Healthy',
    lastCheckedAtUtc: '2026-11-01T09:00:00Z',
    lastHealthyAtUtc: '2026-11-01T09:00:00Z',
    failureCode: null,
    failureMessage: null,
  },
  capabilities: {
    isKnown: true,
    observedAtUtc: '2026-11-01T09:00:00Z',
    kubernetesVersion: 'v1.34.1',
    namespace: capabilities,
    networkPolicy: capabilities,
  },
  workloadConfiguration: {
    revision: 1,
    ingress: {
      ingressClassName: 'traefik',
      clusterIssuerName: 'letsencrypt',
      publicBaseDomain: null,
    },
    networkSources: { entries: {} },
  },
  revision: 1,
  enabled: true,
  acceptsWorkloads: true,
  deletionRequestedAtUtc: null,
  isDefault: true,
  createdAtUtc: '2026-11-01T09:00:00Z',
  updatedAtUtc: '2026-11-01T09:00:00Z',
  technicalName: 'primary',
  networkPolicy: {
    enforcement: 'Supported',
    readiness: 'EnforcementAttested',
    reason: 'OperatorAttestedSupported',
    lastCheckedAtUtc: null,
    evidenceSource: 'OperatorAttestation',
    overrideEnabled: false,
  },
}

test.describe('storage settings fit desktop and phone', () => {
  const profiles = [
    storageProfile,
    {
      ...storageProfile,
      id: 'archive',
      technicalName: 'archive-' + 'cold-'.repeat(6) + 'hdd',
      displayName: 'Archive volumes on cold spinning disks for long retention',
      isDefault: false,
      mediaType: 'HDD',
      performanceTier: 'Bulk',
      targetMappings: [
        { deploymentTargetId: 'target-1', storageClassName: 'cold-' + 'hdd-'.repeat(8) + 'retain' },
      ],
    },
  ]
  const screens = {
    profiles: async () => {},
    'edit profile': async (page: import('@playwright/test').Page) => {
      await page
        .getByTestId('storage-profile-row-archive')
        .getByRole('button', { name: 'Edit' })
        .click()
      await expect(page.getByRole('heading', { name: 'Edit storage profile' })).toBeVisible()
    },
  }

  for (const theme of ['light', 'dark'] as const)
    for (const [name, open] of Object.entries(screens))
      test(`${name} in the ${theme} theme`, async ({ page, api, signIn }) => {
        await signIn({ ...ada, roles: ['pole-platform-admin'] })
        await useTheme(page, theme)
        memberOf(api, alpha)
        noResourceGroups(api)
        api.json('GET', '/api/v1/platform/deployment-targets', [deploymentTarget])
        api.json('GET', '/api/v1/platform/storage/profiles', profiles)
        api.json('GET', '/api/v1/platform/storage/observation', {
          deploymentTargetId: deploymentTarget.id,
          connectionVersion: 1,
          observationVersion: 1,
          checkedAtUtc: '2026-11-01T09:00:00Z',
          complete: true,
          storageClasses: [
            {
              name: 'standard-rwo',
              provisioner: 'pd.csi.storage.gke.io',
              isDefault: true,
              reclaimPolicy: 'Delete',
              volumeBindingMode: 'WaitForFirstConsumer',
              allowVolumeExpansion: true,
            },
          ],
          persistentVolumes: [
            {
              name: 'pvc-' + '0123456789abcdef'.repeat(2),
              capacity: '10Gi',
              status: 'Bound',
              storageClassName: 'standard-rwo',
              boundClaimNamespace: 'tenant-a-' + 'customer-data-'.repeat(3) + 'default',
              boundClaimName: 'data-orders-primary-1',
              reclaimPolicy: 'Delete',
              owner: {
                tenantId: alpha.id,
                resourceGroupId: 'group-data',
                resourceType: 'pole/postgresql',
                resourceId: 'pg-orders',
                resourceName: 'orders-primary',
              },
            },
          ],
          persistentVolumeClaims: [],
        })

        await page.goto('/?view=storage')
        await expect(page.getByTestId('storage-profile-row-archive')).toBeVisible()
        await open(page)

        for (const viewport of [desktop, mobile]) {
          await page.setViewportSize(viewport)
          await expectFitsViewport(page)
          await expectReadableText(page.getByRole('main'))
        }
      })
})

test.describe('editing and copying a storage profile', () => {
  const path = '/api/v1/platform/storage/profiles'
  const secondTarget = {
    ...deploymentTarget,
    id: 'target-2',
    technicalName: 'edge',
    displayName: 'Edge cluster',
    isDefault: false,
  }
  const profile = {
    ...storageProfile,
    targetMappings: [
      { deploymentTargetId: 'target-1', storageClassName: 'standard-rwo' },
      { deploymentTargetId: 'target-2', storageClassName: 'edge-ssd' },
    ],
  }

  test.beforeEach(async ({ page, api, signIn }) => {
    await signIn({ ...ada, roles: ['pole-platform-admin'] })
    memberOf(api, alpha)
    noResourceGroups(api)
    api.json('GET', '/api/v1/platform/deployment-targets', [deploymentTarget, secondTarget])
    api.json('GET', path, [profile])
    api.json('GET', '/api/v1/platform/storage/observation', {
      deploymentTargetId: deploymentTarget.id,
      connectionVersion: 1,
      observationVersion: 1,
      // Saving needs a current inventory.
      checkedAtUtc: new Date().toISOString(),
      complete: true,
      storageClasses: ['standard-rwo', 'premium-rwo'].map((name) => ({
        name,
        provisioner: 'pd.csi.storage.gke.io',
        isDefault: name === 'standard-rwo',
        reclaimPolicy: 'Delete',
        volumeBindingMode: 'WaitForFirstConsumer',
        allowVolumeExpansion: true,
      })),
      persistentVolumes: [],
      persistentVolumeClaims: [],
    })
    await page.goto('/?view=storage')
  })

  test('shows fixed values as read-only and sends only the policy', async ({ page, api }) => {
    api.json('PUT', `${path}/standard`, { ...profile, displayName: 'Renamed', revision: 2 })
    await page
      .getByTestId('storage-profile-row-standard')
      .getByRole('button', { name: 'Edit' })
      .click()

    for (const [label, value] of [
      ['Technical name', 'standard'],
      ['Media', 'SSD'],
      ['Tier', 'Standard'],
      ['Storage class', 'standard-rwo'],
    ]) {
      const field = page.getByRole('textbox', { name: label })
      await expect(field).toHaveValue(value)
      await expect(field).not.toBeEditable()
    }
    await page.getByRole('textbox', { name: 'Display name' }).fill('Renamed')
    await page.getByRole('button', { name: 'Save changes' }).click()

    await expect.poll(() => api.requestsTo('PUT', `${path}/standard`).length).toBe(1)
    const body = api.requestsTo('PUT', `${path}/standard`)[0].body as Record<string, unknown>
    expect(body).toMatchObject({ displayName: 'Renamed', revision: 1 })
    expect(body.targetMappings).toEqual(profile.targetMappings)
    for (const fixed of ['technicalName', 'mediaType', 'performanceTier'])
      expect(body).not.toHaveProperty(fixed)
  })

  test('explains why a target in use cannot be removed', async ({ page, api }) => {
    api.problem('PUT', `${path}/standard`, 409, {
      detail: 'Resources still use the storage profile on a deployment target',
    })
    await page
      .getByTestId('storage-profile-row-standard')
      .getByRole('button', { name: 'Edit' })
      .click()
    await page.getByRole('checkbox', { name: /^Remove Primary cluster/ }).check()
    await page.getByRole('button', { name: 'Save changes' }).click()

    await expect(
      page.getByText('Resources still use the storage profile on a deployment target'),
    ).toBeVisible()
    expect(api.requestsTo('PUT', `${path}/standard`)[0].body).toMatchObject({
      targetMappings: [{ deploymentTargetId: 'target-2', storageClassName: 'edge-ssd' }],
    })
  })

  test('creates a copy with another class and its own name', async ({ page, api }) => {
    const created = { ...profile, id: 'premium', technicalName: 'premium', isDefault: false }
    api.json('POST', path, created, 201)
    await page
      .getByTestId('storage-profile-row-standard')
      .getByRole('button', { name: 'Create a copy' })
      .click()

    await expect(page.getByRole('heading', { name: 'Copy of Standard SSD' })).toBeVisible()
    await expect(page.getByLabel('Technical name')).toHaveValue('')
    await expect(page.getByLabel('Display name')).toHaveValue('Standard SSD copy')
    await expect(page.getByRole('checkbox', { name: 'Default profile' })).not.toBeChecked()
    await page.getByLabel('Technical name').fill('premium')
    await page.getByLabel('Tier').selectOption('Ultra')
    await page.getByRole('combobox', { name: 'Storage class' }).selectOption('premium-rwo')
    await page.getByRole('button', { name: 'Create profile' }).click()

    await expect(page.getByRole('heading', { name: 'New storage profile' })).toBeVisible()
    expect(api.requestsTo('POST', path)[0].body).toMatchObject({
      technicalName: 'premium',
      displayName: 'Standard SSD copy',
      mediaType: 'SSD',
      performanceTier: 'Ultra',
      isDefault: false,
      sizeLimits: profile.sizeLimits,
      targetMappings: [
        { deploymentTargetId: 'target-1', storageClassName: 'premium-rwo' },
        { deploymentTargetId: 'target-2', storageClassName: 'edge-ssd' },
      ],
    })
  })
})
