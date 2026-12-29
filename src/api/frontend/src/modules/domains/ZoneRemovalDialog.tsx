// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { deleteDomainZone } from '../../api'
import { useScopedMutation } from '../../hooks/useScopedMutation'
import { useAppServices } from '../../shell/AppContext'
import type { TenantDomainZone } from '../../types'
import { ConfirmationDialog } from '../../ui/components'
import { useDomainScope } from './queries'

export function ZoneRemovalDialog({
  zone,
  addressCount,
  onClose,
  onOutdated,
}: {
  zone: TenantDomainZone
  /** Null while it is not known; the API then decides alone. */
  addressCount: number | null
  onClose: () => void
  onOutdated: () => Promise<unknown>
}) {
  const { api, navigation, notifications } = useAppServices()
  const origin = useDomainScope()
  const mutation = useScopedMutation(`${origin.writeIdentity}:${zone.id}:remove`)
  return (
    <ConfirmationDialog
      title={`Remove ${zone.domain}?`}
      confirmLabel="Remove zone"
      busy={mutation.busy}
      confirmDisabled={Boolean(addressCount)}
      failure={mutation.error instanceof Error ? mutation.error.message : null}
      onCancel={onClose}
      onConfirm={() =>
        void mutation
          .run(
            (signal) =>
              deleteDomainZone(api.baseUrl, zone.id, origin.credential(), api.tenantId, signal),
            async () => {
              navigation.goTo('domains', undefined, { replace: true })
              // Opening a page removes an earlier message.
              notifications.publish(`${zone.domain} is not reserved any more.`)
              await Promise.all(
                [['domains'], ['audit-records']].map((key) =>
                  origin.session.client.invalidateQueries({
                    queryKey: origin.key(key),
                    refetchType: 'active',
                  }),
                ),
              )
            },
          )
          // An address may have been added after the dialog opened; the refusal names the reason.
          .catch(() => void onOutdated())
      }
    >
      {addressCount ? (
        <p>
          {addressCount === 1 ? 'One address uses' : `${addressCount} addresses use`} this zone.
          Remove {addressCount === 1 ? 'it' : 'them'} first, in the section Configuration of the web{' '}
          {addressCount === 1 ? 'service' : 'services'}.
        </p>
      ) : (
        <p>
          {addressCount === 0
            ? 'No address uses this zone.'
            : 'It is not known now whether an address uses this zone. If one does, the zone stays.'}{' '}
          After this, another tenant can reserve the name.
        </p>
      )}
    </ConfirmationDialog>
  )
}
