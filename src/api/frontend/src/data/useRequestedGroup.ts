// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import { useAppServices } from '../shell/AppContext'

/**
 * The resource group that a link to a creation page asks for, or ''. It is read once, so that
 * a changed address does not change a form in use. The group may be unknown or not permitted: a form then says
 * so instead of choosing another one.
 */
export function useRequestedGroup() {
  const { navigation } = useAppServices()
  const [group] = useState(() => new URLSearchParams(navigation.search).get('group') ?? '')
  return group
}
