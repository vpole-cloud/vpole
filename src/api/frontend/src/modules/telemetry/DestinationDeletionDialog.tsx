// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useId, useRef } from 'react'
import { useAppServices } from '../../shell/AppContext'
import { catalogId } from '../../shell/resourceIds'
import { Button, ConfirmationDialog, Notice } from '../../ui/components'
import { useModalDialog } from '../../ui/useModalDialog'
import { DestinationUserList } from './DestinationUsers'
import { telemetryType } from './pages'
import type { TelemetryDestination } from './types'
import { isUsed } from './usage'
import { useDestinationUsers, useTelemetryClient } from './useDestinations'
import type { SecretChoices } from './useSecretChoices'
import { useTelemetryWrites } from './useTelemetryWrites'

interface Props {
  destination: TelemetryDestination
  groupName: (id: string) => string | undefined
  secrets: SecretChoices
  onClose: () => void
}

/** Asks before the deletion, or says who has to choose another destination first. */
export function DestinationDeletionDialog(props: Props) {
  return isUsed(props.destination.usedBy) ? <InUse {...props} /> : <Confirmation {...props} />
}

const list = new Intl.ListFormat('en')

function Confirmation({ destination, secrets, onClose }: Props) {
  const { navigation } = useAppServices()
  const { client } = useTelemetryClient()
  const writes = useTelemetryWrites(destination.resourceGroupId)
  const { headers, tls } = destination.settings
  const ids = new Set(headers.map(({ value }) => value.secretId))
  if (tls.mode === 'CustomCa') ids.add(tls.certificate.secretId)
  const names = [...ids].flatMap((id) => secrets.nameOf(id) ?? [])
  const what = ids.size === 1 ? 'secret' : 'secrets'
  const read = names.length === ids.size ? `the ${what} ${list.format(names)}` : `its ${what}`
  return (
    <ConfirmationDialog
      title={`Delete ${destination.name}?`}
      confirmLabel="Delete destination"
      busy={writes.busy}
      failure={writes.error instanceof Error ? writes.error.message : null}
      onCancel={onClose}
      onConfirm={() =>
        writes.run((signal) => client.remove(destination, signal), {
          message: `${destination.name} was deleted.`,
          accepted: () =>
            navigation.openResource(
              { resourceTypeId: telemetryType, resourceId: catalogId },
              { replace: true },
            ),
        })
      }
    >
      <p>
        No service sends data here.{' '}
        {ids.size
          ? `vPole forgets the address and stops reading ${read}. The ${what} and the data at the destination stay.`
          : 'vPole forgets the address. The data at the destination stays.'}
      </p>
    </ConfirmationDialog>
  )
}

function InUse({ destination, groupName, onClose }: Props) {
  const dialog = useRef<HTMLDialogElement>(null)
  const titleId = useId()
  const read = useDestinationUsers(destination.id, 1, 20)
  const users = read.resource?.visible
  const usage = destination.usedBy
  const visible = Boolean(usage && (usage.groupDefaults || usage.resources))
  useModalDialog(dialog, onClose)
  return (
    <dialog className="ui-dialog" ref={dialog} aria-labelledby={titleId} onCancel={onClose}>
      <h2 id={titleId}>{destination.name} is in use</h2>
      {visible ? (
        <>
          <p>Choose another destination for these first, or turn telemetry off there:</p>
          {read.failure && (
            <Notice tone="error">
              {read.failure} <Button onClick={() => void read.refresh()}>Try again</Button>
            </Notice>
          )}
          {users ? (
            <DestinationUserList users={users.items} groupName={groupName} />
          ) : (
            !read.failure && <p className="field__hint">Loading…</p>
          )}
          {users && users.totalCount > users.items.length && (
            <p>And {users.totalCount - users.items.length} more.</p>
          )}
          {usage?.hiddenUsers && <p>It is also used in groups that you cannot see.</p>}
        </>
      ) : (
        <p>
          Only groups that you cannot see use it. Ask somebody with access to them to choose another
          destination first.
        </p>
      )}
      <div className="ui-dialog__actions">
        <Button variant="primary" onClick={onClose}>
          Close
        </Button>
      </div>
    </dialog>
  )
}
