// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useWebServiceEligibility } from './useWebServiceEligibility'
import { useAppServices } from '../../shell/AppContext'
import { useScopedMutation } from '../../hooks/useScopedMutation'
import { invalidateWebServiceState } from './invalidate'
import { useApiScope } from '../../data/useApiScope'
import { useState } from 'react'
import {
  createWebService,
  deleteWebService,
  retryResourceDeployment,
  updateWebService,
  updateWebServiceScale,
} from '../../api'
import type {
  LoadStatus,
  WebService,
  WebServiceDeployment,
  WebServiceInput,
  WebServiceScale,
} from '../../types'
import { useWebServiceInventory } from './useWebServiceInventory'
import { resourceDeploymentPermissions } from '../operations/permissions'
import { webServicePermissions } from './permissions'

interface UseWebServicesManagerOptions {
  apiBaseUrl: string
  token?: string
  tenantId?: string
  enabled: boolean
  refreshAfterMutation?: boolean
  pageNumber?: number
  pageSize?: number
  search?: string
  active?: boolean
  resourceGroupId?: string
}

const errorMessage = (error: unknown, fallback: string) =>
  error instanceof Error ? error.message : fallback

export function useWebServicesManager({
  apiBaseUrl,
  token,
  tenantId,
  enabled,
  refreshAfterMutation = true,
  pageNumber,
  pageSize,
  search,
  active = true,
  resourceGroupId,
}: UseWebServicesManagerOptions) {
  const { tenant } = useAppServices()
  const scope = useApiScope({ baseUrl: apiBaseUrl, token, tenantId })
  const { credential, isCurrent } = scope
  const inGroup = { resourceGroupId }
  const canWrite = tenant.can(webServicePermissions.write, inGroup)
  const canDelete = tenant.can(webServicePermissions.delete, inGroup)
  const canRetry = tenant.can(resourceDeploymentPermissions.write, inGroup)
  // A permission change in the service's group fences pending writes. The catalog has no one group: its
  // `remove` checks the row's group before it starts.
  const mutation = useScopedMutation(
    `${scope.identity}:web-service-write:${canWrite}:${canDelete}:${canRetry}`,
  )
  const { items, page, isCurrentPage, isUnconfirmed, status, error, failure, refresh, removeItem } =
    useWebServiceInventory({ apiBaseUrl, token, tenantId, enabled, pageNumber, pageSize, search })
  const [submitStatus, setSubmitStatus] = useState<LoadStatus>('idle')
  const [submitError, setSubmitError] = useState('')
  const [deletingId, setDeletingId] = useState<string | null>(null)
  const eligibility = useWebServiceEligibility(
    { baseUrl: apiBaseUrl, token, tenantId },
    active && canWrite,
    resourceGroupId,
  )
  const submit = async <T>(action: () => Promise<T>, fallback: string, permitted = canWrite) => {
    if (!permitted) throw new Error('Your access does not allow changing this.')
    try {
      const accepted = await mutation.run(
        async () => {
          setSubmitStatus('loading')
          setSubmitError('')
          return { value: await action() }
        },
        async () => {
          setSubmitStatus('success')
          await invalidateWebServiceState(scope)
          if (refreshAfterMutation && isCurrent()) await refresh()
        },
      )
      if (!accepted || !isCurrent()) throw new DOMException('Aborted', 'AbortError')
      return accepted.value
    } catch (failure) {
      if (!isCurrent()) throw new DOMException('Aborted', 'AbortError')
      if (!(failure instanceof DOMException && failure.name === 'AbortError')) {
        setSubmitStatus('error')
        setSubmitError(errorMessage(failure, fallback))
      }
      throw failure
    }
  }

  const create = async (input: WebServiceInput) => {
    return submit(
      () => createWebService(apiBaseUrl, input, credential(), tenantId),
      'Unable to create the web service.',
    )
  }

  const update = async (id: string, input: WebServiceInput) => {
    return submit(
      () => updateWebService(apiBaseUrl, id, input, credential(), tenantId),
      'Unable to update the web service.',
    )
  }

  const updateScale = (service: WebService, scale: WebServiceScale) =>
    submit(
      () => updateWebServiceScale(apiBaseUrl, service, scale, credential(), tenantId),
      'Unable to update the deployment.',
    )

  const retryDeployment = (placement: WebServiceDeployment) =>
    submit(
      () =>
        retryResourceDeployment(
          apiBaseUrl,
          placement.deploymentId,
          placement.deploymentRevision,
          placement.desiredOperation,
          credential(),
          tenantId,
        ),
      'Unable to retry the deployment.',
      canRetry,
    )

  const remove = async (id: string, groupId = resourceGroupId) => {
    setDeletingId(id)
    setSubmitError('')
    try {
      await submit(
        () => deleteWebService(apiBaseUrl, id, credential(), tenantId),
        'Unable to delete the web service.',
        tenant.can(webServicePermissions.delete, { resourceGroupId: groupId }),
      )
      if (!isCurrent()) throw new DOMException('Aborted', 'AbortError')
      removeItem(id)
    } catch (submitErrorValue) {
      if (!isCurrent()) throw new DOMException('Aborted', 'AbortError')
      setSubmitError(errorMessage(submitErrorValue, 'Unable to delete the web service.'))
      throw submitErrorValue
    } finally {
      if (isCurrent()) setDeletingId(null)
    }
  }

  return {
    items,
    page,
    isCurrentPage,
    isUnconfirmed,
    failure,
    status,
    error,
    submitStatus: mutation.busy
      ? ('loading' as const)
      : submitStatus === 'loading'
        ? ('idle' as const)
        : submitStatus,
    submitError,
    deletingId,
    ...eligibility,
    refresh,
    create,
    update,
    remove,
    updateScale,
    retryDeployment,
  }
}
