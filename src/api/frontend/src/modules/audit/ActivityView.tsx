// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState, type FormEvent } from 'react'
import { useApiScope } from '../../data/useApiScope'
import { useAppServices } from '../../shell/AppContext'
import { Button, EmptyState, Field, FieldAction } from '../../ui/components'
import type { ListKind } from '../../ui/listState'
import { auditApi } from './api'
import { AuditRecordList } from './AuditRecordList'
import type { AuditActorKind, TenantAuditFilter } from './types'
import { auditPermissions } from './permissions'

const changes: ListKind = {
  one: 'change',
  many: 'changes',
  purpose: 'Changes made by people, Git and vPole appear here.',
}
const actorKinds: readonly AuditActorKind[] = ['User', 'Credential', 'Automation', 'System']

/** Tenant-wide audit history for readers with `pole/audit.tenant.read`, including deleted resources until records expire. */
export function ActivityView() {
  const { api, tenant } = useAppServices()
  const scope = useApiScope(api)
  if (!tenant.can(auditPermissions.tenantRead))
    return (
      <section className="panel">
        <h1>Activity</h1>
        <EmptyState title="Activity unavailable">
          Your access does not include tenant activity.
        </EmptyState>
      </section>
    )
  // Filters and pages belong to one reader, tenant and record visibility.
  const administratorRecords = tenant.can(auditPermissions.administratorRecordsRead)
  return (
    <TenantActivity
      key={`${scope.identity}:${administratorRecords}`}
      administratorRecords={administratorRecords}
    />
  )
}

function TenantActivity({ administratorRecords }: { administratorRecords: boolean }) {
  const { api, resourceTypes } = useAppServices()
  const scope = useApiScope(api)
  const [filter, setFilter] = useState<TenantAuditFilter>({})
  /** Counts the resets, so that the form starts again with empty fields. */
  const [resets, setResets] = useState(0)
  const filtered = Object.values(filter).some(Boolean)
  const client = auditApi(api.baseUrl, scope.credential, api.tenantId)
  return (
    <section className="panel" aria-label="Tenant activity">
      <h1>Activity</h1>
      <ActivityFilters key={resets} onApply={setFilter} subjectTypes={resourceTypes} />
      <AuditRecordList
        key={JSON.stringify(filter)}
        label="Tenant activity"
        queryKey={['tenant', administratorRecords, filter]}
        load={(after, signal) => client.tenant(filter, after, signal)}
        deniedMessage="Your access does not include tenant activity."
        list={{
          kind: changes,
          onClearFilters: filtered
            ? () => {
                setFilter({})
                setResets(resets + 1)
              }
            : undefined,
        }}
      />
    </section>
  )
}

/** History filters; the resource types offered depend on the history being read. */
export function ActivityFilters({
  onApply,
  subjectTypes,
}: {
  onApply: (filter: TenantAuditFilter) => void
  subjectTypes: readonly { id: string; label: string }[]
}) {
  const [from, setFrom] = useState('')
  const [to, setTo] = useState('')
  const [actorType, setActorType] = useState<AuditActorKind | ''>('')
  const [actorId, setActorId] = useState('')
  const [subjectType, setSubjectType] = useState('')
  const toUtc = (value: string) => (value ? new Date(value).toISOString() : undefined)
  const invalidRange = Boolean(from && to && new Date(from) >= new Date(to))
  const submit = (event: FormEvent) => {
    event.preventDefault()
    if (invalidRange) return
    onApply({
      from: toUtc(from),
      to: toUtc(to),
      actorType: actorType || undefined,
      actorId: actorType && actorId.trim() ? actorId.trim() : undefined,
      subjectType: subjectType || undefined,
    })
  }
  return (
    <form className="activity-filters" aria-label="Activity filters" onSubmit={submit}>
      <Field label="From">
        <input
          className="field__control"
          type="datetime-local"
          value={from}
          onChange={(event) => setFrom(event.target.value)}
        />
      </Field>
      <Field label="To" hint={invalidRange ? 'Choose a time after From.' : undefined}>
        <input
          className="field__control"
          type="datetime-local"
          value={to}
          onChange={(event) => setTo(event.target.value)}
        />
      </Field>
      <Field label="Actor type">
        <select
          className="field__control"
          value={actorType}
          onChange={(event) => setActorType(event.target.value as AuditActorKind | '')}
        >
          <option value="">Any actor</option>
          {actorKinds.map((kind) => (
            <option key={kind} value={kind}>
              {kind}
            </option>
          ))}
        </select>
      </Field>
      <Field label="Actor ID" hint="User, credential, source or component ID.">
        <input
          className="field__control"
          value={actorId}
          disabled={!actorType}
          onChange={(event) => setActorId(event.target.value)}
        />
      </Field>
      <Field label="Resource type">
        <select
          className="field__control"
          value={subjectType}
          onChange={(event) => setSubjectType(event.target.value)}
        >
          <option value="">Any resource</option>
          {subjectTypes.map((type) => (
            <option key={type.id} value={type.id}>
              {type.label}
            </option>
          ))}
        </select>
      </Field>
      <FieldAction>
        <Button type="submit" variant="primary" disabled={invalidRange}>
          Apply filters
        </Button>
      </FieldAction>
    </form>
  )
}
