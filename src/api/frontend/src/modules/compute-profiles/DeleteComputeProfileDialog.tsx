// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useAppServices } from '../../shell/AppContext'
import { ConfirmationDialog } from '../../ui/components'
import { describeDeleted, describeUsage, policyOf } from './model'
import { computeProfiles } from './pages'
import { isInUse, refusalText } from './refusals'
import type { ComputeProfile } from './types'
import { useComputeProfileUsage, useComputeProfileWrites } from './useComputeProfiles'

/**
 * Asks before the deletion, or says why the profile cannot be deleted and offers to turn it off. The server
 * decides: something can start to use the profile while the question is open.
 */
export function DeleteComputeProfileDialog({
  profile,
  onClose,
}: {
  profile: ComputeProfile
  onClose: () => void
}) {
  const { navigation } = useAppServices()
  const usage = useComputeProfileUsage(profile.id)
  const writes = useComputeProfileWrites()
  const name = profile.displayName
  if (profile.isDefault)
    return (
      <ConfirmationDialog
        title={`${name} cannot be deleted`}
        confirmLabel="Open compute profiles"
        confirmVariant="primary"
        cancelLabel="Close"
        onCancel={onClose}
        onConfirm={() => navigation.goTo(computeProfiles)}
      >
        <p>It is the default profile. Make another profile the default first.</p>
      </ConfirmationDialog>
    )
  const used = usage.resource
  const refused = isInUse(writes.error)
  if (refused || (used && used.resources > 0))
    return (
      <ConfirmationDialog
        title={`${name} cannot be deleted`}
        confirmLabel={profile.isEnabled ? 'Turn off' : 'Turned off'}
        confirmVariant="primary"
        cancelLabel="Close"
        confirmDisabled={!profile.isEnabled}
        busy={writes.busy}
        failure={refused ? null : refusalText(writes.error)}
        onCancel={onClose}
        // The stored values and not the edited ones, which stay in the form.
        onConfirm={() =>
          void writes.update(
            profile.id,
            { ...policyOf(profile, { isEnabled: false }), revision: profile.revision },
            onClose,
          )
        }
      >
        <p>
          <strong>{used?.resources ? describeUsage(used) : 'Something uses it.'}</strong>
        </p>
        {used && used.deletedResources > 0 && <p>{describeDeleted(used)}</p>}
        <p>
          {profile.isEnabled
            ? 'You can turn the profile off instead. Then nobody can choose it, and what already runs keeps its size.'
            : 'The profile is turned off, so nobody can choose it. What already runs keeps its size.'}
        </p>
      </ConfirmationDialog>
    )
  return (
    <ConfirmationDialog
      title={`Delete ${name}?`}
      confirmLabel="Delete profile"
      busy={writes.busy}
      confirmDisabled={!used && !usage.failure}
      failure={refusalText(writes.error)}
      onCancel={onClose}
      onConfirm={() =>
        void writes.remove(profile, () =>
          navigation.goTo(computeProfiles, undefined, { replace: true }),
        )
      }
    >
      <p>
        {used
          ? 'Nothing uses it. People can no longer choose it, and it cannot be restored.'
          : usage.failure
            ? 'vPole could not count what uses it. A profile in use is not deleted.'
            : 'Counting what uses it…'}
      </p>
    </ConfirmationDialog>
  )
}
