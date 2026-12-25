// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { ListKind } from '../../ui/listState'
import { resourceGroupPermissions } from './permissions'

/** The words of the resource group list, on its page and on Overview. */
export const resourceGroupList = {
  one: 'resource group',
  many: 'resource groups',
  purpose: 'A group keeps the parts of one application together.',
  read: resourceGroupPermissions.read,
  // Without a group in the context: creating one needs the permission in every group.
  create: { label: 'New group', permission: resourceGroupPermissions.write },
} satisfies ListKind
