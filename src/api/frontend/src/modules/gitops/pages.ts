// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { LifecycleIntent } from './lifecycleModel'

/** The list, as breadcrumbs and links name it. */
export const sourceList = 'GitOps sources'
export const sourceSections = [
  { id: 'overview', label: 'Overview' },
  { id: 'resources', label: 'Resources' },
  { id: 'runs', label: 'Runs', items: true },
  { id: 'plans', label: 'Plans', items: true },
  { id: 'activity', label: 'Activity' },
  { id: 'settings', label: 'Settings' },
] as const

/** The page below `plans` that makes a new plan; `task` in its address says which one. */
export const newPlan = 'new'

/** The form of a task, with the resource that it starts from. */
export function taskQuery(task: string, resource?: { kind: string; resourceId: string }) {
  const query = new URLSearchParams({ task })
  if (resource) query.set('resource', `${resource.kind}/${resource.resourceId}`)
  return `?${query}`
}

export interface PlanTask {
  id: string
  intent: LifecycleIntent
  title: string
  description: string
}
/** What a person can plan, in their words. The API calls it the intent of a preview. */
export const planTasks: readonly PlanTask[] = [
  {
    id: 'apply',
    intent: 'ResourceChanges',
    title: 'Apply the branch',
    description:
      'Shows everything that differs between the branch and vPole, and applies it after your approval.',
  },
  {
    id: 'adopt',
    intent: 'Adoption',
    title: 'Adopt existing resources',
    description:
      'Git takes over resources that were made by hand. Where they differ from the manifest, they are changed to match it.',
  },
  {
    id: 'remove',
    intent: 'Removal',
    title: 'Remove resources',
    description: 'Deletes resources whose manifests are no longer in the branch.',
  },
  {
    id: 'replace',
    intent: 'Replacement',
    title: 'Rename or replace a resource',
    description: 'Deletes a resource and creates a new one. Its data does not move.',
  },
  {
    id: 'move',
    intent: 'Relocation',
    title: 'Move to another repository',
    description: 'Reads the manifests from another repository, branch or directory from now on.',
  },
  {
    id: 'detach',
    intent: 'Detach',
    title: 'Detach from Git',
    description: 'Gives the resources back to manual control. They keep running.',
  },
]
