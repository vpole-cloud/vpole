// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { inAnyGroup } from '../../shell/permissions'
import type { ListKind } from '../../ui/listState'
import { functionPermissions } from './permissions'

/** The words of the list of functions. */
export const functionList = {
  one: 'function',
  many: 'functions',
  purpose:
    'A function runs your code when an HTTP call or a schedule starts it, and can stop in between.',
  next: 'Create a function from a container image with your code.',
  read: functionPermissions.read,
  create: { label: 'New function', permission: functionPermissions.write, context: inAnyGroup },
} satisfies ListKind
