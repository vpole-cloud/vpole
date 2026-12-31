// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useEffect } from 'react'
import { readListQuery } from '../../data/listQuery'
import { useAppServices } from '../../shell/AppContext'
import { createId } from '../../shell/resourceIds'
import { StatusBadge } from '../../ui/components'
import { Pagination } from '../../ui/InventoryControls'
import { listState, showsListTools } from '../../ui/listState'
import { ResourceList } from '../../ui/ResourceList'
import { PageHeader } from '../../ui/ResourcePage'
import { accessCount, describeSize, describeTypes } from './model'
import { computeProfileList, computeProfiles } from './pages'
import { useComputeProfilePage } from './useComputeProfiles'

export function ComputeProfileListPage() {
  const { navigation } = useAppServices()
  const { pageNumber, pageSize } = readListQuery(navigation.search, 20)
  const read = useComputeProfilePage(pageNumber, pageSize)
  const items = read.resource?.items ?? []
  const total = read.resource?.totalCount ?? 0
  const show = (values: { page: number; pageSize?: number }, replace = false) =>
    navigation.setSearch(
      new URLSearchParams({
        page: String(values.page),
        pageSize: String(values.pageSize ?? pageSize),
      }),
      { replace },
    )
  const lastPage = Math.max(1, Math.ceil(total / pageSize))
  const beyond = read.status === 'success' && read.isCurrent && pageNumber > lastPage
  useEffect(() => {
    if (beyond) show({ page: lastPage }, true)
  })
  const state = listState(read, items.length, { laterPage: pageNumber > 1, total })
  const createHref = navigation.href(computeProfiles, createId)
  return (
    <div className="page">
      <PageHeader
        title="Compute profiles"
        actions={
          showsListTools(state, read) && (
            <a className="button button--primary" href={createHref}>
              {computeProfileList.create.label}
            </a>
          )
        }
      >
        {/* The message of an empty list says the same. */}
        {state !== 'nothing' && 'The sizes that people choose from when they create something.'}
      </PageHeader>
      <ResourceList
        kind={computeProfileList}
        state={state}
        read={read}
        items={items}
        onFirstPage={() => show({ page: 1 })}
        create={{ href: createHref }}
        table={{
          label: 'Compute profiles',
          itemKey: (profile) => profile.id,
          rowTestId: (profile) => `resource-row-${profile.id}`,
          columns: [
            {
              id: 'name',
              label: 'Name',
              render: (profile) => {
                const size = describeSize(profile.resources)
                return (
                  <>
                    <a href={navigation.href(computeProfiles, profile.id)}>{profile.displayName}</a>
                    {profile.isDefault && (
                      <>
                        {' '}
                        <StatusBadge>· Default</StatusBadge>
                      </>
                    )}
                    {!profile.isEnabled && (
                      <>
                        {' '}
                        <StatusBadge>· Turned off</StatusBadge>
                      </>
                    )}
                    <small className="narrow-only">
                      {size.cpuRange}, {size.memoryRange}
                    </small>
                  </>
                )
              },
            },
            {
              id: 'cpu',
              label: 'CPU',
              wideOnly: true,
              render: (profile) => describeSize(profile.resources).cpuRange,
            },
            {
              id: 'memory',
              label: 'Memory',
              wideOnly: true,
              render: (profile) => describeSize(profile.resources).memoryRange,
            },
            {
              id: 'types',
              label: 'For',
              wideOnly: true,
              render: (profile) => describeTypes(profile.allowedResourceTypes),
            },
            {
              id: 'tenants',
              label: 'Tenants',
              render: (profile) => accessCount(profile.tenantAccess),
            },
          ],
        }}
      />
      {state === 'rows' && (
        <p className="panel__meta">
          The first number is reserved for an instance, the second is its maximum.
        </p>
      )}
      {total > pageSize && (
        <Pagination
          label="Profiles"
          page={read.resource}
          pageNumber={pageNumber}
          pageSize={pageSize}
          onPage={(page) => show({ page })}
          onPageSize={(size) => show({ page: 1, pageSize: size })}
        />
      )}
    </div>
  )
}
