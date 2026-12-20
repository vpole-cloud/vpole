// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useEffect, useState } from 'react'
import type { TenantRole } from '../../api/types'
import { useAppServices } from '../../shell/AppContext'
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
import { tenantMemberPermissions } from './permissions'
import type { AssignedRoles, TenantInvitation, TenantMember } from './types'

const roles: TenantRole[] = ['Viewer', 'Member', 'Admin', 'Owner']
function RoleActions({
  current,
  canManageOwners,
  disabled,
  label,
  save,
}: {
  /** Null without a tenant-wide role; saving one grants it and keeps the roles in single groups. */
  current: TenantRole | null
  canManageOwners: boolean
  disabled: boolean
  label: string
  save: (role: TenantRole) => void
}) {
  const [role, setRole] = useState<TenantRole>(current ?? 'Viewer')
  return (
    <>
      <select
        aria-label={label}
        value={role}
        disabled={disabled}
        onChange={(event) => setRole(event.target.value as TenantRole)}
      >
        {roles
          .filter((item) => canManageOwners || item !== 'Owner')
          .map((item) => (
            <option key={item}>{item}</option>
          ))}
      </select>
      <Button disabled={disabled || role === current} onClick={() => save(role)}>
        Change role
      </Button>
    </>
  )
}
export function MembersView() {
  const app = useAppServices()
  if (!app.tenant.active) return <EmptyState title="Select an available tenant." />
  const canManageMembers = app.tenant.can(tenantMemberPermissions.membersManage)
  const canManageOwners = app.tenant.can(tenantMemberPermissions.ownersManage)
  // A permission change starts over, so no draft or confirmation outlives the authority it needed.
  return (
    <TenantAccessGate title="Members" permission={tenantMemberPermissions.membersRead}>
      <MembersContent
        key={`${app.auth.userId}:${app.tenant.active.id}:${canManageMembers}:${canManageOwners}`}
        canManageMembers={canManageMembers}
        canManageOwners={canManageOwners}
      />
    </TenantAccessGate>
  )
}
/**
 * `canManageMembers` and `canManageOwners` are the `pole/tenants.members.manage` and `pole/tenants.owners.manage`
 * permissions. Member roles are shown and edited here, and the last-Owner rule is a domain rule;
 * neither authorizes the reader.
 */
function MembersContent({
  canManageMembers,
  canManageOwners,
}: {
  canManageMembers: boolean
  canManageOwners: boolean
}) {
  const { api, tenant, notifications, navigation } = useAppServices()
  const id = tenant.active!.id
  const origin = useProviderInvalidation(api)
  const mutation = useScopedMutation(`${origin.identity}:${canManageMembers}:${canManageOwners}`)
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
  const [role, setRole] = useState<TenantRole>('Viewer')
  const [removal, setRemoval] = useState<TenantMember | null>(null)
  const healthy = hasHealthyCurrentQueryData(members)
  const inviteHealthy = hasHealthyCurrentQueryData(invitations)
  const registerUnsavedChanges = navigation.registerUnsavedChanges
  useEffect(
    () => (email.trim() ? registerUnsavedChanges('member invitation') : undefined),
    [email, registerUnsavedChanges],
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
    if (!canManageMembers || !healthy || !inviteHealthy) return
    const command = { email: email.trim(), role }
    void mutation
      .run(
        (signal) =>
          inviteTenantMember(
            api.baseUrl,
            id,
            command.email,
            { role: command.role, resourceGroupRoles: [] },
            origin.credential(),
            signal,
          ),
        async () => {
          if (!origin.isCurrent()) return
          setEmail('')
          setRole('Viewer')
          await afterWrite()
        },
      )
      .catch(() => {})
  }
  const changeMember = (member: TenantMember, next: TenantRole | 'remove') => {
    if (
      !canManageMembers ||
      !healthy ||
      (!canManageOwners && (member.role === 'Owner' || next === 'Owner'))
    )
      return
    void mutation
      .run(
        async (signal) => {
          const current = await members.refresh()
          if (!origin.isCurrent() || !current)
            throw new Error('Refresh members before changing access.')
          const selected = current.find((item) => item.id === member.id)
          if (!selected || selected.revision !== member.revision)
            throw new Error('This membership changed. Review the current role before continuing.')
          if (
            selected.role === 'Owner' &&
            current.filter((item) => item.role === 'Owner').length === 1
          )
            throw new Error('A tenant must retain at least one owner.')
          return next === 'remove'
            ? removeTenantMember(api.baseUrl, id, member.id, origin.credential(), signal)
            : updateTenantMember(
                api.baseUrl,
                id,
                member.id,
                { ...selected, role: next },
                selected.revision,
                origin.credential(),
                signal,
              )
        },
        async () => {
          if (origin.isCurrent()) {
            setRemoval(null)
            await afterWrite()
          }
        },
      )
      .catch(() => {})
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
    void mutation
      .run(async (signal) => {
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
        )
          throw new Error('This invitation changed. Review it before continuing.')
        return changeTenantInvitation(
          api.baseUrl,
          id,
          command.id,
          command.action,
          command.revision,
          origin.credential(),
          signal,
        )
      }, afterWrite)
      .catch(() => {})
  }
  const rows = members.resource ?? []
  return (
    <section>
      <h1>Members</h1>
      {members.error && <Notice tone="error">{members.error}</Notice>}
      {Boolean(mutation.error) && (
        <Notice tone="error">
          {mutation.error instanceof Error
            ? mutation.error.message
            : 'The action could not be completed.'}
        </Notice>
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
            { id: 'role', label: 'Role', render: (member) => member.role ?? 'Selected groups' },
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
                    <RoleActions
                      key={`${member.id}:${member.revision}`}
                      current={member.role}
                      canManageOwners={canManageOwners}
                      label={`Role for ${member.email}`}
                      disabled={mutation.busy || !healthy || lastOwner}
                      save={(next) => changeMember(member, next)}
                    />
                    <Button
                      variant="danger"
                      disabled={mutation.busy || !healthy || lastOwner}
                      onClick={() => setRemoval(member)}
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
            <Field label="Role">
              <select
                value={role}
                onChange={(event) => setRole(event.target.value as TenantRole)}
                disabled={mutation.busy}
              >
                {roles
                  .filter((item) => canManageOwners || item !== 'Owner')
                  .map((item) => (
                    <option key={item}>{item}</option>
                  ))}
              </select>
            </Field>
            <Button
              type="submit"
              variant="primary"
              disabled={mutation.busy || !healthy || !inviteHealthy || !email.trim()}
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
                id: 'role',
                label: 'Role',
                render: (invitation) => invitation.role ?? 'Selected groups',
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
                      <RoleActions
                        key={`${invitation.id}:${invitation.revision}`}
                        current={invitation.role}
                        canManageOwners={canManageOwners}
                        label={`Invitation role for ${invitation.email}`}
                        disabled={mutation.busy || !inviteHealthy}
                        save={(next) => changeInvitation(invitation, { ...invitation, role: next })}
                      />
                    </div>
                  ) : (
                    '—'
                  ),
              },
            ]}
          />
        </>
      )}
      {removal && (
        <ConfirmationDialog
          title="Remove tenant member?"
          confirmLabel="Remove member"
          busy={mutation.busy}
          onCancel={() => setRemoval(null)}
          onConfirm={() => changeMember(removal, 'remove')}
        >
          <p>{removal.email} will lose access to this tenant. Their account remains available.</p>
        </ConfirmationDialog>
      )}
    </section>
  )
}
