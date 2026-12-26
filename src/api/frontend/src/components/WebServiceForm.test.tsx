// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { renderToStaticMarkup } from 'react-dom/server'
import { expect, it, vi } from 'vitest'
import { openCluster } from '../test/cluster'
import { WebServiceForm } from './WebServiceForm'

it('does not ask where the service runs', () => {
  const markup = renderToStaticMarkup(
    <WebServiceForm
      mode="create"
      resourceGroups={[]}
      cluster={openCluster}
      computeProfiles={{ items: [], status: 'success', retry: vi.fn() }}
      submitStatus="idle"
      onSubmit={vi.fn(async () => undefined)}
    />,
  )

  expect(markup).toContain('Replicas')
  expect(markup).not.toMatch(/deployment target|select a target/i)
})
