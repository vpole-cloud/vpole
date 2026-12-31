// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { ResourceTypeRegistration } from '../../shell/contracts'
import { fieldName, fieldValue, fromTo } from './fields'
import { actionLabel, typeHeading, typeInSentence } from './labels'
import type { AuditActor, AuditSubject, PlatformAuditRecord } from './types'

/** A piece of a sentence: words, or a resource that the list can show as a link. */
export type Part = string | { subject: AuditSubject; name: string }

/** What a sentence needs besides its record. */
export interface Words {
  resourceTypes: readonly ResourceTypeRegistration[]
  /** The resource whose page shows the sentence, which then leaves out its name. */
  own?: { type: string; id: string }
  /** How to call the person who acted. */
  person: (user: { userId: string; email: string | null }) => string
  /** The email of a person whom the record names only by ID. */
  emailOf: (userId: string) => string | undefined
}

/**
 * What an action did, after the name of the actor. A new action needs no entry: it is shown with its
 * label. An entry says what vPole accepted, so a deletion that still has to run is "started".
 *
 * - `{0}` is the first subject of the record and `{0:the database}` its words on the page of that very
 *   resource.
 * - `{hostname}` is the recorded value of a field, the new one when there are two.
 * - `{changed}` names the changed field and `{from-to}` its values; `{changes}` is both for a record
 *   with several fields.
 * - `[...]` is left out when something in it is not in the record, or is the resource of the page.
 *
 * A record without a value that an entry needs is shown like an unknown action.
 */
type Template = string | ((record: PlatformAuditRecord) => string)

const changed =
  (own: string): Template =>
  ({ changes }) =>
    changes.length !== 1
      ? `changed {0:${own}}[: {changes}]`
      : changes[0].values?.after === null
        ? 'removed the {changed}[ of {0}]'
        : 'changed the {changed}[ of {0}][ {from-to}]'

const templates: Record<string, Template> = {
  'pole/web-service.created': 'created the web service[ {0}]',
  'pole/web-service.updated': changed('the web service'),
  'pole/web-service.deletion-requested': 'started the deletion of {0:the web service}',
  'pole/web-service.redeployed': 'started another deployment of {0:the web service}',
  'pole/web-service.rolled-back': 'started a rollback of {0:the web service}[ to {image.tag}]',
  'pole/web-service.image-tag-changed': 'changed the image[ of {0}] to {image.tag}',
  'pole/web-service.source-build-promoted':
    'started the deployment of a new build of {0:the web service}[: {image.tag}]',
  'pole/web-service.hostname-added': 'added the hostname {hostname}[ to {0}]',
  'pole/web-service.hostname-removed': 'removed the hostname {hostname}[ from {0}]',
  'pole/web-service.deployment-token-created': 'created the deployment token {tokenName}[ for {0}]',
  'pole/web-service.deployment-token-revoked': 'revoked the deployment token {tokenName}[ of {0}]',

  'pole/function-app.created': 'created the function[ {0}]',
  'pole/function-app.updated': changed('the function'),
  'pole/function-app.redeployed': 'started another deployment of {0:the function}',
  'pole/function-app.deletion-requested': 'started the deletion of {0:the function}',
  'pole/function-app.invocation-retried': 'retried a run of {0:the function}',
  'pole/function-app.run-started': 'started a run of {0:the function}',

  'pole/postgresql.created': 'created the database[ {0}]',
  'pole/postgresql.updated': changed('the database'),
  'pole/postgresql.deletion-requested': 'started the deletion of {0:the database}',
  'pole/postgresql.password-changed': 'changed the password of {0:the database}',
  'pole/postgresql.connection-string-read': 'read the connection string of {0:the database}',

  'pole/redis.created': 'created the Redis service[ {0}]',
  'pole/redis.updated': changed('the Redis service'),
  'pole/redis.deletion-requested': 'started the deletion of {0:the Redis service}',
  'pole/redis.restored': 'restored {0:the Redis service}',
  'pole/redis.erasure-requested':
    'erased {0:the Redis service} before the end of its retention time',
  'pole/redis.purged': 'permanently deleted the Redis service[ {0}]',

  'pole/seaweedfs.created': 'created the SeaweedFS instance[ {0}]',
  'pole/seaweedfs.updated': changed('the instance'),
  'pole/seaweedfs.deletion-requested': 'started the deletion of {0:the instance}',
  'pole/seaweedfs.restored': 'restored {0:the instance}',
  'pole/seaweedfs.erasure-requested':
    'erased {0:the instance} before the end of its retention time',
  'pole/seaweedfs.purged': 'permanently deleted the SeaweedFS instance[ {0}]',
  'pole/seaweedfs.credentials-read': 'read the administrator credentials of {0:the instance}',
  'pole/seaweedfs-bucket.created': 'created the bucket {0}[ in {1}]',
  'pole/seaweedfs-bucket.deletion-requested': 'started the deletion of the bucket {0}[ in {1}]',
  'pole/seaweedfs-bucket.restored': 'restored the bucket {0}[ in {1}]',
  'pole/seaweedfs-bucket.erasure-requested':
    'erased the bucket {0}[ in {1}] before the end of its retention time',
  'pole/seaweedfs-bucket.purged': 'permanently deleted the bucket {0}',
  'pole/seaweedfs-bucket.credentials-rotated':
    'replaced the credentials of the bucket {0}[ in {1}]',
  'pole/seaweedfs-bucket.credentials-read': 'read the credentials of the bucket {0}[ in {1}]',

  'pole/resource-group.created': 'created the resource group[ {0}]',
  'pole/resource-group.updated': changed('the group'),
  'pole/resource-group.deletion-requested': 'started the deletion of {0:the group}',
  'pole/resource-group.isolation-scope-created': 'created the isolation scope {1}[ in {0}]',
  'pole/resource-group.isolation-scope-deletion-requested':
    'started the deletion of the isolation scope {1}[ in {0}]',
  'pole/resource-group.runtime-cell-retried': 'repeated the preparation of {1}[ in {0}]',
  'pole/resource-deployment.retried': 'repeated the deployment of {0}',

  'pole/domain-zone.created': 'created the domain zone[ {0}]',
  'pole/domain-zone.deleted': 'deleted the domain zone[ {0}]',

  // A resource that is connected to itself is named once, before the connection.
  'pole/resource-connection.created': ({ subjects }) =>
    subjects.length > 2 ? 'connected {0}[ to {1}]' : 'connected {0} to itself',
  'pole/resource-connection.deletion-requested': ({ subjects }) =>
    subjects.length > 2
      ? 'started to disconnect {0}[ from {1}]'
      : 'started to disconnect {0} from itself',

  'pole/secret.created': 'created the secret[ {0}]',
  'pole/secret.updated': changed('the secret'),
  'pole/secret.rotated': 'replaced the values of {0:the secret}',
  'pole/secret.deleted': 'deleted the secret[ {0}]',
  'pole/secret.bound': 'gave {1} access to the secret[ {0}]',
  'pole/secret.binding-updated': 'changed how {1} uses the secret[ {0}]',
  'pole/secret.detached': 'ended the access of {1} to the secret[ {0}]',

  'pole/backup-destination.created': 'added the backup storage {0}',
  'pole/backup-destination.deleted': 'removed the backup storage {0}',
  'pole/backup-policy.created': 'created the backup policy {0}[ for {1}]',
  'pole/backup-policy.updated': changed('the backup policy'),
  'pole/backup-policy.deletion-requested': 'started the deletion of the backup policy {0}[ of {1}]',
  'pole/backup-policy.backup-requested': 'started a backup of {0}',
  'pole/backup-policy.restore-requested': 'started to restore a backup of {0} as {1}',
  'pole/backup-policy.archive-forgotten': 'removed the old copies of {0} from the list',

  'pole/telemetry-destination.created': 'created the telemetry destination {0}',
  'pole/telemetry-destination.updated': changed('the destination'),
  'pole/telemetry-destination.deleted': 'deleted the telemetry destination {0}',
  'pole/telemetry-binding.set': 'changed where {0} sends its telemetry[: {1}]',
  'pole/telemetry-binding.removed': 'returned the telemetry of {0} to the default of its group',
  'pole/telemetry-group-default.set':
    'changed the default telemetry destination of {0:the group}[ to {1}]',
  'pole/telemetry-group-default.removed':
    'removed the default telemetry destination of {0:the group}',

  'pole/tenant-member.role-changed': 'changed the roles of {0}[ after the deletion of {1}]',
  'pole/tenant-member.removed': 'removed {0} from the tenant[ after the deletion of {1}]',
  'pole/tenant-invitation.created': 'invited {0}',
  'pole/tenant-invitation.updated':
    'changed the roles in the invitation of {0}[ after the deletion of {1}]',
  'pole/tenant-invitation.resent': 'sent the invitation of {0} again',
  'pole/tenant-invitation.revoked': 'withdrew the invitation of {0}[ after the deletion of {1}]',
  'pole/tenant-invitation.accepted': 'accepted the invitation to the tenant',
  'pole/private-access-grant.created': 'gave [{user} ]private access to {0}',
  'pole/private-access-grant.revoked': 'ended the private access[ of {user}] to {0}',

  'pole/gitops-source.created': 'created the GitOps source[ {0}]',
  'pole/gitops-source.updated': changed('the source'),
  'pole/gitops-source.deleted': 'deleted the GitOps source[ {0}]',
  'pole/gitops-source.paused': 'paused the syncing of {0:the source}',
  'pole/gitops-source.resumed': 'resumed the syncing of {0:the source}',
  'pole/gitops-source.sync-requested': 'started a sync of {0:the source}',
  'pole/gitops-source.retry-requested': 'started to repeat a run of {0:the source}',
  'pole/gitops-source.preview-confirmed': 'approved a plan for {0:the source}[: {intent}]',

  'pole/git-provider-connection.connected': 'connected the Git account[ {account}]',
  'pole/git-provider-connection.deleted': 'disconnected the Git account[ {account}]',
  'pole/source-repository.linked': 'added the repository {repository}',
  'pole/source-repository.removed': 'removed the repository {repository}',
  'pole/source-build-configuration.created': 'created the source build {0}',
  'pole/source-build-configuration.updated': changed('the source build'),
  'pole/source-build-configuration.deleted': 'deleted the source build {0}',
  'pole/source-build-configuration.build-started': 'started a build of {0}[ from {branch}]',

  'pole/tenant.created': 'created the tenant {0}',
  // Only the reason is recorded for a person who already is an Owner.
  'pole/tenant.owner-recovered': ({ subjects, changes }) =>
    subjects[1]?.type === 'pole/tenant-invitation'
      ? 'restored an owner of {0}: invited {1}'
      : changes.some((change) => change.field === 'role')
        ? 'restored an owner of {0}: {1}'
        : 'confirmed {1} as an owner of {0}',
  'pole/tenant-quota.updated': 'changed the limits of {0}: {changes}',
  'pole/user.created': 'created the user {0}',
  'pole/user.account-setup-requested': 'sent the account setup email to {0} again',

  'pole/compute-profile.created': 'created the compute profile {0}',
  'pole/compute-profile.updated': changed('the profile'),
  'pole/compute-profile.deleted': 'deleted the compute profile {0}',
  'pole/storage-profile.created': 'created the storage profile {0}',
  'pole/storage-profile.updated': changed('the profile'),
  'pole/storage-profile.deleted': 'deleted the storage profile {0}',

  // An installation has one cluster, so a sentence does not name it; the details do.
  'pole/deployment-target.created': 'connected the cluster',
  'pole/deployment-target.updated': 'changed the settings of the cluster: {changes}',
  'pole/deployment-target.network-policy-attested': ({ changes }) => {
    const values = (name: string) =>
      changes.find(({ field }) => field === `networkPolicy.${name}`)?.values
    // The record names every setting, also those that stayed.
    const fromPodStart = values('enforcedFromPodStart')
    if (values('enforcement')?.after !== 'Supported')
      return 'changed the network isolation of the cluster: {networkPolicy.enforcement}'
    if (fromPodStart?.after === 'true' && fromPodStart.before !== 'true')
      return 'confirmed that network isolation of the cluster works from the start of a pod'
    if (fromPodStart?.after === 'false' && fromPodStart.before === 'true')
      return 'withdrew the confirmation that network isolation of the cluster works from the start of a pod'
    return 'confirmed network isolation of the cluster'
  },
  'pole/deployment-target.deletion-requested': 'started to disconnect the cluster',
  'pole/deployment-target.deleted': 'disconnected the cluster',
  'pole/deployment-target.credentials-rotated': 'replaced the credentials of the cluster',
  'pole/deployment-target.credentials-rewrap-requested':
    'started to encrypt the credentials of the cluster with the key {0}',
  'pole/registry-credential.rewrap-requested':
    'started to encrypt the registry credentials with the key {0}',
}

/** The actions with a sentence of their own. */
export const actionsWithSentence: readonly string[] = Object.keys(templates)

/** A long value, such as an image digest, is whole only in the details. */
const longest = 60
const short = (text: string) => (text.length > longest ? `${text.slice(0, longest)}…` : text)

export const isOwn = (subject: AuditSubject, own: Words['own']) =>
  Boolean(own && !subject.hidden && subject.type === own.type && subject.id === own.id)

/** The name of a subject for this reader; null when the record names nothing. */
export function subjectName(subject: AuditSubject): string | null {
  if (subject.hidden) return null
  // Earlier records name a deployment by the ID of the cluster that runs it, which tenants do not see.
  if (subject.type === 'pole/resource-deployment' && /^[0-9a-f]{24}$/.test(subject.name ?? ''))
    return null
  if (subject.type === 'pole/gitops-source' && subject.name)
    return subject.name.replace(/^https?:\/\/[^/]+\//, '').replace(/\.git$/, '') || subject.name
  return subject.name
}

/** The name of the actor at the start of a sentence. */
export function actorName(actor: AuditActor, words: Words): string {
  switch (actor.kind) {
    case 'User':
      return words.person(actor)
    case 'Credential':
      return `Token ${actor.name}`
    case 'Automation':
      if (actor.sourceType === 'pole/gitops-source') return 'GitOps'
      if (actor.sourceType === 'pole/source-build-configuration') return 'A source build'
      return typeHeading(actor.sourceType, words.resourceTypes)
    case 'System':
      return 'vPole'
  }
}

/** What stands for a placeholder; null when the record does not hold it. */
function resolve(
  placeholder: string,
  record: PlatformAuditRecord,
  words: Words,
  optional: boolean,
): Part | null {
  const [key, ownWords] = placeholder.split(':')
  const { changes } = record
  if (/^\d$/.test(key)) {
    const subject = record.subjects[Number(key)]
    if (!subject) return null
    if (subject.hidden) return 'a resource that you cannot see'
    if (isOwn(subject, words.own)) return optional ? null : (ownWords ?? 'this resource')
    const name = subjectName(subject)
    return name ? { subject, name } : null
  }
  // The field with a value says more than the first one.
  const main = changes.find((change) => fromTo(change)) ?? changes[0]
  switch (key) {
    case 'changed':
      return main ? fieldName(main.field) : null
    case 'from-to':
      return main ? shortFromTo(main) : null
    case 'changes': {
      if (!main) return null
      const values = shortFromTo(main)
      const others = changes.length - 1
      return [
        values ? `${fieldName(main.field)} ${values}` : fieldName(main.field),
        others > 0 ? `, and ${others} more` : '',
      ].join('')
    }
  }
  const values = changes.find((change) => change.field === key)?.values
  const recorded = values?.after ?? values?.before
  if (!recorded) return null
  if (key === 'user') return words.emailOf(recorded) ?? null
  return short(fieldValue(key, recorded))
}
/** The values of a change in a sentence; two long ones say only that they changed. */
const shortFromTo = (change: Parameters<typeof fromTo>[0]) => {
  const text = fromTo(change)
  return text && text.length > longest * 2 ? null : text
}

function fill(
  template: string,
  record: PlatformAuditRecord,
  words: Words,
  optional = false,
): Part[] | null {
  const parts: Part[] = []
  for (const [token, group, placeholder] of template.matchAll(/\[([^\]]*)\]|\{([^}]*)\}|[^[{]+/g)) {
    if (group !== undefined) parts.push(...(fill(group, record, words, true) ?? []))
    else if (placeholder === undefined) parts.push(token)
    else {
      const part = resolve(placeholder, record, words, optional)
      if (part === null) return null
      parts.push(part)
    }
  }
  return parts
}

/** An action without a sentence, or a record that does not hold what its sentence needs. */
function fallback(record: PlatformAuditRecord, words: Words): Part[] {
  const [subject] = record.subjects
  const label = `: “${actionLabel(record.actionId)}”`
  if (!subject || isOwn(subject, words.own)) return [label]
  const type = typeInSentence(subject.type, words.resourceTypes)
  if (subject.hidden) return [`${label}, ${type} that you cannot see`]
  const name = subjectName(subject)
  return name ? [`${label}, ${type} `, { subject, name }] : [`${label}, ${type}`]
}

/** What the actor did, to follow the name of the actor. It never fails, whatever the record holds. */
export function sentence(record: PlatformAuditRecord, words: Words): Part[] {
  const template = Object.hasOwn(templates, record.actionId) ? templates[record.actionId] : null
  const parts =
    template && fill(typeof template === 'string' ? template : template(record), record, words)
  return parts ? [' ', ...parts] : fallback(record, words)
}

/** The whole sentence as text, for a name that a screen reader announces. */
export const sentenceText = (record: PlatformAuditRecord, words: Words) =>
  actorName(record.actor, words) +
  sentence(record, words)
    .map((part) => (typeof part === 'string' ? part : part.name))
    .join('')
