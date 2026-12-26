// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import '../src/index.css'
import '../src/App.css'
import '../src/shell/shell.css'
import './panel.css'
import { useState, type ReactNode } from 'react'
import type { Requirement } from '../src/data/requirements'
import { appRegistry } from '../src/modules'
import { useObservedPods } from '../src/modules/operations/useObservedPods'
import { AppContext } from '../src/shell/AppContext'
import type { AppServices, Theme } from '../src/shell/contracts'
import type { ResourcePlacement } from '../src/types'
import { postgresPermissions } from '../src/modules/postgres/permissions'
import {
  Button,
  ConfirmationDialog,
  DataTable,
  EmptyState,
  Field,
  FieldAction,
  Notice,
  RequiredFieldsNote,
  StatusBadge,
} from '../src/ui/components'
import { ChoiceCards } from '../src/ui/ChoiceCards'
import { CopyFact } from '../src/ui/CopyButton'
import { Disclosure } from '../src/ui/Disclosure'
import { GitOwnershipNotice } from '../src/ui/GitOwnershipNotice'
import { GroupOptions } from '../src/ui/GroupOptions'
import { InventorySearch, Pagination } from '../src/ui/InventoryControls'
import { Menu } from '../src/ui/Menu'
import type { ListKind, ListRead, ListState } from '../src/ui/listState'
import { PlacementSummary, ResourceStatus } from '../src/ui/PlacementSummary'
import { RequirementMessage } from '../src/ui/Requirement'
import { PageHeader } from '../src/ui/ResourcePage'
import { ResourceEndpoints } from '../src/ui/ResourceEndpoints'
import { ResourceHealth } from '../src/ui/ResourceHealth'
import { ResourceLink } from '../src/ui/ResourceLink'
import { ResourceOperations } from '../src/ui/ResourceOperations'
import { ResourceList } from '../src/ui/ResourceList'
import { RunningInstances } from '../src/ui/RunningInstances'
import { ResourceWorkspace } from '../src/ui/ResourceWorkspace'
import { TabPanel, Tabs } from '../src/ui/Tabs'
import { TenantAccessGate } from '../src/ui/TenantAccessGate'
import { alpha } from '../ui-tests/support/world'
import { sandboxResources } from './resources'
import { sandboxOptions, stateBasePath, type SandboxState } from './state'

/** The component page: the same components side by side in each theme. */
export const Themes = () => (
  <main className="sandbox-themes">
    {(['light', 'dark'] as const).map((theme) => (
      <iframe key={theme} title={`Components, ${theme}`} src={`?theme=${theme}`} />
    ))}
  </main>
)

const ignore = () => {}

const requirementStates: [label: string, state: Requirement][] = [
  ['Resource group while choices load', { kind: 'loading' }],
  ['Resource group that could not be loaded', { kind: 'failed', error: 'Try later.' }],
  ['Resource group that is missing', { kind: 'missing' }],
]

/** What the shell gives a view; `state` decides how the fake API answers the components inside. */
const services = (theme: Theme, state: Partial<SandboxState>, can: boolean): AppServices => ({
  auth: {
    userId: 'user-ada',
    isPlatformAdmin: false,
    logout: ignore,
  },
  tenant: { active: alpha, can: () => can, others: [], openPageIn: ignore },
  api: { baseUrl: stateBasePath(state), token: 'sandbox', tenantId: alpha.id },
  navigation: {
    viewId: 'overview',
    route: { kind: 'list', viewId: 'overview' },
    search: '',
    setSearch: ignore,
    href: () => '#',
    goTo: ignore,
    openResource: ignore,
    resourceHref: () => '#',
    registerUnsavedChanges: () => ignore,
  },
  theme: { value: theme, set: ignore },
  notifications: { publish: ignore },
  resourceTypes: appRegistry.resourceTypes,
})

/** The instances of the sandbox database in one state of its deployments. */
function Instances({ deployments }: { deployments: SandboxState['deployments'] }) {
  const [database] = sandboxResources({ content: 'typical', deployments }).postgres
  const pods = useObservedPods({
    placement: database.placement as ResourcePlacement,
    resourceType: 'pole/postgresql',
  })
  return <RunningInstances pods={pods} />
}

const Group = ({ title, children }: { title: string; children: ReactNode }) => (
  <section aria-label={title}>
    <h2>{title}</h2>
    {children}
  </section>
)
const State = ({ name, children }: { name: string; children: ReactNode }) => (
  <div className="sandbox-components__state">
    <h3>{name}</h3>
    {children}
  </div>
)

const service = (deployments: SandboxState['deployments']) =>
  sandboxResources({ content: 'typical', deployments }).services[0]
const git = {
  sourceId: 'source-platform',
  sourceUrl: 'https://github.com/example-organisation/platform',
  blocker: null,
  pendingRemoval: false,
  configurationApplied: false,
}
const groups = [
  { id: 'group-apps', name: 'Applications' },
  { id: 'group-data', name: 'Customer data' },
]
const databases: ListKind = {
  one: 'database',
  many: 'databases',
  purpose: 'PostgreSQL stores the data of your applications.',
  next: 'Create a database, then connect a service to it.',
  create: { label: 'New database', permission: postgresPermissions.write },
}
const answered: ListRead = {
  resource: [],
  isCurrent: true,
  isUnconfirmed: false,
  status: 'success',
  failure: '',
  refresh: ignore,
}
const down = { status: 'error', failure: 'The server did not answer in time.' } as const
const listStates: {
  name: string
  state: ListState
  read?: Partial<ListRead>
  can?: boolean
  filter?: string
}[] = [
  { name: 'nothing exists', state: 'nothing' },
  { name: 'may not create', state: 'nothing', can: false },
  { name: 'nothing matches', state: 'no-match', filter: 'bil' },
  { name: 'could not be loaded', state: 'failed', read: down },
  { name: 'loading', state: 'loading' },
  { name: 'past the last page', state: 'empty-page' },
  { name: 'rows after a failed refresh', state: 'rows', read: down },
]
const longText = 'payments-gateway-for-the-europe-west-region-'.repeat(4)

/** One frame of the component page. */
export function Components({ theme }: { theme: Theme }) {
  const [choice, setChoice] = useState('one')
  const [open, setOpen] = useState(true)
  const [tab, setTab] = useState('overview')
  const [dialog, setDialog] = useState<'ready' | 'busy' | 'disabled' | null>(null)
  const [pageNumber, setPageNumber] = useState(2)
  const [pageSize, setPageSize] = useState(20)
  const within = (state: Partial<SandboxState>, children: ReactNode, can = true) => (
    <AppContext.Provider value={services(theme, state, can)}>{children}</AppContext.Provider>
  )
  return within(
    {},
    <main className="sandbox-components">
      <h1>Shared components, {theme}</h1>
      <Group title="Button">
        {(['default', 'primary', 'danger', 'link'] as const).map((variant) => (
          <State key={variant} name={variant}>
            <div className="row-actions">
              <Button variant={variant}>Save changes</Button>
              <Button variant={variant} disabled>
                Disabled
              </Button>
            </div>
          </State>
        ))}
      </Group>
      <Group title="Status badge">
        <div className="row-actions">
          {(['neutral', 'done', 'info', 'success', 'warning', 'danger'] as const).map((tone) => (
            <StatusBadge key={tone} tone={tone}>
              {tone}
            </StatusBadge>
          ))}
        </div>
      </Group>
      <Group title="Notice">
        {(['info', 'success', 'warning', 'error'] as const).map((tone) => (
          <Notice key={tone} tone={tone}>
            A notice with the {tone} tone.
          </Notice>
        ))}
        <Notice>{longText}</Notice>
      </Group>
      <Group title="Git ownership">
        <GitOwnershipNotice status={{ ...git, configurationApplied: true }} />
        <GitOwnershipNotice status={{ ...git, blocker: 'DependencyMissing' }} />
        <GitOwnershipNotice status={{ ...git, pendingRemoval: true }} />
      </Group>
      <Group title="Empty state">
        <EmptyState title="No web services yet.">
          <Button>Create web service</Button>
        </EmptyState>
        <EmptyState title="Unable to load web services." error>
          The API is unavailable.
        </EmptyState>
      </Group>
      <Group title="List">
        {listStates.map(({ name, state, read, can = true, ...list }) => (
          <State key={name} name={name}>
            {within(
              {},
              <ResourceList
                kind={databases}
                state={state}
                read={{ ...answered, ...read }}
                items={state === 'rows' ? groups : []}
                create={{ href: '#' }}
                onClearFilters={ignore}
                onFirstPage={ignore}
                table={{
                  label: name,
                  itemKey: (item) => item.id,
                  columns: [
                    { id: 'name', label: 'Name', render: (item) => item.name },
                    { id: 'id', label: 'Group', render: (item) => item.id },
                  ],
                }}
                {...list}
              />,
              can,
            )}
          </State>
        ))}
      </Group>
      <Group title="Field">
        <RequiredFieldsNote />
        <Field label="Name" required hint="Lowercase letters, digits and hyphens.">
          <input className="field__control" defaultValue="checkout" />
        </Field>
        <State name="row with a button">
          <div className="form-grid">
            <Field label="Domain" hint="A hint does not move the other controls.">
              <input className="field__control" defaultValue="example.test" />
            </Field>
            <FieldAction>
              <Button variant="primary">Add</Button>
            </FieldAction>
          </div>
        </State>
        <Field label="Disabled">
          <input className="field__control" defaultValue="checkout" disabled />
        </Field>
        <Field label="Invalid">
          <input className="field__control" defaultValue="Check out" aria-invalid />
        </Field>
        <Field label="Description">
          <textarea className="field__control" defaultValue={longText} />
        </Field>
        <Field label="Resource group">
          <select className="field__control">
            <GroupOptions groups={groups} selected="group-apps" state={{ kind: 'ready' }} />
          </select>
        </Field>
        {requirementStates.map(([label, state]) => (
          <Field
            key={label}
            label={label}
            required
            note={
              <RequirementMessage
                state={state}
                plural="Resource groups"
                singular="resource group"
                missing="This tenant has no resource group yet. A tenant administrator can create one."
              />
            }
          >
            <select className="field__control">
              <GroupOptions groups={[]} selected="" state={state} />
            </select>
          </Field>
        ))}
        <Field label="Resource group that is no longer available">
          <select className="field__control" defaultValue="group-gone">
            <GroupOptions groups={groups} selected="group-gone" state={{ kind: 'gone' }} />
          </select>
        </Field>
      </Group>
      <Group title="Table and inventory controls">
        <InventorySearch search="check" placeholder="Name" onSearch={ignore} />
        <DataTable
          label="Services"
          items={[
            { id: 'a', name: 'checkout', status: 'Applied' },
            { id: 'b', name: longText, status: 'Failed' },
          ]}
          itemKey={(item) => item.id}
          selectedKey="a"
          columns={[
            {
              id: 'name',
              label: 'Name',
              render: (item) => (
                <ResourceLink href="#" onNavigate={ignore}>
                  {item.name}
                </ResourceLink>
              ),
            },
            { id: 'status', label: 'Status', render: (item) => item.status },
          ]}
        />
        <Pagination
          label="Services"
          page={{ totalCount: 63, pageNumber, pageSize }}
          pageNumber={pageNumber}
          pageSize={pageSize}
          onPage={setPageNumber}
          onPageSize={setPageSize}
        />
      </Group>
      <Group title="Page header">
        <PageHeader
          parent={{ label: 'Services', href: '#' }}
          title="checkout"
          status={
            <ResourceStatus
              lifecycle="Deleting"
              placement={service('progressing').placement as ResourcePlacement}
            />
          }
          actions={<Button>Refresh</Button>}
        >
          One line about the page.
        </PageHeader>
      </Group>
      <Group title="Choices and details">
        <ChoiceCards
          label="Reliability"
          value={choice}
          onChange={setChoice}
          choices={[
            {
              value: 'one',
              title: 'One instance',
              description: 'For development.',
              detail: '1 instance',
            },
            {
              value: 'high',
              title: 'High availability',
              description: longText,
              detail: '3 instances',
            },
          ]}
        />
        <Disclosure title="More settings" open={open} onToggle={setOpen}>
          <dl className="web-service-facts">
            <CopyFact name="Host" value="orders.customer-data.svc.cluster.local" />
            <CopyFact name="Port" value="5432" />
          </dl>
        </Disclosure>
      </Group>
      <Group title="Menu">
        <Menu
          label="Example menu"
          trigger="Open the menu"
          groups={[
            {
              label: 'A choice',
              items: ['First', 'Second'].map((label) => ({
                id: label,
                label,
                detail: 'With a detail',
                checked: label === 'First',
                onSelect: ignore,
              })),
            },
            {
              items: [
                { id: 'action', label: 'An action', onSelect: ignore },
                { id: 'delete', label: 'Delete', danger: true, onSelect: ignore },
              ],
            },
          ]}
        />
      </Group>
      <Group title="Tabs">
        {(['workspace', 'section'] as const).map((variant) => (
          <State key={variant} name={variant}>
            <Tabs
              id={`tabs-${variant}`}
              label={`Tabs, ${variant}`}
              variant={variant}
              activeId={tab}
              onSelect={setTab}
              tabs={[
                { id: 'overview', label: 'Overview' },
                { id: 'changed', label: 'Unsaved', dirty: true, onClose: ignore },
                { id: 'closable', label: 'Closable', onClose: ignore },
              ]}
            />
            {['overview', 'changed', 'closable'].map((id) => (
              <TabPanel key={id} id={`tabs-${variant}`} tabId={id} activeId={tab}>
                Content of {id}
              </TabPanel>
            ))}
          </State>
        ))}
      </Group>
      <Group title="Confirmation dialog">
        <div className="row-actions">
          {(['ready', 'busy', 'disabled'] as const).map((state) => (
            <Button key={state} onClick={() => setDialog(state)}>
              Open: {state}
            </Button>
          ))}
        </div>
        {dialog && (
          <ConfirmationDialog
            title="Delete checkout?"
            confirmLabel="Delete"
            busy={dialog === 'busy'}
            confirmDisabled={dialog === 'disabled'}
            onCancel={() => setDialog(null)}
            onConfirm={() => setDialog(null)}
          >
            <p>This removes the service and its deployments.</p>
            {dialog === 'busy' && (
              <Button onClick={() => setDialog(null)}>Close the example</Button>
            )}
          </ConfirmationDialog>
        )}
      </Group>
      <Group title="Deployment, health and operations">
        {sandboxOptions.deployments
          .filter((value) => value !== 'mixed')
          .map((deployments) => {
            const item = service(deployments)
            const placements = [item.placement] as ResourcePlacement[]
            return (
              <State key={deployments} name={deployments}>
                {within(
                  { deployments },
                  <>
                    <PlacementSummary placement={placements[0]} targetName="Primary cluster" />
                    <Instances deployments={deployments} />
                    <ResourceHealth
                      placements={placements}
                      active
                      targetNames={{ 'target-1': 'Primary cluster' }}
                      resourceType="pole/web-service"
                    />
                    <ResourceOperations
                      filter={{ resourceType: 'pole/web-service', resourceId: item.id }}
                      onRetry={() => Promise.resolve()}
                    />
                  </>,
                )}
              </State>
            )
          })}
        <State name="API unavailable">
          {within(
            { api: 'failing' },
            <>
              <ResourceHealth
                placements={[service('healthy').placement] as ResourcePlacement[]}
                active
              />
              <ResourceOperations filter={{ resourceType: 'pole/web-service' }} />
            </>,
          )}
        </State>
      </Group>
      <Group title="Connection endpoints">
        <State name="published">
          <ResourceEndpoints resourceType="pole/web-service" resourceId="svc-checkout" />
        </State>
        <State name="API unavailable">
          {within(
            { api: 'failing' },
            <ResourceEndpoints resourceType="pole/web-service" resourceId="svc-checkout" />,
          )}
        </State>
      </Group>
      <Group title="Access and workspace">
        <State name="no access">
          {within(
            {},
            <TenantAccessGate title="Members" permission={postgresPermissions.write}>
              Hidden
            </TenantAccessGate>,
            false,
          )}
        </State>
        <State name="workspace">
          <ResourceWorkspace
            id="sandbox-example"
            label="databases"
            newLabel="New database"
            sections={['overview']}
            defaultSection="overview"
            createPermission={postgresPermissions.write}
            Catalog={ExampleCatalog}
            Create={ExampleCatalog}
            Resource={ExampleCatalog}
          />
        </State>
      </Group>
    </main>,
  )
}

const ExampleCatalog = () => <EmptyState title="The catalog of a resource type." />
