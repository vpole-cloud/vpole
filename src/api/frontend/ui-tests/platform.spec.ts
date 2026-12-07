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
      mediaType: 'Hdd',
      performanceTier: 'Archive',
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
