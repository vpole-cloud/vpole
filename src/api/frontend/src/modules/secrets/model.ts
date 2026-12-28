// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { pairName } from '../../data/resourceName'
import type { ResourcePlacement } from '../../types'

/** The resources that a person can give a secret to, with the names that commands give their kinds. */
export const consumerKinds: Record<string, string> = {
  'pole/web-service': 'WebService',
  'pole/function-app': 'FunctionApp',
  'pole/postgresql': 'PostgresCluster',
}
/** The name that the console proposes for the access of one resource to one secret. */
export const accessNameOf = (consumer: string, secret: string) =>
  pairName(consumer, secret, 'secret-access')

export function runsInScope(items: ResourcePlacement[], isolationScopeId: string) {
  const live = items.filter(
    (item) => item.desiredOperation !== 'Delete' && item.status !== 'Deleted',
  )
  return live.length > 0 && live.every((item) => item.isolationScopeId === isolationScopeId)
}
export function bindingKeyMappings(aliases: Record<string, string>, mapping: boolean) {
  return mapping ? Object.fromEntries(Object.entries(aliases).filter(([, alias]) => alias)) : {}
}
