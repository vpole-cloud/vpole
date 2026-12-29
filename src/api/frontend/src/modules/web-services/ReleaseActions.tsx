// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState, type ReactNode } from 'react'
import { redeployWebService, rollbackWebService } from '../../api'
import { useApiScope } from '../../data/useApiScope'
import { useAppServices } from '../../shell/AppContext'
import { Button, ConfirmationDialog, Notice } from '../../ui/components'
import type { WebServiceChange } from './changeTypes'
import { isVariablesRefusal } from './settingErrors'
import type { WebService } from './types'
import { useMayDeploy } from './useMayDeploy'
import { useWebServiceMutation } from './useWebServiceMutation'
import { VariablesRefusal } from './VariablesRefusal'

/** Returns to an earlier release: only where the server would accept it. */
export function RollbackAction({
  service,
  change: { release },
  current,
  onAccepted,
}: {
  service: WebService
  change: WebServiceChange
  /** The current release that the reader sees next to this one, when the page holds it. */
  current?: number
  onAccepted: () => Promise<unknown>
}) {
  const { api } = useAppServices()
  const { credential } = useApiScope(api)
  const allowed = useMayDeploy(service)
  const [asking, setAsking] = useState(false)
  if (!allowed || !release || release.isCurrent || release.rollback !== 'Available') return null
  const { revision } = release
  return (
    <>
      <Button aria-label={`Roll back to this: release ${revision}`} onClick={() => setAsking(true)}>
        Roll back to this
      </Button>
      {asking && (
        <ReleaseQuestion
          service={service}
          current={current}
          title={`Roll back to release ${revision}?`}
          confirmLabel="Roll back"
          send={(expectedRevision, signal) =>
            rollbackWebService(
              api.baseUrl,
              service.name,
              { targetRevision: revision, expectedRevision },
              credential(),
              api.tenantId,
              signal,
            )
          }
          onClose={() => setAsking(false)}
          onAccepted={onAccepted}
        >
          <p>
            This makes a new release with the image, variables, ports and health checks of release{' '}
            {revision}.
          </p>
          <p>
            The number of instances, the size, internet access and the addresses stay as they are
            now. Data in databases and the values of secrets do not change back. A tag of an image
            can point to a newer image than it did then.
          </p>
        </ReleaseQuestion>
      )}
    </>
  )
}

/** Asks before the current configuration is deployed again. */
export function DeployAgainQuestion({
  service,
  unsaved,
  onClose,
  onAccepted,
}: {
  service: WebService
  /** What the page says about its unsaved changes, if there are any. */
  unsaved: ReactNode
  onClose: () => void
  onAccepted: () => Promise<unknown>
}) {
  const { api } = useAppServices()
  const { credential } = useApiScope(api)
  return (
    <ReleaseQuestion
      service={service}
      title={`Deploy ${service.name} again?`}
      confirmLabel="Deploy again"
      send={(expectedRevision, signal) =>
        redeployWebService(
          api.baseUrl,
          service.name,
          expectedRevision,
          credential(),
          api.tenantId,
          signal,
        )
      }
      onClose={onClose}
      onAccepted={onAccepted}
    >
      <p>
        This applies the current configuration again as a new release. It does not build the source
        again.
      </p>
      {unsaved}
    </ReleaseQuestion>
  )
}

function ReleaseQuestion({
  service,
  current = service.activeRevision,
  title,
  confirmLabel,
  send,
  onClose,
  onAccepted,
  children,
}: {
  service: WebService
  current?: number
  title: string
  confirmLabel: string
  send: (expectedRevision: number, signal: AbortSignal) => Promise<{ resourceRevision: number }>
  onClose: () => void
  onAccepted: () => Promise<unknown>
  children: ReactNode
}) {
  const { notifications } = useAppServices()
  const mutation = useWebServiceMutation(`release:${service.id}`, useMayDeploy(service))
  /** The revision that the reader saw when the question opened; the server refuses another one. */
  const [asked] = useState(current)
  const changed = asked !== service.activeRevision
  return (
    <ConfirmationDialog
      title={title}
      confirmLabel={confirmLabel}
      busy={mutation.busy}
      confirmDisabled={changed}
      onCancel={onClose}
      onConfirm={() =>
        void mutation
          .run(
            (signal) => send(asked, signal),
            async (accepted) => {
              notifications.publish(
                `Release ${accepted.resourceRevision} of ${service.name} was accepted.`,
              )
              await onAccepted()
              onClose()
            },
          )
          // The server refuses an outdated question, so the page behind it is read again.
          .catch(() => onAccepted())
      }
    >
      {children}
      {!changed && <p>This replaces release {asked}, which is the newest one now.</p>}
      {changed && !mutation.busy && (
        <Notice tone="error">
          The service has another release now. Close this and look at its deployments again.
        </Notice>
      )}
      {mutation.error instanceof Error && (
        <Notice tone="error">
          {isVariablesRefusal(mutation.error) ? (
            <VariablesRefusal service={service} error={mutation.error} />
          ) : (
            mutation.error.message
          )}
        </Notice>
      )}
    </ConfirmationDialog>
  )
}
