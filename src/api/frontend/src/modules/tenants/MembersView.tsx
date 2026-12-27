// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useEffect, useMemo, useRef, useState } from 'react'
import { useAppServices } from '../../shell/AppContext'
import { useResourceGroupChoices } from '../../hooks/useResourceGroupChoices'
import { useScopedQuery } from '../../data/useScopedQuery'
import { hasHealthyCurrentQueryData } from '../../data/hasHealthyCurrentQueryData'
import { useProviderInvalidation } from '../../data/useProviderInvalidation'
import { useScopedMutation } from '../../hooks/useScopedMutation'
import {
  Button,
  ConfirmationDialog,
  DataTable,
  EmptyState,
  Field,
  Notice,
  StatusBadge,
  RequiredFieldsNote,
} from '../../ui/components'
import { TenantAccessGate } from '../../ui/TenantAccessGate'
import {
  changeTenantInvitation,
  fetchTenantInvitations,
  fetchTenantMembers,
  inviteTenantMember,
  removeTenantMember,
  updateTenantMember,
} from './api'
import { fetchMemberPrivateAccessGrants, revokePrivateAccessGrant } from '../private-access/api'
import { privateAccessPermissions } from '../private-access/permissions'
import type { ManagedPrivateAccessGrant } from '../private-access/types'
import { tenantMemberPermissions } from './permissions'
import type { AssignedRoles, TenantInvitation, TenantMember } from './types'
import { AccessEditor } from './AccessEditor'
import { accessProblem, describeAccess, losesGroup, narrowsAccess, sameAccess } from './access'

const newInvitation: AssignedRoles = { role: 'Viewer', resourceGroupRoles: [] }
type Editing =
  | { kind: 'member'; item: TenantMember; draft: AssignedRoles }
  | { kind: 'invitation'; item: TenantInvitation; draft: AssignedRoles }
/** Active grants of a member in groups where a change ended their roles; the grants stay until revoked. */
interface StrandedGrants {
  email: string
  grants: ManagedPrivateAccessGrant[]
}
export function MembersView() {
  const app = useAppServices()
  if (!app.tenant.active) return <EmptyState title="Select an available tenant." />
  const canManageMembers = app.tenant.can(tenantMemberPermissions.membersManage)
  const canManageOwners = app.tenant.can(tenantMemberPermissions.ownersManage)
  const canManageGrants = app.tenant.can(privateAccessPermissions.grantsManage)
  // A permission change starts over, so no draft or confirmation outlives the authority it needed.
  return (
    <TenantAccessGate title="Members" permission={tenantMemberPermissions.membersRead}>
      <MembersContent
        key={`${app.auth.userId}:${app.tenant.active.id}:${canManageMembers}:${canManageOwners}:${canManageGrants}`}
        canManageMembers={canManageMembers}
        canManageOwners={canManageOwners}
        canManageGrants={canManageGrants}
      />
    </TenantAccessGate>
  )
}
/**
 * `canManageMembers` and `canManageOwners` are the `pole/tenants.members.manage` and `pole/tenants.owners.manage`
 * permissions, `canManageGrants` is `pole/private-access.grants.manage`. Member roles are shown and edited here,
 * and the last-Owner rule is a domain rule; neither authorizes the reader.
 */
function MembersContent({
  canManageMembers,
  canManageOwners,
  canManageGrants,
}: {
  canManageMembers: boolean
  canManageOwners: boolean
  canManageGrants: boolean
}) {
  const { api, tenant, notifications, navigation } = useAppServices()
  const id = tenant.active!.id
  const origin = useProviderInvalidation(api)
  const mutation = useScopedMutation(
    `${origin.identity}:${canManageMembers}:${canManageOwners}:${canManageGrants}`,
  )
  const groups = useResourceGroupChoices({
    apiBaseUrl: api.baseUrl,
    token: api.token,
    tenantId: id,
    enabled: true,
  })
  const groupNames = useMemo(
    () => new Map(groups.items.map((group) => [group.id, group.name])),
    [groups.items],
  )
  const members = useScopedQuery<TenantMember[]>({
    scope: [api.baseUrl, id],
    key: ['tenant-members', 'members'],
    realtime: [{ topic: 'tenant-members', tenantId: id }],
    interval: 60000,
    load: (signal) => fetchTenantMembers(api.baseUrl, id, origin.credential(), signal),
  })
  const invitations = useScopedQuery<TenantInvitation[]>({
    scope: [api.baseUrl, id],
    key: ['tenant-members', 'invitations'],
    enabled: canManageMembers,
    realtime: [{ topic: 'tenant-members', tenantId: id }],
    interval: 60000,
    load: (signal) => fetchTenantInvitations(api.baseUrl, id, origin.credential(), signal),
  })
  const [email, setEmail] = useState('')
  const [access, setAccess] = useState<AssignedRoles>(newInvitation)
  const [removal, setRemoval] = useState<TenantMember | null>(null)
  const [editing, setEditing] = useState<Editing | null>(null)
  const [stranded, setStranded] = useState<StrandedGrants | null>(null)
  /** A failed save from the access dialog, shown inside it because the modal hides the page. */
  const [editFailure, setEditFailure] = useState<string | null>(null)
  const strandedHeading = useRef<HTMLHeadingElement>(null)
  const strandedFor = stranded?.email
  useEffect(() => {
    if (strandedFor) strandedHeading.current?.focus()
  }, [strandedFor])
  const openEditor = (next: Editing | null) => {
    mutation.clearError()
    setEditFailure(null)
    setEditing(next)
  }
  /** Keeps the draft but bases it on the record just read, so saving again names the current revision. */
  const rebase = (fresh: TenantMember | TenantInvitation | undefined) =>
    setEditing((current) =>
      current && fresh && current.item.id === fresh.id
        ? ({ ...current, item: fresh } as Editing)
        : current,
    )
  const failureText = (failure: unknown) =>
    failure instanceof Error ? failure.message : 'The action could not be completed.'
  const healthy = hasHealthyCurrentQueryData(members)
  const inviteHealthy = hasHealthyCurrentQueryData(invitations)
  const registerUnsavedChanges = navigation.registerUnsavedChanges
  useEffect(
    () =>
      email.trim() || !sameAccess(access, newInvitation)
        ? registerUnsavedChanges('member invitation')
        : undefined,
    [email, access, registerUnsavedChanges],
  )
  const { key, session } = origin
  useEffect(() => {
    if (canManageMembers) return
    const queryKey = key(['tenant-members', 'invitations'])
    void session.client
      .cancelQueries({ queryKey })
      .then(() => session.client.removeQueries({ queryKey }))
  }, [canManageMembers, key, session])
  const afterWrite = async () => {
    if (!origin.isCurrent()) return
    await origin.invalidate([['tenant-members']])
    if (origin.isCurrent()) notifications.publish('Membership updated.')
  }
  const submit = () => {
    if (!canManageMembers || !healthy || !inviteHealthy || accessProblem(access)) return
    const command = { email: email.trim(), access }
    void mutation
      .run(
        (signal) =>
          inviteTenantMember(
            api.baseUrl,
            id,
            command.email,
            command.access,
            origin.credential(),
            signal,
          ),
        async () => {
          if (!origin.isCurrent()) return
          setEmail('')
          setAccess(newInvitation)
          await afterWrite()
        },
      )
      .catch(() => {})
  }
  /** Lists the member's active grants in the groups the change took from them, for the administrator to review. */
  const reviewGrants = async (
    member: TenantMember,
    before: AssignedRoles,
    after: AssignedRoles,
  ) => {
    if (!canManageGrants || !origin.isCurrent() || !narrowsAccess(before, after)) return
    try {
      const now = Date.now()
      const grants = (
        await fetchMemberPrivateAccessGrants(api.baseUrl, id, member.userId, origin.credential())
      ).filter(
        (grant) =>
          !grant.revoked &&
          Date.parse(grant.expiresAtUtc) > now &&
          losesGroup(before, after, grant.resourceGroupId),
      )
      if (origin.isCurrent() && grants.length) {
        setStranded({ email: member.email, grants })
        notifications.publish(
          `${grants.length} Private Access grant${grants.length === 1 ? '' : 's'} of ${member.email} stay. Review them at the top of Members.`,
        )
      }
    } catch {
      if (origin.isCurrent())
        notifications.publish(
          `Private Access grants of ${member.email} could not be read. Review them before relying on the change.`,
        )
    }
  }
  const changeMember = (member: TenantMember, next: AssignedRoles | 'remove') => {
    if (
      !canManageMembers ||
      !healthy ||
      (!canManageOwners &&
        (member.role === 'Owner' || (next !== 'remove' && next.role === 'Owner')))
    )
      return
    let before: AssignedRoles | null = null
    // A later change makes the listed grants stale: giving a role back, or removal revoking them.
    setStranded(null)
    setEditFailure(null)
    void mutation
      .run(
        async (signal) => {
          const current = await members.refresh()
          if (!origin.isCurrent() || !current)
            throw new Error('Refresh members before changing access.')
          const selected = current.find((item) => item.id === member.id)
          if (!selected || selected.revision !== member.revision) {
            rebase(selected)
            throw new Error(
              'This membership changed. Review the current access before saving again.',
            )
          }
          if (
            selected.role === 'Owner' &&
            (next === 'remove' || next.role !== 'Owner') &&
            current.filter((item) => item.role === 'Owner').length === 1
          )
            throw new Error('A tenant must retain at least one owner.')
          before = selected
          return next === 'remove'
            ? removeTenantMember(api.baseUrl, id, member.id, origin.credential(), signal)
            : updateTenantMember(
                api.baseUrl,
                id,
                member.id,
                next,
                selected.revision,
                origin.credential(),
                signal,
              )
        },
        async () => {
          if (origin.isCurrent()) {
            setRemoval(null)
            setEditing(null)
            await afterWrite()
            // Ending the membership ends its grants as well; only a narrower access leaves grants behind.
            if (before && next !== 'remove') await reviewGrants(member, before, next)
          }
        },
      )
      .catch(async (failure: unknown) => {
        if (next === 'remove' || !origin.isCurrent()) return
        setEditFailure(failureText(failure))
        // A refused save (for example a 409) re-reads the member so the next save names its revision.
        rebase(
          (await members.refresh().catch(() => undefined))?.find((item) => item.id === member.id),
        )
      })
  }
  const changeInvitation = (
    invitation: TenantInvitation,
    action: 'resend' | 'revoke' | AssignedRoles,
  ) => {
    if (
      !canManageMembers ||
      !inviteHealthy ||
      (!canManageOwners &&
        (invitation.role === 'Owner' || (typeof action !== 'string' && action.role === 'Owner')))
    )
      return
    const command = {
      id: invitation.id,
      revision: invitation.revision,
      role: invitation.role,
      groups: JSON.stringify(invitation.resourceGroupRoles),
      action,
    }
    setEditFailure(null)
    void mutation
      .run(
        async (signal) => {
          const current = await invitations.refresh()
          if (!origin.isCurrent() || !current)
            throw new Error('Refresh invitations before changing them.')
          const selected = current.find((item) => item.id === command.id)
          if (
            !selected ||
            selected.revision !== command.revision ||
            selected.role !== command.role ||
            // Deleting a group ends its roles here without a new revision.
            JSON.stringify(selected.resourceGroupRoles) !== command.groups ||
            selected.status !== 'Pending'
          ) {
            if (selected?.status === 'Pending') rebase(selected)
            throw new Error('This invitation changed. Review it before continuing.')
          }
          return changeTenantInvitation(
            api.baseUrl,
            id,
            command.id,
            command.action,
            command.revision,
            origin.credential(),
            signal,
          )
        },
        async () => {
          if (origin.isCurrent()) setEditing(null)
          await afterWrite()
        },
      )
      .catch(async (failure: unknown) => {
        if (typeof action === 'string' || !origin.isCurrent()) return
        setEditFailure(failureText(failure))
        const fresh = (await invitations.refresh().catch(() => undefined))?.find(
          (item) => item.id === command.id,
        )
        if (fresh?.status === 'Pending') rebase(fresh)
      })
  }
  const revokeGrant = (grant: ManagedPrivateAccessGrant) => {
    if (!canManageGrants) return
    void mutation
      .run(
        (signal) =>
          revokePrivateAccessGrant(api.baseUrl, id, grant.id, origin.credential(), signal),
        () => {
          if (!origin.isCurrent()) return
          setStranded((current) => {
            const grants = current?.grants.filter((item) => item.id !== grant.id) ?? []
            return current && grants.length ? { ...current, grants } : null
          })
          notifications.publish('Private Access grant revoked.')
        },
      )
      .catch(() => {})
  }
  const owners = (members.resource ?? []).filter((item) => item.role === 'Owner').length
  const editProblem =
    editing &&
    (accessProblem(editing.draft) ??
      (editing.kind === 'member' &&
      editing.item.role === 'Owner' &&
      editing.draft.role !== 'Owner' &&
      owners === 1
        ? 'A tenant must retain at least one owner.'
        : null))
  const rows = members.resource ?? []
  return (
    <section>
      <h1>Members</h1>
      {members.error && <Notice tone="error">{members.error}</Notice>}
      {Boolean(mutation.error) && !removal && !editing && (
        <Notice tone="error">{failureText(mutation.error)}</Notice>
      )}
      {stranded && (
        <section aria-labelledby="stranded-grants-title">
          <h2 id="stranded-grants-title" ref={strandedHeading} tabIndex={-1}>
            Private Access grants that stay
          </h2>
          <Notice>
            {stranded.email} no longer has a role in the groups below. Their Private Access grants
            there remain valid until they expire or are revoked.
          </Notice>
          <DataTable
            label="Grants of the member that stay"
            items={stranded.grants}
            itemKey={(grant) => grant.id}
            rowTestId={(grant) => `stranded-grant-${grant.id}`}
            columns={[
              {
                id: 'resource',
                label: 'Resource',
                render: (grant) => grant.resourceName ?? grant.resourceId,
              },
              {
                id: 'group',
                label: 'Resource group',
                render: (grant) => groupNames.get(grant.resourceGroupId) ?? 'Unlisted group',
              },
              { id: 'endpoint', label: 'Endpoint', render: (grant) => grant.endpointId },
              {
                id: 'expires',
                label: 'Expires',
                render: (grant) => new Date(grant.expiresAtUtc).toLocaleString(),
              },
              {
                id: 'actions',
                label: 'Actions',
                render: (grant) => (
                  <Button
                    variant="danger"
                    aria-label={`Revoke the grant to ${grant.resourceName ?? grant.resourceId}`}
                    disabled={mutation.busy}
                    onClick={() => revokeGrant(grant)}
                  >
                    Revoke
                  </Button>
                ),
              },
            ]}
          />
          <Button onClick={() => setStranded(null)}>Keep these grants</Button>
        </section>
      )}
      {members.isInitialLoading ? (
        <EmptyState title="Loading members…" />
      ) : (
        <DataTable
          label="Tenant members"
          items={rows}
          itemKey={(member) => member.id}
          rowTestId={(member) => `tenant-member-${member.id}`}
          columns={[
            { id: 'email', label: 'Email address', render: (member) => member.email },
            {
              id: 'access',
              label: 'Access',
              render: (member) => describeAccess(member, groupNames),
            },
            {
              id: 'default',
              label: 'Default tenant',
              render: (member) => (member.isDefault ? <StatusBadge>Default</StatusBadge> : '—'),
            },
            {
              id: 'actions',
              label: 'Actions',
              render: (member) => {
                const lastOwner =
                  member.role === 'Owner' &&
                  rows.filter((item) => item.role === 'Owner').length === 1
                return canManageMembers && (canManageOwners || member.role !== 'Owner') ? (
                  <div className="row-actions">
                    <Button
                      aria-label={`Edit access of ${member.email}`}
                      disabled={mutation.busy || !healthy}
                      onClick={() => openEditor({ kind: 'member', item: member, draft: member })}
                    >
                      Edit access
                    </Button>
                    <Button
                      variant="danger"
                      disabled={mutation.busy || !healthy || lastOwner}
                      onClick={() => {
                        mutation.clearError()
                        setRemoval(member)
                      }}
                    >
                      Remove
                    </Button>
                    {lastOwner && <span>Last owner</span>}
                  </div>
                ) : (
                  '—'
                )
              },
            },
          ]}
        />
      )}
      {canManageMembers && (
        <>
          <h2>Invite member</h2>
          <form
            onSubmit={(event) => {
              event.preventDefault()
              submit()
            }}
          >
            <RequiredFieldsNote />
            <Field label="Email address">
              <input
                type="email"
                required
                maxLength={254}
                value={email}
                onChange={(event) => setEmail(event.target.value)}
                disabled={mutation.busy}
              />
            </Field>
            <AccessEditor
              value={access}
              groups={groups.items}
              canManageOwners={canManageOwners}
              disabled={mutation.busy}
              onChange={setAccess}
            />
            {(email.trim() || !sameAccess(access, newInvitation)) && accessProblem(access) && (
              <Notice tone="error">{accessProblem(access)}</Notice>
            )}
            <Button
              type="submit"
              variant="primary"
              disabled={
                mutation.busy ||
                !healthy ||
                !inviteHealthy ||
                !email.trim() ||
                Boolean(accessProblem(access))
              }
            >
              Send invitation
            </Button>
          </form>
          <h2>Invitations</h2>
          {invitations.error && <Notice tone="error">{invitations.error}</Notice>}
          <DataTable
            label="Tenant invitations"
            items={invitations.resource ?? []}
            itemKey={(invitation) => invitation.id}
            rowTestId={(invitation) => `tenant-invitation-${invitation.id}`}
            columns={[
              { id: 'email', label: 'Email address', render: (invitation) => invitation.email },
              {
                id: 'access',
                label: 'Access',
                render: (invitation) => describeAccess(invitation, groupNames),
              },
              {
                id: 'status',
                label: 'Status',
                render: (invitation) =>
                  invitation.status === 'Pending' &&
                  Date.parse(invitation.expiresAtUtc) <= Date.now()
                    ? 'Expired'
                    : invitation.status,
              },
              {
                id: 'delivery',
                label: 'Delivery',
                render: (invitation) => (
                  <StatusBadge tone={invitation.deliveryStatus === 'Failed' ? 'danger' : 'neutral'}>
                    {invitation.deliveryStatus}
                  </StatusBadge>
                ),
              },
              {
                id: 'expires',
                label: 'Expires',
                render: (invitation) => new Date(invitation.expiresAtUtc).toLocaleString(),
              },
              {
                id: 'actions',
                label: 'Actions',
                render: (invitation) =>
                  invitation.status === 'Pending' &&
                  (canManageOwners || invitation.role !== 'Owner') ? (
                    <div className="row-actions">
                      <Button
                        disabled={mutation.busy || !inviteHealthy}
                        onClick={() => changeInvitation(invitation, 'resend')}
                      >
                        Resend
                      </Button>
                      <Button
                        disabled={mutation.busy || !inviteHealthy}
                        onClick={() => changeInvitation(invitation, 'revoke')}
                      >
                        Revoke
                      </Button>
                      <Button
                        aria-label={`Edit access of the invitation for ${invitation.email}`}
                        disabled={mutation.busy || !inviteHealthy}
                        onClick={() =>
                          openEditor({ kind: 'invitation', item: invitation, draft: invitation })
                        }
                      >
                        Edit access
                      </Button>
                    </div>
                  ) : (
                    '—'
                  ),
              },
            ]}
          />
        </>
      )}
      {editing && (
        <ConfirmationDialog
          title={`Access of ${editing.item.email}`}
          confirmLabel="Save access"
          busy={mutation.busy}
          confirmDisabled={Boolean(editProblem) || sameAccess(editing.draft, editing.item)}
          onCancel={() => openEditor(null)}
          onConfirm={() =>
            editing.kind === 'member'
              ? changeMember(editing.item, editing.draft)
              : changeInvitation(editing.item, editing.draft)
          }
        >
          <p>
            Roles add up: in each group the higher of the tenant-wide role and its role applies.
          </p>
          {editing.draft.resourceGroupRoles.length > 0 && <RequiredFieldsNote />}
          <AccessEditor
            value={editing.draft}
            groups={groups.items}
            canManageOwners={canManageOwners}
            disabled={mutation.busy}
            onChange={(draft) => setEditing({ ...editing, draft })}
          />
          {editProblem && <Notice tone="error">{editProblem}</Notice>}
          {editFailure && <Notice tone="error">{editFailure}</Notice>}
        </ConfirmationDialog>
      )}
      {removal && (
        <ConfirmationDialog
          title="Remove tenant member?"
          confirmLabel="Remove member"
          busy={mutation.busy}
          failure={mutation.error ? failureText(mutation.error) : null}
          onCancel={() => {
            mutation.clearError()
            setRemoval(null)
          }}
          onConfirm={() => changeMember(removal, 'remove')}
        >
          <p>{removal.email} will lose access to this tenant. Their account remains available.</p>
        </ConfirmationDialog>
      )}
    </section>
  )
}
