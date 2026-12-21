// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { buildHeaders, fetchJson, sendWithoutResponse } from '../../api/transport'
import type { ManagedPrivateAccessGrant } from './types'

const grantsRoute = (baseUrl: string) => `${baseUrl}/api/v1/private-access/grants`

/** Every grant of one member in the active tenant, expired and revoked ones included. */
export const fetchMemberPrivateAccessGrants = (
  baseUrl: string,
  tenantId: string,
  subjectUserId: string,
  token?: string,
  signal?: AbortSignal,
) =>
  fetchJson<ManagedPrivateAccessGrant[]>(
    `${grantsRoute(baseUrl)}/manage?subjectUserId=${encodeURIComponent(subjectUserId)}`,
    { headers: buildHeaders(token, tenantId), signal },
  )

export const revokePrivateAccessGrant = (
  baseUrl: string,
  tenantId: string,
  grantId: string,
  token?: string,
  signal?: AbortSignal,
) =>
  sendWithoutResponse(`${grantsRoute(baseUrl)}/${encodeURIComponent(grantId)}`, {
    method: 'DELETE',
    headers: buildHeaders(token, tenantId),
    signal,
  })
