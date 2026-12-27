// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { ReactNode } from 'react'
import type { ResourcePlacement } from '../../types'
import { useObservedPods, type ObservedPods } from '../operations/useObservedPods'
import { webServiceType } from './pages'

type Content = (pods: ObservedPods | null) => ReactNode

/** What the instances do now, for the part of a page that shows it. Every part shares one read. */
export function WithPods({
  placement,
  children,
}: {
  placement: ResourcePlacement | null
  children: Content
}) {
  return placement ? <Placed placement={placement}>{children}</Placed> : children(null)
}

function Placed({ placement, children }: { placement: ResourcePlacement; children: Content }) {
  return children(useObservedPods({ placement, resourceType: webServiceType }))
}
