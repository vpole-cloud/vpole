// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { expect, type Locator, type Page } from '@playwright/test'

/** The primary navigation. A narrow screen keeps it in a drawer, which this opens. */
export async function openNavigation(page: Page): Promise<Locator> {
  const button = page.getByRole('button', { name: 'Menu', exact: true })
  const navigation = page.getByRole('navigation', { name: 'Primary' })
  await expect(button.or(navigation).filter({ visible: true }).first()).toBeVisible()
  if (!(await navigation.isVisible())) await button.click()
  return navigation
}

export async function selectTenant(page: Page, tenantId: string) {
  await openNavigation(page)
  const menu = page.getByTestId('tenant-menu').filter({ visible: true })
  await menu.getByRole('button', { name: /^Tenant: / }).click()
  await menu.locator(`[role=menuitemradio][data-item-id="${tenantId}"]`).click()
}

/** The tenant of this browser tab. On a narrow screen its menu is hidden, but still there. */
export const expectTenant = (page: Page, tenantId: string) =>
  expect(page.getByTestId('tenant-menu').first()).toHaveAttribute('data-tenant-id', tenantId)

export async function openUserMenu(page: Page) {
  await page.getByRole('button', { name: /^User menu: / }).click()
  return page.getByRole('menu', { name: /^User menu: / })
}

export const signOut = async (page: Page) =>
  (await openUserMenu(page)).getByRole('menuitem', { name: 'Sign out' }).click()
