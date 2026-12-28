// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { canEditDesiredConfiguration } from '../../data/gitOps'
import type { TenantDomainZone } from '../../types'
import { publicAddressesArticle } from './article'
import { domainPermissions } from './permissions'
import type { ListKind } from '../../ui/listState'

export const zoneType = 'pole/domain-zone'
/** The list, as breadcrumbs and links name it. */
export const zoneList = 'Domain zones'
export const zoneSections = [
  { id: 'overview', label: 'Overview' },
  { id: 'activity', label: 'Activity' },
] as const

export const zoneKind = {
  one: 'domain zone',
  many: 'domain zones',
  purpose:
    'A zone reserves a name under the domain of the cluster, for the addresses of your services.',
  article: publicAddressesArticle,
  create: { label: 'Reserve zone', verb: 'reserve', permission: domainPermissions.write },
} satisfies ListKind

/** Who decides about a zone. vPole makes one itself for the addresses that it generates. */
export const zoneManager = ({ kind, gitOps }: Pick<TenantDomainZone, 'kind' | 'gitOps'>) =>
  gitOps ? 'Git' : kind === 'generated' ? 'vPole' : 'This tenant'

/** Whether a permitted reader may remove the zone here once it has no addresses. */
export const isRemovable = (
  { kind, gitOps }: Pick<TenantDomainZone, 'kind' | 'gitOps'>,
  permitted: boolean,
) => canEditDesiredConfiguration(permitted, gitOps) && kind === 'managed-reservation'
