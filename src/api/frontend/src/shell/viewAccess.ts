// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { AppServices, AppView } from './contracts'

type Reader = Pick<AppServices, 'auth' | 'tenant'>

/** Whether the reader can use a view. The view and the server still check access. */
export const viewAvailable = (view: AppView, { auth, tenant }: Reader) =>
  view.available?.({ auth, tenant }) ?? true

/** Where a platform administrator without a tenant can start. */
export const firstPlatformView = (views: readonly AppView[], reader: Reader) =>
  reader.auth.isPlatformAdmin
    ? views.find(
        (view) =>
          view.access === 'authenticated' &&
          !('topBar' in view.navigation) &&
          viewAvailable(view, reader),
      )
    : undefined
