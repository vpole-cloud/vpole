// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import { fetchSecrets } from '../../api'
import { useSecretQuery } from './queries'
import { useAppServices } from '../../shell/AppContext'
import { Button, StatusBadge } from '../../ui/components'
import { listState, mayCreate, showsListTools, type ListKind } from '../../ui/listState'
import { ResourceList } from '../../ui/ResourceList'
import { ResourceWorkspace, type WorkspaceActions } from '../../ui/ResourceWorkspace'
import { NewSecretView } from './SecretCreate'
import { SecretResourceView } from './SecretResourceView'
import { secretSections, type SecretSection } from './workspaceState'
import { inAnyGroup } from '../../shell/permissions'
import { secretPermissions } from './permissions'

const secrets = {
  one: 'secret',
  many: 'secrets',
  purpose: 'A secret keeps passwords and keys out of the configuration of services.',
  read: secretPermissions.read,
  create: { label: 'New secret', permission: secretPermissions.write, context: inAnyGroup },
} satisfies ListKind

export function SecretsView() {
  return (
    <ResourceWorkspace
      id="secrets"
      label="Secrets"
      newLabel={secrets.create.label}
      sections={secretSections}
      defaultSection="overview"
      Catalog={SecretCatalog}
      Create={NewSecretView}
      Resource={SecretResourceView}
      createPermission={secretPermissions.write}
    />
  )
}

function SecretCatalog({
  active,
  actions,
}: {
  active: boolean
  actions: WorkspaceActions<SecretSection>
}) {
  const { api, tenant, navigation } = useAppServices()
  const [cursors, setCursors] = useState<(string | undefined)[]>([undefined])
  const cursor = cursors.at(-1)
  const list = useSecretQuery(
    ['secrets', 'inventory', cursor],
    (token, signal) => fetchSecrets(api.baseUrl, cursor, token, api.tenantId, signal),
    { active },
  )
  const laterPage = cursors.length > 1
  const state = listState(list, list.resource?.items.length ?? 0, { laterPage })
  const tools = showsListTools(state, list, laterPage)
  return (
    <section className="panel">
      <header className="ui-page-header">
        <div>
          <p className="ui-page-eyebrow">Security</p>
          <h1>Secrets</h1>
          <p>
            Encrypted values, resource bindings and deployment projections. Values cannot be read
            back.
          </p>
        </div>
        <div className="row-actions">
          <Button onClick={() => void list.refresh()} disabled={list.status === 'loading'}>
            Refresh Secrets
          </Button>
          {tools && mayCreate(tenant, secrets) && (
            <Button variant="primary" onClick={() => actions.open('create')}>
              {secrets.create.label}
            </Button>
          )}
        </div>
      </header>
      <ResourceList
        kind={secrets}
        state={state}
        read={list}
        items={list.resource?.items}
        onFirstPage={() => setCursors([undefined])}
        create={{ onClick: () => actions.open('create') }}
        table={{
          label: 'Secrets',
          itemKey: (item) => item.id,
          rowTestId: (item) => `resource-row-${item.id}`,
          columns: [
            {
              id: 'name',
              label: 'Secret',
              render: (item) => (
                <a
                  href={navigation.resourceHref({
                    resourceTypeId: 'pole/secret',
                    resourceId: item.id,
                  })}
                  onClick={(event) => {
                    if (!event.ctrlKey && !event.metaKey && !event.shiftKey && event.button === 0) {
                      event.preventDefault()
                      actions.loaded(item.id, item.name)
                      actions.open(item.id)
                    }
                  }}
                >
                  {item.name}
                </a>
              ),
            },
            { id: 'purpose', label: 'Purpose', render: (item) => item.purpose || '—' },
            { id: 'keys', label: 'Keys', render: (item) => item.keyNames.join(', ') },
            { id: 'version', label: 'Version', render: (item) => item.currentVersion },
            {
              id: 'owner',
              label: 'Management',
              render: (item) => (
                <StatusBadge>{item.managedBy ? 'Provider managed' : 'Tenant managed'}</StatusBadge>
              ),
            },
          ],
        }}
      />
      {(state === 'rows' || laterPage) && (
        <div className="row-actions" aria-label="Secret pages">
          <Button
            disabled={cursors.length === 1 || list.status === 'loading'}
            onClick={() => setCursors((items) => items.slice(0, -1))}
          >
            Previous page
          </Button>
          <span>Page {cursors.length}</span>
          <Button
            disabled={!list.resource?.nextCursor || list.status !== 'success'}
            onClick={() => setCursors((items) => [...items, list.resource!.nextCursor!])}
          >
            Next page
          </Button>
        </div>
      )}
    </section>
  )
}
