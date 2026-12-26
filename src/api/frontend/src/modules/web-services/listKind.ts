// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { inAnyGroup } from '../../shell/permissions'
import type { ListKind } from '../../ui/listState'
import { webServicesArticle } from './article'
import { webServicePermissions } from './permissions'

/** The words of the web service list, on its page and on Overview. */
export const webServiceList = {
  one: 'web service',
  many: 'web services',
  purpose: 'A web service runs your code or a container image and can have a public address.',
  article: webServicesArticle,
  read: webServicePermissions.read,
  create: { label: 'New service', permission: webServicePermissions.write, context: inAnyGroup },
} satisfies ListKind
