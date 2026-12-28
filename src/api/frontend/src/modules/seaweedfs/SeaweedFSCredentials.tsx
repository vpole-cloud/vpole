// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useAppServices } from '../../shell/AppContext'
import { EmptyState } from '../../ui/components'
import { KeyButton, KeyFacts, KeyNote } from './KeyValues'
import type { SeaweedFSInstance } from './types'
import { useRevealedKey } from './useRevealedKey'

/** The key of the administrator, which opens every bucket. Mounted only in the open section. */
export function SeaweedFSCredentials({ instance }: { instance: SeaweedFSInstance }) {
  const { navigation } = useAppServices()
  const revealed = useRevealedKey(instance.id)
  if (instance.lifecycle !== 'Active')
    return <EmptyState title="The key can be shown while the instance is active." />
  return (
    <section className="panel" aria-label="Administrator key">
      <div className="panel__header">
        <h2 className="panel__title">Administrator key</h2>
        <KeyButton revealed={revealed} />
      </div>
      <p>
        This key opens every bucket and changes the access to them. Use it to administer the
        storage. Applications use the key of{' '}
        <a href={navigation.href('seaweedfs', instance.id, 'buckets')}>their bucket</a> instead.
      </p>
      {revealed.values && (
        <dl className="web-service-facts copy-facts">
          <KeyFacts revealed={revealed} />
        </dl>
      )}
      <KeyNote revealed={revealed} />
    </section>
  )
}
