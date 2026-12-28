// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

export const webServiceType = 'pole/web-service'
/** The list, as breadcrumbs and links name it. */
export const webServicesTitle = 'Web services'
export const webServiceSections = [
  { id: 'overview', label: 'Overview' },
  { id: 'deployments', label: 'Deployments', items: true },
  { id: 'logs', label: 'Logs' },
  { id: 'connections', label: 'Connections', items: true },
  { id: 'configuration', label: 'Configuration' },
  { id: 'activity', label: 'Activity' },
] as const

const moved: Record<string, string> = {
  builds: 'deployments',
  releases: 'deployments',
  operations: 'deployments',
  dependencies: 'connections',
  domains: 'configuration',
}

/** The place of a section that an address from before these pages names. */
export function movedSection(section: string, fragment: string) {
  if (!Object.hasOwn(moved, section)) return undefined
  const build = section === 'builds' && /^build-([a-f0-9]{24})$/i.exec(fragment)?.[1]
  return { section: moved[section], ...(build && { item: build }) }
}
