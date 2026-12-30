// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { AppView } from '../src/shell/contracts'
import { ArchiveIcon } from '../src/ui/icons'
import { MockupList, MockupResource } from './DeletionMockup'
import { mockupSections, mockupViewId } from './deletionExamples'

export const deletionMockupView: AppView = {
  id: mockupViewId,
  label: 'Mockup: deletion',
  path: '/deletion-mockup',
  navigation: { group: 'General', icon: ArchiveIcon },
  component: MockupList,
  pages: { resource: { component: MockupResource, sections: mockupSections } },
  access: 'tenant',
}
