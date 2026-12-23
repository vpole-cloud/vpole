// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useEffect, useState } from 'react'
import { ApiError, completeGitHubInstallation } from '../../api'
import { useApiScope } from '../../data/useApiScope'
import { confirmGitHubSetup, hasGitHubConfirmation } from './gitHubConfirmation'
import { readIntegrationNavigation, type GitHubConnectionNotice } from './integrationsState'

/** Finishes a GitHub setup that returned to the console, and reports the result as a notice. */
export function useGitHubConfirmation(api: { baseUrl: string; token?: string; tenantId?: string }) {
  const origin = useApiScope(api)
  const { baseUrl, tenantId } = api
  const [notice, setNotice] = useState<GitHubConnectionNotice | null>(() =>
    hasGitHubConfirmation()
      ? { status: 'confirming' }
      : readIntegrationNavigation(window.location.search).githubNotice,
  )
  useEffect(() => {
    let current = true
    confirmGitHubSetup(origin.identity, async (confirmationToken) => {
      const completed = await completeGitHubInstallation(
        baseUrl,
        confirmationToken,
        origin.credential(),
        tenantId,
      )
      return completed.connectionId
    })?.then(
      (connectionId) => {
        if (!current) return
        setNotice({ status: 'connected', connectionId })
        void origin.session.client.invalidateQueries({ queryKey: origin.key(['git']) })
      },
      (error: unknown) => {
        if (current)
          setNotice({ status: 'error', reason: error instanceof ApiError ? error.code : '' })
      },
    )
    return () => {
      current = false
    }
  }, [origin, baseUrl, tenantId])
  return { notice, dismiss: () => setNotice(null) }
}
