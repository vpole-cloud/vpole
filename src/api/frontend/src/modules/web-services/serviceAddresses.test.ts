// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { expect, it } from 'vitest'
import type { TenantDomainZone, WebService } from '../../types'
import type { ChangeRelease, WebServiceChange } from './changeTypes'
import { addressState, editedAddress, emptyAddress, isAddressName } from './serviceAddresses'

const zone = (id: string) => ({ id, domain: `${id}.example.com` }) as TenantDomainZone

it('suggests the only zone and a technical name of the address, until the reader chooses', () => {
  const typed = { ...emptyAddress, name: ' Shop.EU ' }
  expect(editedAddress(typed, [zone('main')])).toMatchObject({
    name: 'shop.eu',
    zoneId: 'main',
    hostname: 'shop.eu.main.example.com',
    technicalName: 'shop-eu-main-example-com',
  })
  expect(editedAddress(typed, [zone('main'), zone('other')])).toMatchObject({
    zoneId: '',
    hostname: '',
    technicalName: '',
  })
  expect(
    editedAddress({ ...typed, name: '@', technicalName: 'root' }, [zone('main')]),
  ).toMatchObject({ hostname: 'main.example.com', technicalName: 'root' })
})

it('does not keep a zone that is gone', () => {
  const draft = { ...emptyAddress, name: 'shop', zoneId: 'gone' }
  expect(editedAddress(draft, [zone('main')])).toMatchObject({ zone: undefined, hostname: '' })
})

it.each([
  ['shop', true],
  ['1.shop', true],
  ['@', true],
  ['', false],
  ['.shop', false],
  ['shop.', false],
  ['bad_name', false],
  ['-shop', false],
  ['*.shop', false],
  ['@.shop', false],
  ['a'.repeat(64), false],
])('knows whether %s can be a name', (name, valid) => {
  expect(isAddressName(name)).toBe(valid)
})

const service = (placement: object, lifecycle = 'Active') =>
  ({
    lifecycle,
    exposure: { mode: 'Public' },
    placement: {
      desiredOperation: 'Apply',
      status: 'Reconciling',
      desiredGeneration: 3,
      observedGeneration: 2,
      failedAttempts: 0,
      retryable: false,
      ...placement,
    },
  }) as WebService
const page = (
  releases: [ChangeRelease['outcome'], string][],
  nextCursor: string | null = null,
) => ({
  items: releases.map(
    ([outcome, requestedAtUtc]) => ({ release: { outcome, requestedAtUtc } }) as WebServiceChange,
  ),
  nextCursor,
})
const old = { createdAtUtc: '2026-01-01T10:00:00Z' }
const added = { createdAtUtc: '2026-01-02T10:00:00Z' }
const rollout = page([
  ['Pending', '2026-01-02T10:00:00.004Z'],
  ['Succeeded', '2026-01-01T10:00:00.004Z'],
])

it('says that an address of the last successful release works while a newer one is set up', () => {
  expect(addressState(old, service({}), rollout)?.label).toBe('Set up')
  expect(addressState(added, service({}), rollout)?.label).toBe('Being set up')
  expect(addressState(added, service({ observedGeneration: 3 }), null)?.label).toBe('Set up')
})

it('says which address a failed release did not bring', () => {
  const failed = service({ status: 'Failed' })
  expect(addressState(old, failed, rollout)?.label).toBe('Set up')
  expect(addressState(added, failed, rollout)?.label).toBe('Not set up')
})

it('does not call an address of a private service set up, whatever its release came to', () => {
  const own = (placement: object) => ({
    ...service(placement),
    exposure: { ...service({}).exposure, mode: 'Private' as const },
  })
  for (const placement of [{}, { status: 'Failed' }, { observedGeneration: 3 }])
    expect(addressState(old, own(placement), rollout)?.label).toBe('Being removed')
})

it('says nothing that it does not know', () => {
  const pending = page([['Pending', added.createdAtUtc]], 'more')
  expect(addressState(old, service({}), null)).toBeNull()
  expect(addressState(old, service({}), pending)).toBeNull()
  expect(addressState(added, service({}), { ...pending, nextCursor: null })?.label).toBe(
    'Being set up',
  )
  expect(addressState(old, service({ desiredOperation: 'Delete' }), rollout)).toBeNull()
  expect(addressState(added, service({}, 'AwaitingFirstArtifact'), null)?.label).toBe(
    'Waits for the first build',
  )
})
