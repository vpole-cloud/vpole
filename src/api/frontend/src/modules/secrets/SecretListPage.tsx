// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { fetchSecrets } from '../../api'
import { useResourceGroupChoices } from '../../hooks/useResourceGroupChoices'
import { useAppServices } from '../../shell/AppContext'
import { inAnyGroup } from '../../shell/permissions'
import type { SecretMetadata } from '../../types'
import { Button, StatusBadge } from '../../ui/components'
import { listState, mayCreate, showsListTools, type ListKind } from '../../ui/listState'
import { ResourceList } from '../../ui/ResourceList'
import { PageHeader } from '../../ui/ResourcePage'
import { deliveryWords } from './delivery'
import { secretList, secretType } from './pages'
import { secretPermissions } from './permissions'
import { useSecretQuery } from './queries'

const secrets = {
  one: 'secret',
  many: 'secrets',
  purpose: 'A secret keeps passwords and keys out of the configuration of services.',
  read: secretPermissions.read,
  create: { label: 'New secret', permission: secretPermissions.write, context: inAnyGroup },
} satisfies ListKind

export function SecretListPage() {
  const { api, tenant, navigation } = useAppServices()
  // The address holds the cursor of every page up to this one, so "Previous page" needs no memory.
  const cursors = new URLSearchParams(navigation.search).getAll('after')
  const cursor = cursors.at(-1)
  const open = (next: string[]) => {
    const params = new URLSearchParams(navigation.search)
    params.delete('after')
    for (const value of next) params.append('after', value)
    navigation.setSearch(params)
  }
  const list = useSecretQuery(
    ['secrets', 'inventory', cursor],
    (token, signal) => fetchSecrets(api.baseUrl, cursor, token, api.tenantId, signal),
    { interval: 60000 },
  )
  const groups = useResourceGroupChoices({
    apiBaseUrl: api.baseUrl,
    tenantId: api.tenantId,
    token: api.token,
    enabled: Boolean(tenant.active),
  })
  const laterPage = cursors.length > 0
  const nextCursor = list.resource?.nextCursor
  const state = listState(list, list.resource?.items.length ?? 0, { laterPage })
  const createHref = navigation.href('secrets', 'create')
  return (
    <div className="page">
      <PageHeader
        title={secretList}
        actions={
          showsListTools(state, list, laterPage) &&
          mayCreate(tenant, secrets) && (
            <a className="button button--primary" href={createHref}>
              {secrets.create.label}
            </a>
          )
        }
      >
        Passwords and keys for your services. Stored values cannot be read back.
      </PageHeader>
      <ResourceList
        kind={secrets}
        state={state}
        read={list}
        items={list.resource?.items}
        create={{ href: createHref }}
        onFirstPage={() => open([])}
        table={{
          label: 'Secrets',
          itemKey: (secret) => secret.id,
          rowTestId: (secret) => `resource-row-${secret.id}`,
          columns: [
            {
              id: 'name',
              label: 'Secret',
              render: (secret) => (
                <>
                  <span className="name-with-status">
                    <a
                      href={navigation.resourceHref({
                        resourceTypeId: secretType,
                        resourceId: secret.id,
                      })}
                    >
                      {secret.name}
                    </a>
                    {Boolean(secret.missingValueKeys?.length) && (
                      <StatusBadge tone={deliveryWords.missing.tone}>
                        {deliveryWords.missing.label}
                      </StatusBadge>
                    )}
                  </span>
                  {secret.purpose && <p className="field__hint">{secret.purpose}</p>}
                </>
              ),
            },
            { id: 'keys', label: 'Keys', render: (secret) => secret.keyNames.join(', ') },
            {
              id: 'group',
              label: 'Resource group',
              render: ({ resourceGroupId }) => (
                <a
                  href={navigation.resourceHref({
                    resourceTypeId: 'pole/resource-group',
                    resourceId: resourceGroupId,
                  })}
                >
                  {groups.items.find((group) => group.id === resourceGroupId)?.name ??
                    (groups.isInitialLoading ? 'Loading…' : resourceGroupId)}
                </a>
              ),
            },
            {
              id: 'manager',
              label: 'Managed by',
              render: (secret) => <SecretManager secret={secret} />,
            },
          ],
        }}
      />
      {(laterPage || (state === 'rows' && nextCursor)) && (
        <nav className="row-actions" aria-label="Pages of secrets">
          <Button disabled={!laterPage} onClick={() => open(cursors.slice(0, -1))}>
            Previous page
          </Button>
          <span>Page {cursors.length + 1}</span>
          <Button
            disabled={!nextCursor || list.status === 'error'}
            onClick={() => nextCursor && open([...cursors, nextCursor])}
          >
            Next page
          </Button>
        </nav>
      )}
    </div>
  )
}

/** Who changes the Secret, when that is not its reader. */
function SecretManager({ secret: { managedBy, gitOps } }: { secret: SecretMetadata }) {
  const { navigation, resourceTypes } = useAppServices()
  if (managedBy)
    return (
      <a
        href={navigation.resourceHref({
          resourceTypeId: managedBy.resourceType,
          resourceId: managedBy.resourceId,
        })}
      >
        {resourceTypes.find((type) => type.id === managedBy.resourceType)?.label ??
          'Another resource'}
      </a>
    )
  return gitOps ? 'Git' : '—'
}
