// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { ListKind } from '../../ui/listState'
import { functionPermissions } from './permissions'

/** The words of the list of functions. */
export const functionList = {
  one: 'function',
  many: 'functions',
  purpose:
    'A function runs your code when an HTTP call or a schedule starts it, and can stop in between.',
  read: functionPermissions.read,
} satisfies ListKind
