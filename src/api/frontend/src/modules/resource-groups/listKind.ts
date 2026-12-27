// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { ListKind } from '../../ui/listState'
import { webServicePermissions } from '../web-services/permissions'
import { resourceGroupsArticle } from './article'
import { resourceGroupPermissions } from './permissions'

/** The words of the resource group list, on its page and on Overview. */
export const resourceGroupList = {
  one: 'resource group',
  many: 'resource groups',
  purpose: 'A group keeps the parts of one application together.',
  article: resourceGroupsArticle,
  read: resourceGroupPermissions.read,
  // Without a group in the context: creating one needs the permission in every group.
  create: { label: 'New group', permission: resourceGroupPermissions.write },
} satisfies ListKind

/** The words of an empty group. The menu of its message offers only what the reader may create. */
export const groupResources = (groupId: string) =>
  ({
    one: 'resource',
    many: 'resources',
    purpose: 'A group shows what one application consists of and how its parts are connected.',
    next: 'Start with a service or a database.',
    create: {
      label: 'New resource',
      permission: webServicePermissions.write,
      context: { resourceGroupId: groupId },
    },
  }) satisfies ListKind
