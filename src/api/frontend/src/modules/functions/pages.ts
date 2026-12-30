// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

export const functionType = 'pole/function-app'
/** The list, as breadcrumbs and links name it. */
export const functionsTitle = 'Functions'
export const functionSections = [
  { id: 'overview', label: 'Overview' },
  { id: 'runs', label: 'Runs' },
  { id: 'deployments', label: 'Deployments' },
  { id: 'connections', label: 'Connections', items: true },
  { id: 'configuration', label: 'Configuration' },
  { id: 'activity', label: 'Activity' },
] as const
