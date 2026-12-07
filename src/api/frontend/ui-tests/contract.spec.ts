// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// The contract the fake API enforces; these checks need no browser.
import { expect, test } from '@playwright/test'
import { FakePoleApi } from './support/fakePoleApi'
import { test as fixtures } from './support/fixtures'
import { OpenApiContract } from './support/openApiContract'
import { ada } from './support/world'
import { placement } from './support/resources'

const contract = new OpenApiContract()
const headers = { 'x-pole-tenant-id': 'tenant-a' }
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
  expect(contract.checkRequest({ method: 'GET', path: '/api/v1/tenants', headers })).toEqual([])
  expect(contract.checkRequest({ method: 'GET', path: '/api/v1/tenant-list', headers })).toEqual([
    "GET /api/v1/tenant-list is not an operation of the server's OpenAPI document",
  ])
  expect(contract.checkRequest({ method: 'PATCH', path: '/api/v1/tenants', headers })).toHaveLength(
    1,
  )
})

test('requests carry the headers and query parameters the server reads', () => {
  const sources = { method: 'GET', path: '/api/v1/gitops/sources' }
  expect(
    contract.checkRequest({
      ...sources,
      headers,
      query: new URLSearchParams('page=2&PAGESIZE=20'),
    }),
  ).toEqual([])
  expect(contract.checkRequest({ ...sources, headers: {} })).toEqual([
    'The request to GET /api/v1/gitops/sources lacks the required header X-Pole-Tenant-ID',
  ])
  expect(
    contract.checkRequest({ ...sources, headers, query: new URLSearchParams('pageNumber=2') }),
  ).toEqual([
    "The request to GET /api/v1/gitops/sources sends the query parameter 'pageNumber', which the server ignores",
  ])
  expect(
    contract.checkRequest({ ...sources, headers, query: new URLSearchParams('page=two') }),
  ).toEqual([expect.stringContaining("query parameter 'page'")])
})

test('a nullable enum accepts null and its values but nothing else', () => {
  const jobs = (phase: unknown) => ({
    items: [
      {
        id: 'build-1',
        configurationId: 'config-1',
        sourceRepositoryId: 'source-1',
        webServiceId: 'svc',
        branch: 'main',
        commitSha: 'c'.repeat(40),
        recipe: { dockerfile: 'FROM scratch' },
        state: {
          status: 'Succeeded',
          phase,
          startedAtUtc: '2026-11-01T09:00:00Z',
          completedAtUtc: null,
          imageReference: null,
          imageDigest: null,
          releaseId: null,
          failureCode: null,
          failureMessage: null,
        },
        createdAtUtc: '2026-11-01T09:00:00Z',
        updatedAtUtc: '2026-11-01T09:00:00Z',
      },
    ],
    totalCount: 1,
    pageNumber: 1,
    pageSize: 20,
  })
  const check = (phase: unknown) =>
    contract.checkResponse('GET', '/api/v1/source-build-jobs', 200, jobs(phase))
  expect(check(null)).toEqual([])
  expect(check('Building')).toEqual([])
  expect(check('Sleeping')).not.toEqual([])
})

test('an F# option object rejects properties the server does not send', () => {
  const cluster = (gitOps: unknown) => ({
    id: 'pg',
    name: 'pg',
    groupId: 'group',
    revision: 1,
    lifecycle: 'Active',
    spec: { instances: 1, storage: 10, storageProfileId: 'standard', version: 17 },
    placement: placement('pg', { defaultIsolationScopeId: 'group-default' }),
    gitOps,
  })
  const check = (gitOps: unknown) =>
    contract.checkResponse('GET', '/api/v1/postgres/pg', 200, cluster(gitOps))
  expect(check(null)).toEqual([])
  const status = {
    sourceId: 's',
    sourceUrl: 'https://example.com/repo.git',
    blocker: null,
    pendingRemoval: false,
    configurationApplied: true,
  }
  expect(check(status)).toEqual([])
  expect(check({ ...status, extra: true })).not.toEqual([])
})

test('boolean query parameters are read as the server binds them', () => {
  const targets = { method: 'GET', path: '/api/v1/deployment-targets/available', headers }
  const query = (value: string) =>
    new URLSearchParams(`resourceType=pole%2Fweb-service&requiresPublicIngress=${value}`)
  expect(contract.checkRequest({ ...targets, query: query('false') })).toEqual([])
  expect(contract.checkRequest({ ...targets, query: query('maybe') })).toEqual([
    expect.stringContaining("query parameter 'requiresPublicIngress'"),
  ])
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
