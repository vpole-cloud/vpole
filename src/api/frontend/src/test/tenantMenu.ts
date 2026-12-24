// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { act } from 'react'

/** Chooses a tenant in the tenant menu of the shell, like a user. */
export async function chooseTenantInMenu(container: Element, tenantId: string) {
  const menu = container.querySelector('[data-testid="tenant-menu"]')!
  await act(async () => menu.querySelector<HTMLButtonElement>('[aria-haspopup="menu"]')!.click())
  await act(async () =>
    menu.querySelector<HTMLButtonElement>(`[data-item-id="${tenantId}"]`)!.click(),
  )
}
