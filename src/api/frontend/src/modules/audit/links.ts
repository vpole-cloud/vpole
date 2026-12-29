// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useAppServices } from '../../shell/AppContext'
import type { AuditSubject } from './types'

const activitySection = 'activity'
/** The resource types whose page has the section Activity; the others have no "All changes". */
export const typesWithActivity: readonly string[] = [
  'pole/web-service',
  'pole/function-app',
  'pole/postgresql',
  'pole/redis',
  'pole/seaweedfs',
  'pole/secret',
  'pole/resource-group',
  'pole/gitops-source',
  'pole/domain-zone',
  'pole/telemetry-destination',
]

/** The pages of a subject. A hidden subject and a type without a page have none. */
export function useSubjectLinks() {
  const { navigation, resourceTypes } = useAppServices()
  const href = ({ type, id, hidden }: AuditSubject, section?: string) => {
    if (hidden || !id) return undefined
    // Zones have pages, but are not among the resource catalogs that the registered types list.
    if (type === 'pole/domain-zone') return navigation.href('domains', id, section)
    return resourceTypes.some((registered) => registered.id === type)
      ? navigation.resourceHref({ resourceTypeId: type, resourceId: id, section })
      : undefined
  }
  return {
    /** A deleted resource keeps its link, which leads to the page that says so. */
    page: (subject: AuditSubject) => href(subject),
    activity: (subject: AuditSubject) =>
      typesWithActivity.includes(subject.type) ? href(subject, activitySection) : undefined,
  }
}
