// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useEffect, useState } from 'react'
import { useAppServices } from '../../shell/AppContext'
import { useUnsavedChanges } from '../../shell/useUnsavedChanges'
import { Button, Notice } from '../../ui/components'
import { safeGitOpsError, updateSource } from './api'
import { reapplySourceDraft, sourceDirty, sourceDraft } from './configurationModel'
import { settingsEqual } from './model'
import { newPlan, taskQuery } from './pages'
import { previewActivityAllowed } from './previewModel'
import { SyncFields } from './SyncFields'
import { directoryName, intervalText, pruneWords, repositoryName } from './texts'
import type { GitOpsSource } from './types'
import { useGitOpsMutation } from './useGitOpsQuery'

/** The settings of a source. Where it reads from and who manages its resources change with a plan. */
export function SourceConfiguration({
  source,
  canManage,
  healthy,
  onDirtyChange,
  onRefresh,
}: {
  source: GitOpsSource
  canManage: boolean
  /** The last read of the source succeeded. */
  healthy: boolean
  onDirtyChange: (dirty: boolean) => void
  onRefresh: () => void
}) {
  const { navigation, notifications } = useAppServices()
  const mutation = useGitOpsMutation(`${source.id}:settings`, canManage)
  const [state, setState] = useState(() => sourceDraft(source))
  const [error, setError] = useState('')
  // What was sent without a clear answer. Only the same request may follow it.
  const [unanswered, setUnanswered] = useState<Parameters<typeof updateSource>[1] | null>(null)
  const start = (next = sourceDraft(source)) => {
    setState(next)
    setUnanswered(null)
    setError('')
  }
  const scope = `${mutation.origin.identity}:${source.id}:${canManage}`
  const [previousScope, setPreviousScope] = useState(scope)
  if (previousScope !== scope) {
    setPreviousScope(scope)
    start()
  }
  const changed = sourceDirty(state)
  const newer = source.revision > state.baseline.revision
  // Nothing to decide when the newer source already has what the form asks for.
  if (newer && settingsEqual(source, changed || unanswered ? state.draft : source)) start()
  // Right after a save the source that was read last is older than the saved one.
  const waiting = state.baseline.revision > source.revision
  const dirty = changed || unanswered !== null
  useUnsavedChanges(dirty, 'Settings of the GitOps source')
  useEffect(() => {
    onDirtyChange(dirty)
    return () => onDirtyChange(false)
  }, [dirty, onDirtyChange])
  const { repository, activity } = source
  const canEdit = canManage && (activity === 'Active' || activity === 'Paused')
  const save = async () => {
    if (!canEdit || !healthy || newer || waiting || !dirty) return
    const command = unanswered ?? {
      sourceId: source.id,
      expectedRevision: state.baseline.revision,
      ...state.draft,
    }
    const first = unanswered === null
    setUnanswered(command)
    setError('')
    try {
      await mutation.run(
        (api, signal) => updateSource(api, command, signal),
        (saved) => {
          start(sourceDraft(saved))
          notifications.publish('The settings were saved.')
        },
      )
    } catch (failure) {
      const safe = safeGitOpsError(failure)
      setError(safe.message)
      if (first && safe.status > 0 && safe.status < 500) setUnanswered(null)
      if (safe.status === 409) onRefresh()
    }
  }
  const task = (id: string) =>
    navigation.href('gitops', source.id, 'plans', newPlan) + taskQuery(id)
  return (
    <>
      <section className="panel" aria-label="Syncing">
        <h2 className="panel__title">Syncing</h2>
        {canEdit ? (
          <form
            onSubmit={(event) => {
              event.preventDefault()
              void save()
            }}
          >
            {error && <Notice tone="error">{error}</Notice>}
            {newer && dirty && (
              <Notice tone="warning">
                The source changed after you started. Put your changes on top of its current
                settings and look at them, or discard them.
                <div className="row-actions gitops-form-actions">
                  <Button onClick={() => start(reapplySourceDraft(state, source))}>
                    Review and apply again
                  </Button>
                  <Button onClick={() => start()}>Discard changes</Button>
                </div>
              </Notice>
            )}
            {unanswered && !newer && !mutation.busy && (
              <Notice tone="warning">
                It is not known whether vPole saved the settings. Repeating the same request is
                safe. <Button onClick={onRefresh}>Check the source</Button>
              </Notice>
            )}
            <fieldset className="plain-fieldset" disabled={mutation.busy || unanswered !== null}>
              <SyncFields value={state.draft} onChange={(draft) => setState({ ...state, draft })} />
            </fieldset>
            <div className="row-actions gitops-form-actions">
              <Button
                type="submit"
                variant="primary"
                disabled={!dirty || !healthy || newer || waiting || mutation.busy}
              >
                {mutation.busy
                  ? 'Saving…'
                  : unanswered
                    ? 'Repeat the same request'
                    : 'Save changes'}
              </Button>
              {changed && !unanswered && !newer && (
                <Button disabled={mutation.busy} onClick={() => start()}>
                  Discard changes
                </Button>
              )}
            </div>
          </form>
        ) : (
          <>
            <dl className="web-service-facts">
              <div>
                <dt>When a manifest disappears from the branch</dt>
                <dd>
                  {pruneWords[source.prune].title} ({pruneWords[source.prune].detail})
                </dd>
              </div>
              <div>
                <dt>Check interval</dt>
                <dd>{intervalText(source.pollIntervalSeconds)}</dd>
              </div>
            </dl>
            {activity === 'Detached' && (
              <Notice>A detached source reads nothing, so its settings have no effect.</Notice>
            )}
          </>
        )}
      </section>
      <section className="panel" aria-label="Repository">
        <h2 className="panel__title">Repository</h2>
        <dl className="web-service-facts">
          <div>
            <dt>Repository</dt>
            <dd>{repositoryName(repository)}</dd>
          </div>
          <div>
            <dt>Branch</dt>
            <dd>{repository.branch}</dd>
          </div>
          <div>
            <dt>Directory</dt>
            <dd>{directoryName(repository)}</dd>
          </div>
        </dl>
        {canManage && previewActivityAllowed(source, 'Relocation') && (
          <p className="gitops-form-actions">
            <a href={task('move')}>Move to another repository, branch or directory…</a>
          </p>
        )}
      </section>
      {canManage && previewActivityAllowed(source, 'Detach') && (
        <section className="panel" aria-label="Stop using Git">
          <h2 className="panel__title">Stop using Git</h2>
          <p>
            Detach the resources to change them by hand again. They keep running. After that you can
            delete the source.
          </p>
          <a className="button" href={task('detach')}>
            Detach from Git…
          </a>
        </section>
      )}
    </>
  )
}
