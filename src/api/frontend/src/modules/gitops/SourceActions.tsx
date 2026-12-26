// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { ReactNode } from 'react'
import { Button, ConfirmationDialog } from '../../ui/components'
import { ChevronIcon } from '../../ui/icons'
import { Menu } from '../../ui/Menu'
import { retryAvailable, sourceDeletable } from './model'
import { repositoryName, shortCommit } from './texts'
import type { GitOpsRun, GitOpsSource, SourceCommand } from './types'

/** The buttons of the page header. */
export function SourceActions({
  source,
  busy,
  onCommand,
}: {
  source: GitOpsSource
  busy: boolean
  onCommand: (action: SourceCommand['action']) => void
}) {
  const { activity } = source
  const items = [
    ...(activity === 'Active'
      ? [{ id: 'pause' as const, label: 'Pause syncing', danger: false }]
      : []),
    ...(sourceDeletable(source)
      ? [{ id: 'delete' as const, label: 'Delete source', danger: true }]
      : []),
  ]
  return (
    <>
      {activity === 'Active' && (
        <Button variant="primary" disabled={busy} onClick={() => onCommand('sync')}>
          Sync now
        </Button>
      )}
      {activity === 'Paused' && (
        <Button variant="primary" disabled={busy} onClick={() => onCommand('resume')}>
          Resume syncing
        </Button>
      )}
      {items.length > 0 && (
        <Menu
          label="More actions"
          className="ui-menu--actions"
          trigger={
            <>
              More actions <ChevronIcon />
            </>
          }
          groups={[
            { items: items.map((item) => ({ ...item, onSelect: () => onCommand(item.id) })) },
          ]}
        />
      )}
    </>
  )
}

/** Runs the accepted commit of a failed run again; only the latest run can do it. */
export function RetryAction({
  source,
  run,
  onRetry,
}: {
  source: GitOpsSource
  run: GitOpsRun
  onRetry?: () => void
}) {
  return onRetry && retryAvailable(source, run) ? (
    <Button onClick={onRetry}>Retry this commit</Button>
  ) : null
}

/** Asks for each command; `children` say what stands in its way. */
export function CommandDialog({
  source,
  command,
  busy,
  disabled,
  repeat,
  onCancel,
  onConfirm,
  children,
}: {
  source: GitOpsSource
  command: SourceCommand
  busy: boolean
  disabled: boolean
  repeat: boolean
  onCancel: () => void
  onConfirm: () => void
  children: ReactNode
}) {
  const { branch } = source.repository
  const commit = source.latestRun?.commit
  const texts: Record<SourceCommand['action'], { title: string; confirm: string; text: string }> = {
    sync: {
      title: `Sync ${branch} now?`,
      confirm: 'Sync now',
      text: `vPole reads the latest commit of ${branch} and applies it. It also puts back what somebody changed by hand in the resources of this source.`,
    },
    retry: {
      title: `Retry commit ${commit ? shortCommit(commit) : ''}?`,
      confirm: 'Retry',
      text: 'vPole applies the same commit again and does not read a newer one. To apply the latest commit, choose “Sync now” instead.',
    },
    pause: {
      title: 'Pause syncing?',
      confirm: 'Pause',
      text: 'New commits are no longer applied, and a run that works now stops. The resources keep running, and Git still manages them, so they cannot be changed by hand.',
    },
    resume: {
      title: 'Resume syncing?',
      confirm: 'Resume',
      text: `vPole reads ${branch} and applies its latest commit. A plan that the pause interrupted needs a new approval.`,
    },
    delete: {
      title: `Delete the source ${repositoryName(source.repository)}?`,
      confirm: 'Delete source',
      text: 'vPole forgets this source and its runs. The repository does not change. This source manages no resources, so nothing else is deleted.',
    },
  }
  const { title, confirm, text } = texts[command.action]
  return (
    <ConfirmationDialog
      title={title}
      confirmLabel={repeat ? 'Repeat the same command' : confirm}
      confirmVariant={command.action === 'delete' ? 'danger' : 'primary'}
      busy={busy}
      confirmDisabled={disabled}
      onCancel={onCancel}
      onConfirm={onConfirm}
    >
      <p>{text}</p>
      {children}
    </ConfirmationDialog>
  )
}
