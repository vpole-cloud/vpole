// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import { useAppServices } from '../../shell/AppContext'
import { Button, Notice } from '../../ui/components'
import { commandSource, safeGitOpsError } from './api'
import { retryAvailable, sourceDeletable } from './model'
import { CommandDialog } from './SourceActions'
import type { GitOpsSource, SourceCommand } from './types'
import { useGitOpsMutation } from './useGitOpsQuery'

type Action = SourceCommand['action']

/** Whether the source, as it was read last, accepts the command. */
function accepts(source: GitOpsSource, command: SourceCommand) {
  switch (command.action) {
    case 'sync':
    case 'pause':
      return source.activity === 'Active'
    case 'resume':
      return source.activity === 'Paused'
    case 'retry':
      return source.latestRun?.id === command.runId && retryAvailable(source, source.latestRun)
    case 'delete':
      return sourceDeletable(source)
  }
}

const accepted: Record<Action, string> = {
  sync: 'vPole reads the branch now.',
  retry: 'vPole applies the commit again.',
  pause: 'Syncing is paused.',
  resume: 'Syncing continues.',
  delete: 'The source was deleted.',
}

/**
 * The commands of a source. Each one is captured with the revision and the key of the moment when its
 * confirmation opened, so a repeat after a lost answer is the same command and not a second one.
 */
export function useSourceCommands({
  source,
  healthy,
  allowed,
  place,
  onRefresh,
  onDeleting,
  onDeleted,
}: {
  source: GitOpsSource
  /** The last read of the source succeeded. */
  healthy: boolean
  allowed: boolean
  /** The section or entry that is open. Another one closes a confirmation. */
  place: string
  onRefresh: () => void
  /** While a deletion runs, a read that finds no source says nothing new. */
  onDeleting: (running: boolean) => void
  onDeleted: () => void
}) {
  const { notifications } = useAppServices()
  const mutation = useGitOpsMutation(`${source.id}:commands`, allowed)
  const [command, setCommand] = useState<SourceCommand | null>(null)
  const [error, setError] = useState('')
  const [unknown, setUnknown] = useState(false)
  const lifetime = `${mutation.origin.identity}:${source.id}:${allowed}:${place}`
  const [previousLifetime, setPreviousLifetime] = useState(lifetime)
  const close = () => {
    setCommand(null)
    setUnknown(false)
    setError('')
  }
  if (previousLifetime !== lifetime) {
    setPreviousLifetime(lifetime)
    close()
  }
  const begin = (action: Action) => {
    const base = { sourceId: source.id, expectedRevision: source.revision }
    const idempotencyKey = crypto.randomUUID()
    setError('')
    setUnknown(false)
    if (action === 'retry') {
      if (source.latestRun)
        setCommand({ ...base, action, runId: source.latestRun.id, idempotencyKey })
    } else setCommand(action === 'sync' ? { ...base, action, idempotencyKey } : { ...base, action })
  }
  const current = command?.expectedRevision === source.revision
  const permitted = Boolean(command && current && healthy && allowed && accepts(source, command))
  const submit = async () => {
    if (!command || !permitted) return
    setError('')
    if (command.action === 'delete') onDeleting(true)
    try {
      await mutation.run(
        (api, signal) => commandSource(api, command, signal),
        () => {
          close()
          notifications.publish(accepted[command.action])
          if (command.action === 'delete') onDeleted()
          else onRefresh()
        },
      )
    } catch (failure) {
      if (command.action === 'delete') onDeleting(false)
      const safe = safeGitOpsError(failure)
      setError(safe.message)
      setUnknown(safe.status === 0 || safe.status >= 500)
      if (safe.status === 409) onRefresh()
    }
  }
  return {
    begin,
    busy: mutation.busy,
    dialog: command && (
      <CommandDialog
        source={source}
        command={command}
        busy={mutation.busy}
        disabled={!permitted}
        repeat={unknown}
        onCancel={close}
        onConfirm={() => void submit()}
      >
        {!current && (
          <Notice>
            The source changed after you opened this. Close it, look at the source and try again.
          </Notice>
        )}
        {error && <Notice tone="error">{error}</Notice>}
        {unknown && (
          <Notice>
            It is not known whether vPole received the command. Repeating it is safe: vPole accepts
            it only once. <Button onClick={onRefresh}>Check the source</Button>
          </Notice>
        )}
      </CommandDialog>
    ),
  }
}
