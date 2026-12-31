// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// The tenant belongs to the browser tab: `sessionStorage` keeps it across reloads, for each user who
// signs in there. `localStorage` holds the tenant of the tab used last and only supplies the default
// of a new tab. Neither grants access: the console checks both against the user's tenants.
const tabKey = (userId: string) => `pole.tabTenant.${userId}`
const defaultKey = 'pole.activeTenantId'

const read = (storage: () => Storage, key: string) => {
  try {
    return storage().getItem(key) ?? ''
  } catch {
    return ''
  }
}
const write = (storage: () => Storage, key: string, value: string) => {
  try {
    storage().setItem(key, value)
  } catch {
    /* Without storage the selection lasts as long as the page. */
  }
}
const session = () => sessionStorage
const local = () => localStorage

export const readTabTenant = (userId: string) => read(session, tabKey(userId))
export const storeTabTenant = (userId: string, tenantId: string) =>
  write(session, tabKey(userId), tenantId)
export const readDefaultTenant = () => read(local, defaultKey)
export const storeDefaultTenant = (tenantId: string) => write(local, defaultKey, tenantId)

/** A page of a tenant. The owner is the user together with the tenant, so nobody else is led to it. */
export interface TenantPage {
  owner: string
  address: string
}
const pageKey = 'pole.tenantPage'

/**
 * The page to return to from the administration area after a reload there. It names a resource, so the
 * storage holds it only while the area is open for the same tenant.
 */
export function readTenantPage(): TenantPage | null {
  try {
    const { owner, address } = JSON.parse(read(session, pageKey))
    return typeof owner === 'string' && typeof address === 'string' ? { owner, address } : null
  } catch {
    return null
  }
}
export const storeTenantPage = (page: TenantPage) => write(session, pageKey, JSON.stringify(page))
export function forgetTenantPage() {
  try {
    session().removeItem(pageKey)
  } catch {
    /* Without storage nothing was kept. */
  }
}

/** The page to which the server returns the browser from GitHub. */
export const gitHubReturnPath = '/integrations/connect'

/**
 * The GitHub return may finish in another browser tab, so it names the tenant that started it. This
 * is the only page that takes a tenant from the URL; it moves the ID into the tab's storage at once.
 */
export function takeReturnedTenant(userId: string) {
  const url = new URL(window.location.href)
  const tenantId = url.searchParams.get('tenant')
  if (url.pathname !== gitHubReturnPath || !url.searchParams.has('github') || !tenantId) return
  storeTabTenant(userId, tenantId)
  url.searchParams.delete('tenant')
  window.history.replaceState(window.history.state, '', url)
}
