// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState, type ReactNode } from 'react'
import { useApiScope } from '../../data/useApiScope'
import { useScopedMutation } from '../../hooks/useScopedMutation'
import { useAppServices } from '../../shell/AppContext'
import { ConfirmationDialog, Notice } from '../../ui/components'
import { redeployFunction } from './api'
import { saveRefusal } from './configurationModel'
import type { FunctionApp, FunctionRelease } from './types'

/** Asks before the newest configuration runs again as a new release. */
export function DeployAgainQuestion({
  app,
  newest,
  live,
  unsaved,
  onClose,
  onAccepted,
  onRefused,
}: {
  app: FunctionApp
  /** The newest release, whose configuration runs again. It can have failed. */
  newest: FunctionRelease
  /** The release that answers calls and starts timers now. */
  live: FunctionRelease | null
  /** What the page says about its unsaved changes, if there are any. */
  unsaved: ReactNode
  onClose: () => void
  onAccepted: () => Promise<unknown>
  onRefused: () => Promise<unknown>
}) {
  const { api, notifications } = useAppServices()
  const { credential, identity } = useApiScope(api)
  const mutation = useScopedMutation(`${identity}:${app.id}`)
  /**
   * The release that the question named when it opened, and the version that the server must still have. The releases
   * are a read of their own, so they can be older than the function.
   */
  const [settingsOf] = useState(newest.revisionNumber)
  const changed = settingsOf !== app.revision
  // Only failed runs of the live release can be retried now.
  const losesRetries = live?.spec.handlers.some(({ trigger }) => trigger.type === 'timer')
  const starting = Boolean(app.pendingRevisionId)
  const refusal = saveRefusal(mutation.error, true)
  return (
    <ConfirmationDialog
      title={`Deploy ${app.name} again?`}
      confirmLabel="Deploy again"
      confirmVariant="primary"
      busy={mutation.busy}
      confirmDisabled={changed || starting}
      failure={refusal}
      onCancel={onClose}
      onConfirm={() =>
        void mutation
          .run(
            (signal) =>
              redeployFunction(
                api.baseUrl,
                { id: app.id, name: app.name, revision: settingsOf },
                credential(),
                api.tenantId,
                signal,
              ),
            async ({ revisionNumber }) => {
              notifications.publish(
                `Release ${revisionNumber} of ${app.name} starts now, with the settings of release ${settingsOf}.`,
              )
              onClose()
              await onAccepted()
            },
          )
          // Whatever the server refused, the page must show what the function is now.
          .catch(() => void onRefused())
      }
    >
      <p>
        This starts a new release with the settings of release {settingsOf}.
        {live && ` Release ${live.revisionNumber} stays live until the new one is ready.`}
      </p>
      <p>
        Use it after a secret changed while instances keep running, or after the platform changed
        where telemetry is sent.
      </p>
      <p>A new image with the same tag may not be used. Give a new build a new tag.</p>
      {losesRetries && (
        <p>
          When the new release is live, failed runs of the releases before it can no longer be
          retried.
        </p>
      )}
      {app.gitOps && (
        <p>
          A Git plan that includes this function and waits for approval becomes outdated and has to
          be made again.
        </p>
      )}
      {unsaved}
      {!mutation.busy && !refusal && (changed || starting) && (
        <Notice>
          {starting
            ? 'A release is starting. Deploy again when it has finished.'
            : 'The function has another release now. Close this and look at Deployments again.'}
        </Notice>
      )}
    </ConfirmationDialog>
  )
}
