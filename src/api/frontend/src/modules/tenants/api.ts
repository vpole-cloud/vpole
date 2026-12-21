// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { buildHeaders, fetchJson, sendJson, sendWithoutResponse } from '../../api/transport'
import type {
  AssignedRoles,
  InvitationAccepted,
  InvitationPreview,
  TenantInvitation,
  TenantMember,
  TenantOwnerRecovery,
} from './types'

/** The body names both fields explicitly: the API refuses a write that leaves one out. */
const assignedRoles = ({ role, resourceGroupRoles }: AssignedRoles): AssignedRoles => ({
  role,
  resourceGroupRoles,
})
const tenantRoute = (baseUrl: string, tenantId: string) =>
  `${baseUrl}/api/v1/tenants/${encodeURIComponent(tenantId)}`
export const fetchTenantMembers = (
  baseUrl: string,
  tenantId: string,
  token?: string,
  signal?: AbortSignal,
) =>
  fetchJson<TenantMember[]>(`${tenantRoute(baseUrl, tenantId)}/members`, {
    headers: buildHeaders(token),
    signal,
  })
export const fetchTenantInvitations = (
  baseUrl: string,
  tenantId: string,
  token?: string,
  signal?: AbortSignal,
) =>
  fetchJson<TenantInvitation[]>(`${tenantRoute(baseUrl, tenantId)}/invitations`, {
    headers: buildHeaders(token),
    signal,
  })
export const inviteTenantMember = (
  baseUrl: string,
  tenantId: string,
  email: string,
  roles: AssignedRoles,
  token?: string,
  signal?: AbortSignal,
) =>
  sendJson<TenantInvitation>(`${tenantRoute(baseUrl, tenantId)}/invitations`, {
    method: 'POST',
    headers: buildHeaders(token),
    body: JSON.stringify({ email, ...assignedRoles(roles) }),
    signal,
  })
export const changeTenantInvitation = (
  baseUrl: string,
  tenantId: string,
  invitationId: string,
  action: 'resend' | 'revoke' | AssignedRoles,
  expectedRevision: number,
  token?: string,
  signal?: AbortSignal,
) => {
  const roles = typeof action === 'string' ? null : action
  return sendJson<TenantInvitation>(
    `${tenantRoute(baseUrl, tenantId)}/invitations/${encodeURIComponent(invitationId)}${roles ? '' : `/${action as string}`}`,
    {
      method: roles ? 'PUT' : 'POST',
      headers: buildHeaders(token),
      body: JSON.stringify({ ...(roles && assignedRoles(roles)), expectedRevision }),
      signal,
    },
  )
}
export const updateTenantMember = (
  baseUrl: string,
  tenantId: string,
  memberId: string,
  roles: AssignedRoles,
  expectedRevision: number,
  token?: string,
  signal?: AbortSignal,
) =>
  sendJson<TenantMember>(
    `${tenantRoute(baseUrl, tenantId)}/members/${encodeURIComponent(memberId)}`,
    {
      method: 'PUT',
      headers: buildHeaders(token),
      body: JSON.stringify({ ...assignedRoles(roles), expectedRevision }),
      signal,
    },
  )
export const removeTenantMember = (
  baseUrl: string,
  tenantId: string,
  memberId: string,
  token?: string,
  signal?: AbortSignal,
) =>
  sendWithoutResponse(`${tenantRoute(baseUrl, tenantId)}/members/${encodeURIComponent(memberId)}`, {
    method: 'DELETE',
    headers: buildHeaders(token),
    signal,
  })
export function invitationAction<T>(
  baseUrl: string,
  action: 'preview' | 'onboarding' | 'accept',
  invitationToken: string,
  token?: string,
  signal?: AbortSignal,
) {
  return sendJson<T>(`${baseUrl}/api/v1/tenant-invitations/${action}`, {
    method: 'POST',
    headers: buildHeaders(token),
    body: JSON.stringify({ token: invitationToken }),
    signal,
  })
}
export const previewTenantInvitation = (baseUrl: string, secret: string, signal?: AbortSignal) =>
  invitationAction<InvitationPreview>(baseUrl, 'preview', secret, undefined, signal)
export const acceptTenantInvitation = (
  baseUrl: string,
  secret: string,
  token?: string,
  signal?: AbortSignal,
) => invitationAction<InvitationAccepted>(baseUrl, 'accept', secret, token, signal)
/** Platform administrators restore an Owner without a tenant header or membership. */
export const recoverTenantOwner = (
  baseUrl: string,
  tenantId: string,
  email: string,
  reason: string,
  token?: string,
  signal?: AbortSignal,
) =>
  sendJson<TenantOwnerRecovery>(
    `${baseUrl}/api/v1/platform/tenants/${encodeURIComponent(tenantId)}/owner-recovery`,
    {
      method: 'POST',
      headers: buildHeaders(token),
      body: JSON.stringify({ email, reason }),
      signal,
    },
  )
