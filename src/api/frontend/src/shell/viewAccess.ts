// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { administrationGroups, type AppServices, type AppView } from './contracts'

type Reader = Pick<AppServices, 'auth' | 'tenant'>

/** Whether the reader can use a view. The shell, the view and the server still check access. */
export const viewAvailable = (view: AppView, { auth, tenant }: Reader) =>
  (view.access !== 'platform' || auth.isPlatformAdmin) &&
  (view.available?.({ auth, tenant }) ?? true)

/** The first page of the administration area, in the order of its menu. */
export const firstAdministrationView = (views: readonly AppView[]) =>
  administrationGroups
    .flatMap((group) =>
      views.filter(({ navigation }) => 'group' in navigation && navigation.group === group),
    )
    .at(0)
