// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// The contract the fake API enforces; these checks need no browser.
import { expect, test } from '@playwright/test'
import { FakePoleApi } from './support/fakePoleApi'
import { test as fixtures } from './support/fixtures'
import { OpenApiContract } from './support/openApiContract'
import { ada } from './support/world'

const contract = new OpenApiContract()
const tenant = { id: 'tenant-a', name: 'Alpha', role: 'Owner', isDefault: true }

test('a fake response must be one the server could send', () => {
  expect(contract.checkResponse('GET', '/api/v1/tenants', 200, [tenant])).toEqual([])
  expect(
    contract.checkResponse('GET', '/api/v1/tenants', 200, [{ ...tenant, role: 'Superuser' }]),
  ).toEqual([expect.stringContaining('/0/role must be equal to one of the allowed values')])
  expect(
    contract.checkResponse('GET', '/api/v1/tenants', 200, [{ ...tenant, region: 'eu' }]),
  ).toEqual([expect.stringContaining("must NOT have additional properties 'region'")])
  expect(
    contract.checkResponse('GET', '/api/v1/tenants', 200, [{ id: 'tenant-a' }]),
  ).toContainEqual(expect.stringContaining("must have required property 'name'"))
})

test('the console may only call operations the server has', () => {
  expect(contract.checkRequest('GET', '/api/v1/tenants', undefined)).toEqual([])
  expect(contract.checkRequest('GET', '/api/v1/tenant-list', undefined)).toEqual([
    "GET /api/v1/tenant-list is not an operation of the server's OpenAPI document",
  ])
  expect(contract.checkRequest('PATCH', '/api/v1/tenants', undefined)).toHaveLength(1)
})

test('path templates match concrete paths and literal segments win', () => {
  expect(contract.operation('GET', '/api/v1/resource-groups/group-1')?.template).toBe(
    '/api/v1/resource-groups/{Id}',
  )
  expect(contract.operation('GET', '/api/v1/resource-deployments/operations')?.template).toBe(
    '/api/v1/resource-deployments/operations',
  )
})

test('error responses without a declared schema are not checked', () => {
  expect(contract.checkResponse('GET', '/api/v1/tenants', 503, { title: 'down' })).toEqual([])
})

test.describe('in the browser', () => {
  fixtures(
    'a fake answer the server could not send fails the test',
    async ({ page, contract: shared, signIn }) => {
      // A second fake takes precedence over the fixture's, so this test can inspect its failure.
      const api = new FakePoleApi(shared)
      await api.attach(page)
      api.json('GET', '/api/v1/tenants', [{ ...tenant, region: 'eu' }])
      await signIn(ada)

      await page.goto('/')
      await expect.poll(() => api.requestsTo('GET', '/api/v1/tenants').length).toBe(1)

      expect(() => api.verify()).toThrow("must NOT have additional properties 'region'")
    },
  )
})
