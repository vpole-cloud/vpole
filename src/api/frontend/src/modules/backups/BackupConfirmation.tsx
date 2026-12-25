// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { ReactNode } from 'react'
import { ConfirmationDialog, Notice } from '../../ui/components'
import type { BackupWrites } from './useBackupWrites'

/** Asks before a command, and refuses it when the data it was chosen from is no longer the same. */
export function BackupConfirmation({
  title,
  confirmLabel,
  unchanged,
  refused = false,
  writes,
  onCancel,
  onConfirm,
  children,
}: {
  title: string
  confirmLabel: string
  /** Whether the current data still holds what the dialog asks about. */
  unchanged: boolean
  /** The dialog itself says why the action is not possible. */
  refused?: boolean
  writes: BackupWrites
  onCancel: () => void
  onConfirm: () => void
  children: ReactNode
}) {
  return (
    <ConfirmationDialog
      title={title}
      confirmLabel={confirmLabel}
      busy={writes.busy}
      confirmDisabled={!unchanged || refused}
      onCancel={() => {
        writes.clearError()
        onCancel()
      }}
      onConfirm={() => unchanged && onConfirm()}
    >
      {children}
      {!unchanged && !writes.busy && (
        <Notice tone="error">
          The data changed or could not be refreshed. Cancel, look at it again and repeat the
          action.
        </Notice>
      )}
      {writes.error && <Notice tone="error">{writes.error}</Notice>}
    </ConfirmationDialog>
  )
}
