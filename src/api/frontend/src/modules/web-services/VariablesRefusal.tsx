// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useAppServices } from '../../shell/AppContext'
import type { WebService } from './types'
import { connectionRefusal } from './useConnectionWrites'
import { useServiceConnections } from './useServiceConnections'

/** A refusal because of a variable, on a page that shows no connections: it names the variables and leads to them. */
export function VariablesRefusal({ service, error }: { service: WebService; error: unknown }) {
  const { navigation } = useAppServices()
  const { known } = useServiceConnections(service, true)
  const { broken = [], unknown = [] } = known ?? {}
  const variables = broken.length ? broken : unknown
  return (
    <>
      {variables.length > 0
        ? `Refused: ${variables.map(({ name }) => name).join(', ')} ${variables.length === 1 ? 'names' : 'name'} a connection or a secret that is not there any more${broken.length ? '' : ', or that you may not see'}.`
        : connectionRefusal(error)}{' '}
      <a href={navigation.href('web-services', service.id, 'connections')}>Open Connections</a>
    </>
  )
}
