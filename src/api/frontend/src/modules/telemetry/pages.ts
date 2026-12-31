// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { ListKind } from '../../ui/listState'
import { inAnyGroup } from '../../shell/permissions'
import { telemetryArticle } from './article'
import { telemetryPermissions } from './permissions'

export const telemetryType = 'pole/telemetry-destination'
/** The list, as breadcrumbs and links name it. */
export const telemetryList = 'Telemetry'
/** The form with the telemetry choice, a section without a tab on the pages of services and groups. */
export const telemetrySection = 'telemetry'
/** The part of a link to the form of a group that names the destination to start with. */
export const requestedDestination = 'destination'
/** For the registration of these pages, after the sections with a tab. */
export const telemetryForm = { id: telemetrySection, label: telemetryList }
export const destinationSections = [
  { id: 'overview', label: 'Overview' },
  { id: 'configuration', label: 'Configuration' },
  { id: 'activity', label: 'Activity' },
] as const

export const destinationKind = {
  one: 'destination',
  many: 'destinations',
  purpose:
    'A destination receives logs, metrics and traces of your services, for example at your monitoring provider.',
  article: telemetryArticle,
  read: telemetryPermissions.read,
  create: {
    label: 'New destination',
    permission: telemetryPermissions.write,
    context: inAnyGroup,
  },
} satisfies ListKind
