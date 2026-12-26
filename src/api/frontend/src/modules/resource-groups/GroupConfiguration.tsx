// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useCallback, useState } from 'react'
import { ResourceGroupForm } from '../../components/ResourceGroupForm'
import { useAppServices } from '../../shell/AppContext'
import { useUnsavedChanges } from '../../shell/useUnsavedChanges'
import { ConfirmationDialog } from '../../ui/components'
import { updateResourceGroup } from './api'
import type { ResourceGroup } from './types'
import { useGroupWrites } from './useGroupWrites'

export function GroupConfiguration({
  group,
  onDirtyChange,
}: {
  group: ResourceGroup
  onDirtyChange: (dirty: boolean) => void
}) {
  const { api, notifications } = useAppServices()
  const writes = useGroupWrites(group.id)
  const [dirty, setDirty] = useState(false)
  const [version, setVersion] = useState(0)
  const [discarding, setDiscarding] = useState(false)
  useUnsavedChanges(dirty, group.name)
  const changeDirty = useCallback(
    (value: boolean) => {
      setDirty(value)
      onDirtyChange(value)
    },
    [onDirtyChange],
  )
  return (
    <>
      <ResourceGroupForm
        key={version}
        mode="edit"
        initialValue={group}
        submitStatus={writes.busy ? 'loading' : 'idle'}
        onDirtyChange={changeDirty}
        onCancelEdit={dirty ? () => setDiscarding(true) : undefined}
        onSubmit={(input) =>
          writes.run(
            (token, signal) =>
              updateResourceGroup(api.baseUrl, group.id, input, token, api.tenantId, signal),
            () => notifications.publish(`Changes saved for ${group.name}.`),
          )
        }
      />
      {discarding && (
        <ConfirmationDialog
          title="Discard group changes?"
          confirmLabel="Discard changes"
          onCancel={() => setDiscarding(false)}
          onConfirm={() => {
            setVersion((current) => current + 1)
            setDiscarding(false)
          }}
        >
          Your unsaved changes will be lost.
        </ConfirmationDialog>
      )}
    </>
  )
}
