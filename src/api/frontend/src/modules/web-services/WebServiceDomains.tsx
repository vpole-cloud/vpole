// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useEffect, useRef, useState, type ReactNode } from 'react'
import {
  addWebServiceHostnameBinding,
  ApiError,
  deleteWebServiceHostnameBinding,
  fetchDomainZones,
  fetchWebServiceHostnameBindings,
} from '../../api'
import { canEditDesiredConfiguration } from '../../data/gitOps'
import { useApiScope } from '../../data/useApiScope'
import { useCluster } from '../../data/useCluster'
import { useVisibleRefresh } from '../../hooks/useVisibleRefresh'
import { useAppServices } from '../../shell/AppContext'
import { accessDenied } from '../../shell/permissions'
import type { HostnameBinding, WebService } from '../../types'
import { Button, ConfirmationDialog, Field, Notice, StatusBadge } from '../../ui/components'
import { SettingsSection } from '../../ui/Settings'
import { domainPermissions } from '../domains/permissions'
import { domainInterests } from '../domains/realtime'
import { deploymentStatus, isUnsettled } from '../operations/deploymentStatus'
import { fetchWebServiceChanges } from './changesApi'
import { invalidateWebServiceState } from './invalidate'
import { isTechnicalName, technicalNameRule } from './newService'
import { webServicePermissions } from './permissions'
import {
  addressState,
  editedAddress,
  emptyAddress,
  isAddressName,
  zonesForAddresses,
  type AddressDraft,
} from './serviceAddresses'
import { useWebServiceMutation } from './useWebServiceMutation'
import { useWebServiceQuery } from './useWebServiceQuery'

const nameCodes = ['domains.hostname.already-bound', 'domains.hostname.invalid-name']
const technicalNameCodes = ['domains.hostname.name-conflict']

/** The public addresses of a service. Each one is saved on its own and not with the settings around it. */
export function WebServiceDomains({
  service,
  listens,
  active,
  onDirtyChange,
  onChanged,
}: {
  service: WebService
  /** Whether the service has ports, also when the reader has not saved that yet. */
  listens: boolean
  active: boolean
  onDirtyChange: (dirty: boolean) => void
  onChanged: () => Promise<unknown>
}) {
  const { api, tenant, navigation, notifications } = useAppServices()
  const scope = useApiScope(api)
  const { credential, isCurrent } = scope
  const { id, name: serviceName, lifecycle, placement, resourceGroupId } = service
  const canWrite = tenant.can(webServicePermissions.write, { resourceGroupId })
  const mayChange =
    canEditDesiredConfiguration(canWrite, service.gitOps) &&
    (lifecycle === 'AwaitingFirstArtifact' ||
      (lifecycle === 'Active' && placement?.desiredOperation === 'Apply'))

  const zonesDenied = accessDenied(tenant, domainPermissions.read)
  const zones = useWebServiceQuery(
    ['domains', 'zones'],
    (signal) => fetchDomainZones(api.baseUrl, credential(), api.tenantId, signal),
    { active, enabled: !zonesDenied, realtime: domainInterests(api.tenantId) },
  )
  // It also answers during a pause, when an existing service still gets a new address.
  const cluster = useCluster(active && mayChange)
  const addresses = useWebServiceQuery(
    ['web-services', 'hostnames', id],
    (signal) =>
      fetchWebServiceHostnameBindings(api.baseUrl, id, credential(), api.tenantId, signal),
    // Domain hints need a tenant-wide role, so a member of selected groups only polls.
    { active, interval: 20000, realtime: domainInterests(api.tenantId) },
  )
  const unsettled = Boolean(placement && isUnsettled(placement))
  useVisibleRefresh(active && unsettled, addresses.refresh, 2500, domainInterests(api.tenantId))
  // The first page of Deployments says which addresses the last successful release has.
  const changes = useWebServiceQuery(
    ['web-services', 'changes', id, null],
    (signal) =>
      fetchWebServiceChanges(api.baseUrl, id, undefined, credential(), api.tenantId, signal),
    {
      active,
      enabled:
        lifecycle === 'Active' &&
        placement !== null &&
        deploymentStatus(placement).label !== 'Deployed',
      interval: 20000,
      realtime: [{ topic: 'web-services', tenantId: api.tenantId, resourceId: id }],
      resourceGroupId,
    },
  )

  // Two, because an address can leave the list with the question about it: its refusal must not end up in the form.
  const adding = useWebServiceMutation(`domains:${id}`, mayChange)
  const removal = useWebServiceMutation(`domains:remove:${id}`, mayChange)
  const busy = adding.busy || removal.busy
  const [draft, setDraft] = useState<AddressDraft | null>(null)
  const [tried, setTried] = useState(false)
  // Without the permission nobody could add or discard the draft.
  if (!mayChange && draft) setDraft(null)
  const dirty = Boolean(draft && (draft.name || draft.zoneId || draft.technicalName))
  useEffect(() => {
    onDirtyChange(dirty)
    return () => onDirtyChange(false)
  }, [dirty, onDirtyChange])
  const [removingId, setRemovingId] = useState<string | null>(null)
  const addButton = useRef<HTMLButtonElement>(null)
  // A form and a row take the focus with them. The button gets it as soon as it can be pressed again.
  const lostFocus = useRef(false)
  useEffect(() => {
    if (!lostFocus.current || !addButton.current || addButton.current.disabled) return
    lostFocus.current = false
    if (document.activeElement === document.body) addButton.current.focus()
  })

  const listed = addresses.resource ?? []
  // Always from the list, so the question is about what the reader sees now.
  const removing = mayChange ? listed.find((address) => address.id === removingId) : undefined
  const removable = (address: HostnameBinding) =>
    address.kind === 'custom' && canEditDesiredConfiguration(mayChange, address.gitOps)
  const choices = zonesForAddresses(zones.resource ?? [])
  const canReserve = tenant.can(domainPermissions.write)
  const zonesPage = <a href={navigation.href('domains', 'create')}>Reserve a zone</a>
  const obstacle = !listens ? (
    'This service has no ports, so it cannot have an address.'
  ) : service.exposure.mode === 'Private' ? (
    'Only connected resources can open this service. To add an address, choose “Everyone on the internet” above and save.'
  ) : cluster.resource?.publicAccess === false ? (
    'The cluster has no public access, so a service cannot get an address. Ask a platform administrator to configure it.'
  ) : zonesDenied ? (
    'Your access does not include the domain zones of the tenant, so you cannot add an address.'
  ) : zones.resource && !choices.length ? (
    <>
      An address belongs to a domain zone, and this tenant has none yet.{' '}
      {canReserve ? zonesPage : 'Ask an owner of the tenant to reserve one.'}
    </>
  ) : null
  const loading = !zones.resource || !cluster.resource

  const close = () => {
    setDraft(null)
    setTried(false)
    adding.clearError()
    lostFocus.current = true
  }
  const afterChange = async (guard: () => void) => {
    // First the service: a new address beside its old state would look set up.
    await onChanged()
    guard()
    await addresses.refreshAfterWrite()
    guard()
    await invalidateWebServiceState(scope, [['domains']])
  }
  const add = (address: ReturnType<typeof editedAddress>) =>
    void adding
      .run(
        (signal) =>
          addWebServiceHostnameBinding(
            api.baseUrl,
            serviceName,
            {
              tenantDomainZoneId: address.zoneId,
              relativeName: address.name,
              technicalName: address.technicalName,
            },
            credential(),
            api.tenantId,
            signal,
          ),
        async (_accepted, guard) => {
          close()
          notifications.publish(
            lifecycle === 'AwaitingFirstArtifact'
              ? `${address.hostname} belongs to ${serviceName} now. It starts to work after the first build.`
              : `${address.hostname} is added to ${serviceName} and rolls out now.`,
          )
          await afterChange(guard)
        },
      )
      // A request without an answer can still have changed the addresses.
      .catch(() => {
        if (isCurrent()) void addresses.refresh()
      })
  const remove = (address: HostnameBinding) =>
    void removal
      .run(
        (signal) =>
          deleteWebServiceHostnameBinding(
            api.baseUrl,
            serviceName,
            address.id,
            credential(),
            api.tenantId,
            signal,
          ),
        async (_accepted, guard) => {
          setRemovingId(null)
          notifications.publish(`${address.hostname} is removed from ${serviceName}.`)
          await afterChange(guard)
          lostFocus.current = true
        },
      )
      .catch(async () => {
        const left = isCurrent() ? await addresses.refresh() : null
        // Somebody else removed it, or the answer to this request got lost.
        if (!left || !isCurrent() || left.some(({ id }) => id === address.id)) return
        notifications.publish(`${address.hostname} is removed from ${serviceName}.`)
        lostFocus.current = true
      })
  const staying = listed.filter((address) => address.id !== removing?.id)

  return (
    <SettingsSection
      title="Domains"
      description="Addresses that lead to this service. Each one is added and removed at once, not with the other settings."
    >
      <div className="settings-section__wide service-domains">
        {listed.length > 0 && (
          <ul className="service-domains__list" aria-label="Addresses">
            {listed.map((address) => {
              const state = addressState(address, service, changes.resource)
              const zone = zones.resource?.find(({ id }) => id === address.tenantDomainZoneId)
              return (
                <li key={address.id}>
                  <div>
                    <a
                      href={`https://${address.hostname}`}
                      target="_blank"
                      rel="noopener noreferrer"
                    >
                      {address.hostname}
                    </a>
                    <p>
                      {address.kind === 'generated'
                        ? 'Made by vPole. It stays while the service is open to the internet.'
                        : `Technical name ${address.technicalName}.`}
                      {address.gitOps && ' Managed by GitOps.'}
                      {zone && (
                        <>
                          {' '}
                          Zone <a href={navigation.href('domains', zone.id)}>{zone.domain}</a>.
                        </>
                      )}
                    </p>
                  </div>
                  {state && <StatusBadge tone={state.tone}>{state.label}</StatusBadge>}
                  {removable(address) && (
                    <Button
                      aria-label={`Remove ${address.hostname}`}
                      disabled={busy}
                      onClick={() => {
                        removal.clearError()
                        setRemovingId(address.id)
                      }}
                    >
                      Remove
                    </Button>
                  )}
                </li>
              )
            })}
          </ul>
        )}
        {addresses.resource && !listed.length && <p>This service has no public address.</p>}
        {listed.length > 0 && (
          <p className="field__hint">
            “Set up” means that the cluster has the address. vPole does not check DNS or the
            certificate.
          </p>
        )}
        {[addresses, ...(mayChange ? [zones, cluster] : [])].map(
          (read, index) =>
            read.failure && (
              <Notice key={index} tone="error">
                {read.failure} <Button onClick={() => void read.refresh()}>Try again</Button>
              </Notice>
            ),
        )}
        {draft ? (
          <NewAddress
            draft={draft}
            zones={choices}
            listed={listed}
            tried={tried}
            busy={busy}
            error={adding.error}
            obstacle={obstacle}
            zonesPage={canReserve ? zonesPage : null}
            onChange={(next) => {
              adding.clearError()
              setDraft({ ...draft, ...next })
            }}
            onAdd={(address) => {
              setTried(true)
              if (address) add(address)
            }}
            onCancel={close}
          />
        ) : mayChange && obstacle ? (
          <p>{obstacle}</p>
        ) : (
          mayChange && (
            <button
              ref={addButton}
              type="button"
              className="button"
              disabled={loading || busy}
              onClick={() => setDraft(emptyAddress)}
            >
              Add an address
            </button>
          )
        )}
      </div>
      {removing && (
        <ConfirmationDialog
          title={`Remove ${removing.hostname}?`}
          confirmLabel="Remove address"
          busy={removal.busy}
          failure={removal.error instanceof Error ? removal.error.message : null}
          onCancel={() => {
            removal.clearError()
            setRemovingId(null)
          }}
          onConfirm={() => remove(removing)}
        >
          <p>This address stops leading to {serviceName}, and another service can take it.</p>
          {staying.length > 0 ? (
            <>
              <p>These addresses stay:</p>
              <ul>
                {staying.map(({ id, hostname }) => (
                  <li key={id}>{hostname}</li>
                ))}
              </ul>
            </>
          ) : (
            <p>No other address stays, so nobody can open the service from the internet.</p>
          )}
        </ConfirmationDialog>
      )}
    </SettingsSection>
  )
}

/** Not a form of its own: it stands inside the form of the settings, which Enter must not save. */
function NewAddress({
  draft,
  zones,
  listed,
  tried,
  busy,
  error,
  obstacle,
  zonesPage,
  onChange,
  onAdd,
  onCancel,
}: {
  draft: AddressDraft
  zones: ReturnType<typeof zonesForAddresses>
  listed: readonly HostnameBinding[]
  tried: boolean
  busy: boolean
  error: unknown
  obstacle: ReactNode
  zonesPage: ReactNode
  onChange: (next: Partial<AddressDraft>) => void
  /** Without an address when something of it has to change first. */
  onAdd: (address?: ReturnType<typeof editedAddress>) => void
  onCancel: () => void
}) {
  const group = useRef<HTMLDivElement>(null)
  useEffect(() => group.current?.querySelector('input')?.focus(), [])
  const address = editedAddress(draft, zones)
  const problems = {
    name: !address.name
      ? tried && 'This cannot be empty.'
      : !isAddressName(address.name)
        ? 'Use letters, digits and hyphens, with a dot between the parts, or @ alone.'
        : listed.some(({ hostname }) => hostname === address.hostname) &&
          'This service has this address already.',
    zone: !address.zone && (tried || draft.zoneId !== null) && 'Choose a zone.',
    technicalName:
      !isTechnicalName(address.technicalName) &&
      (tried || draft.technicalName !== null || address.hostname !== '') &&
      technicalNameRule,
  }
  const refusal = (codes: readonly string[]) =>
    error instanceof ApiError && codes.includes(error.code) && error.message
  const refusals = { name: refusal(nameCodes), technicalName: refusal(technicalNameCodes) }
  const shown = {
    name: problems.name || refusals.name,
    zone: problems.zone,
    technicalName: problems.technicalName || refusals.technicalName,
  }
  const add = () => {
    if (busy || obstacle) return
    const complete =
      address.name && address.zone && !problems.name && isTechnicalName(address.technicalName)
    onAdd(complete ? address : undefined)
    if (!complete)
      requestAnimationFrame(() =>
        group.current?.querySelector<HTMLElement>('[aria-invalid="true"]')?.focus(),
      )
  }
  return (
    <div
      ref={group}
      className="service-domains__new"
      role="group"
      aria-label="New address"
      onKeyDown={(event) => {
        if (event.key !== 'Enter' || !(event.target instanceof HTMLInputElement)) return
        event.preventDefault()
        add()
      }}
    >
      <fieldset className="settings-section__fields" disabled={busy}>
        <Field label="Name" hint="For example shop, or @ for the zone itself." required>
          <input
            className="field__control"
            autoComplete="off"
            spellCheck={false}
            aria-invalid={Boolean(shown.name)}
            value={draft.name}
            onChange={(event) => onChange({ name: event.target.value })}
          />
          {shown.name && <span className="field-error">{shown.name}</span>}
        </Field>
        <Field label="Zone" required>
          <select
            className="field__control"
            aria-invalid={Boolean(shown.zone)}
            value={address.zone ? address.zoneId : ''}
            onChange={(event) => onChange({ zoneId: event.target.value })}
          >
            <option value="">Choose a zone</option>
            {zones.map((zone) => (
              <option key={zone.id} value={zone.id}>
                {zone.domain}
              </option>
            ))}
          </select>
          {shown.zone && <span className="field-error">{shown.zone}</span>}
        </Field>
        <Field
          label="Technical name"
          hint="Git declarations use it. It cannot change later."
          required
        >
          <input
            className="field__control"
            autoComplete="off"
            spellCheck={false}
            aria-invalid={Boolean(shown.technicalName)}
            value={address.technicalName}
            onChange={(event) => onChange({ technicalName: event.target.value })}
          />
          {shown.technicalName && <span className="field-error">{shown.technicalName}</span>}
        </Field>
      </fieldset>
      <p role="status">
        {address.hostname && !shown.name && (
          <>
            The address will be <strong>https://{address.hostname}</strong>
          </>
        )}
      </p>
      {obstacle ? (
        <Notice tone="warning">{obstacle}</Notice>
      ) : (
        error instanceof Error &&
        !Object.values(refusals).some(Boolean) && <Notice tone="error">{error.message}</Notice>
      )}
      <div className="row-actions">
        <Button variant="primary" disabled={busy || Boolean(obstacle)} onClick={add}>
          {busy ? 'Adding…' : 'Add address'}
        </Button>
        <Button disabled={busy} onClick={onCancel}>
          Cancel
        </Button>
        {zonesPage}
      </div>
    </div>
  )
}
