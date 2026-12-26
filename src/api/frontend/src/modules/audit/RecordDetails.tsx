// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { ReactNode } from 'react'
import { useResourceGroupChoices } from '../../hooks/useResourceGroupChoices'
import { useAppServices } from '../../shell/AppContext'
import { fetchRun, fetchSource } from '../gitops/api'
import { gitOpsPermissions } from '../gitops/permissions'
import { repositoryName, triggerText } from '../gitops/texts'
import { useGitOpsQuery } from '../gitops/useGitOpsQuery'
import { fieldLabel, fieldValue } from './fields'
import type { ActivityAddress } from './filters'
import { networkOwnerLabel, networkPlaceLabel, typeHeading } from './labels'
import { useSubjectLinks } from './links'
import { isOwn, subjectName, type Words } from './sentences'
import type { AuditActor, AuditChange, AuditNetworkSource, AuditSubject } from './types'
import { useTenantPeople, type ListedRecord } from './useActivity'

const gitOpsSource = 'pole/gitops-source'

function Fact({ label, wide, children }: { label: string; wide?: boolean; children: ReactNode }) {
  return (
    <div className={wide ? 'activity-facts__wide' : undefined}>
      <dt>{label}</dt>
      <dd>{children}</dd>
    </div>
  )
}

/** Everything that a record holds. A read made only for its names never hides the record itself. */
export function RecordDetails({
  record,
  words,
  onlyBy,
}: {
  record: ListedRecord
  words: Words
  onlyBy: (who: NonNullable<ActivityAddress['who']>) => string | undefined
}) {
  const links = useSubjectLinks()
  const { actor, requestContext } = record
  const network = requestContext?.network
  const location = network
    ? [networkPlaceLabel(network), networkOwnerLabel(network)].filter(Boolean).join(', ')
    : ''
  const main = record.subjects.find(
    (subject) => !isOwn(subject, words.own) && links.activity(subject) && subjectName(subject),
  )
  const actorHref = onlyByHref(actor, onlyBy)
  // The page of a resource already says which one it is.
  const subjects =
    record.subjects.length === 1 && isOwn(record.subjects[0], words.own) ? [] : record.subjects
  return (
    <>
      {record.changes.length > 0 && <Changes changes={record.changes} words={words} />}
      <dl className="activity-facts">
        {actor.kind === 'Automation' && actor.sourceType === gitOpsSource ? (
          <GitOpsFacts sourceId={actor.sourceId} runId={actor.runId} />
        ) : (
          <ActorFacts actor={actor} words={words} />
        )}
        {subjects.length > 0 && (
          <Fact label={subjects.length === 1 ? 'Resource' : 'Resources'}>
            <ul className="activity-facts__list">
              {subjects.map((subject, index) => (
                <li key={index}>
                  <Subject subject={subject} words={words} />
                </li>
              ))}
            </ul>
          </Fact>
        )}
        {requestContext?.clientAddress && (
          <Fact label="Address">
            <code>{requestContext.clientAddress}</code>
          </Fact>
        )}
        {location && (
          <Fact label="Location">
            {location}
            {network!.sources.map((source, index) => (
              <small key={index}>{sourceDescription(source)}</small>
            ))}
          </Fact>
        )}
        {requestContext?.userAgent && (
          <Fact label="Client" wide>
            <code>{requestContext.userAgent}</code>
          </Fact>
        )}
        {requestContext?.sessionId && (
          <Fact label="Session" wide>
            <code>{requestContext.sessionId}</code>
          </Fact>
        )}
      </dl>
      {record.visibility === 'Administrators' && (
        <p className="field__hint">Only administrators see this record.</p>
      )}
      {(main || actorHref) && (
        <p className="activity-record__links">
          {main && <a href={links.activity(main)}>All changes of {subjectName(main)}</a>}
          {actorHref && (
            <a href={actorHref}>
              {actor.kind === 'User'
                ? `Only changes by ${actor.email || words.emailOf(actor.userId) ? words.person(actor) : 'this person'}`
                : actor.kind === 'Credential'
                  ? 'Only changes by this token'
                  : 'Only changes by this source'}
            </a>
          )}
        </p>
      )}
    </>
  )
}

function onlyByHref(
  actor: AuditActor,
  onlyBy: (who: NonNullable<ActivityAddress['who']>) => string | undefined,
) {
  switch (actor.kind) {
    case 'User':
      return onlyBy({ kind: 'User', id: actor.userId })
    case 'Credential':
      return onlyBy({ kind: 'Credential', id: actor.credentialId })
    case 'Automation':
      return onlyBy({ kind: 'Automation', id: actor.sourceId })
    case 'System':
      return undefined
  }
}

const sourceDescription = ({ provider, database, builtAtUtc }: AuditNetworkSource) =>
  `${provider}, ${database}, ${new Date(builtAtUtc).toLocaleDateString()}`

function Subject({ subject, words }: { subject: AuditSubject; words: Words }) {
  const links = useSubjectLinks()
  const type = typeHeading(subject.type, words.resourceTypes)
  if (subject.hidden) return <>{type} that you cannot see</>
  const name = subjectName(subject)
  const href = isOwn(subject, words.own) ? undefined : links.page(subject)
  return (
    <>
      {type} {name && (href ? <a href={href}>{name}</a> : name)}
    </>
  )
}

function Changes({ changes, words }: { changes: AuditChange[]; words: Words }) {
  const { api } = useAppServices()
  // Roles are recorded with the IDs of their groups.
  const groups = useResourceGroupChoices({
    apiBaseUrl: api.baseUrl,
    token: api.token,
    tenantId: api.tenantId,
    enabled: Boolean(api.tenantId) && changes.some(({ field }) => field === 'resourceGroupRoles'),
  })
  const value = (field: string, recorded: string | null) => {
    if (recorded === null || recorded === '') return '—'
    if (field === 'user') return words.emailOf(recorded) ?? recorded
    if (field === 'resourceGroupRoles')
      return groups.items.reduce((text, { id, name }) => text.replaceAll(id, name), recorded)
    return fieldValue(field, recorded)
  }
  return (
    <table className="activity-changes">
      <thead>
        <tr>
          <th scope="col">Changed</th>
          <th scope="col">Before</th>
          <th scope="col">After</th>
        </tr>
      </thead>
      <tbody>
        {changes.map(({ field, values }, index) => (
          <tr key={index}>
            <th scope="row">{fieldLabel(field)}</th>
            {values ? (
              <>
                <td>{value(field, values.before)}</td>
                <td>
                  <strong>{value(field, values.after)}</strong>
                </td>
              </>
            ) : (
              <td colSpan={2} className="activity-changes__unknown">
                Value is not recorded
              </td>
            )}
          </tr>
        ))}
      </tbody>
    </table>
  )
}

function ActorFacts({ actor, words }: { actor: AuditActor; words: Words }) {
  switch (actor.kind) {
    case 'User':
      return (
        <Fact label="Who">
          {actor.email || words.emailOf(actor.userId) || <code>{actor.userId}</code>}
        </Fact>
      )
    case 'Credential':
      return (
        <Fact label={typeHeading(actor.credentialType, words.resourceTypes)}>{actor.name}</Fact>
      )
    case 'Automation':
      return (
        <>
          <Fact label={typeHeading(actor.sourceType, words.resourceTypes)}>
            <code>{actor.sourceId}</code>
          </Fact>
          {actor.runId && (
            <Fact label="Run">
              <code>{actor.runId}</code>
            </Fact>
          )}
          {actor.requestedBy && (
            <Fact label="Started by">
              {actor.requestedBy.email || words.person(actor.requestedBy)}
            </Fact>
          )}
        </>
      )
    case 'System':
      return (
        <Fact label="Part of vPole">
          <code>{actor.component}</code>
        </Fact>
      )
  }
}

/** The record names a source and a run only by ID, so their names are read when it is opened. */
function GitOpsFacts({ sourceId, runId }: { sourceId: string; runId: string | null }) {
  const { navigation, resourceTypes, tenant } = useAppServices()
  const readable =
    tenant.can(gitOpsPermissions.read) && resourceTypes.some(({ id }) => id === gitOpsSource)
  const source = useGitOpsQuery(['source-name', sourceId], readable, false, (api, signal) =>
    fetchSource(api, sourceId, signal),
  ).resource
  const run = useGitOpsQuery(
    ['run-start', sourceId, runId],
    readable && Boolean(runId),
    false,
    (api, signal) => fetchRun(api, { sourceId, runId: runId! }, signal),
  ).resource
  const href = (section?: string, item?: string) =>
    navigation.resourceHref({ resourceTypeId: gitOpsSource, resourceId: sourceId, section, item })
  const starter = run?.requestedByUserId
  // The sentence of a GitOps record names nobody, so the page may not have read the members.
  const people = useTenantPeople(starter ? undefined : [])
  const startedBy = starter
    ? (people.items.find(({ userId }) => userId === starter)?.email ??
      (people.complete ? 'A person who is not a member' : 'A person'))
    : run && triggerText(run.trigger)
  return (
    <>
      <Fact label="Source">
        {readable ? (
          <a href={href()}>{source ? repositoryName(source.repository) : sourceId}</a>
        ) : (
          <code>{sourceId}</code>
        )}
      </Fact>
      {runId && (
        <Fact label="Run">
          {readable ? <a href={href('runs', runId)}>Open the run</a> : <code>{runId}</code>}
        </Fact>
      )}
      {startedBy && <Fact label="Started by">{startedBy}</Fact>}
    </>
  )
}
