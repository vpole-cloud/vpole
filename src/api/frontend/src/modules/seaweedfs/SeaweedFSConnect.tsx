// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { ResourcePlacement } from '../../types'
import { useAppServices } from '../../shell/AppContext'
import { CopyFact } from '../../ui/CopyButton'
import { s3Address } from './s3Address'
import type { SeaweedFSInstance } from './types'

/** What an application and a person need to reach the storage. */
export function SeaweedFSConnect({
  instance,
  placement,
}: {
  instance: SeaweedFSInstance
  placement: ResourcePlacement
}) {
  const { navigation } = useAppServices()
  const address = s3Address(placement)
  return (
    <section className="panel" aria-label="Connect">
      <h2 className="panel__title">Connect</h2>
      {address ? (
        <dl className="web-service-facts copy-facts">
          <CopyFact name="S3 address" value={address} wide />
        </dl>
      ) : (
        <p>The address appears when the storage is deployed.</p>
      )}
      <p className="field__hint">
        The address works only inside the cluster: for resources connected to this storage and
        through Private Access. Connect a web service to it in the Connections section of that
        service. Applications use path-style addresses and the key of{' '}
        <a href={navigation.href('seaweedfs', instance.id, 'buckets')}>their bucket</a>.
      </p>
      <section aria-label="From your own computer">
        <h3>From your own computer</h3>
        <dl className="web-service-facts copy-facts">
          <CopyFact name="Command" value={`pole forward seaweedfs/${instance.name}`} wide />
        </dl>
        <p className="field__hint">
          The command needs a Private Access grant and opens a local address while it runs.
        </p>
      </section>
    </section>
  )
}
