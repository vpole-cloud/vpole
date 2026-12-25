// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { renderToStaticMarkup } from 'react-dom/server'
import { describe, expect, it, vi } from 'vitest'
import { WebServiceForm } from './WebServiceForm'
import type { AvailableDeploymentTarget } from '../types'

const target = (id: string, displayName: string): AvailableDeploymentTarget => ({
  id,
  technicalName: id,
  displayName,
  workloadConfigurationRevision: 1,
  hasPublicIngress: true,
  publicBaseDomain: `${id}.example.test`,
})

const renderForm = (availableTargets: AvailableDeploymentTarget[]) =>
  renderToStaticMarkup(
    <WebServiceForm
      mode="create"
      resourceGroups={[]}
      availableTargets={availableTargets}
      targetsStatus="success"
      computeProfilesByTarget={{}}
      submitStatus="idle"
      onLoadTargets={vi.fn(async () => availableTargets)}
      onLoadComputeProfiles={vi.fn(async () => [])}
      onSubmit={vi.fn(async () => undefined)}
    />,
  )

const hasTargetChoice = (markup: string) => markup.includes('Select a target')

describe('WebServiceForm deployment target visibility', () => {
  it('uses the only eligible target without asking for one', () => {
    const markup = renderForm([target('target-a', 'Primary cluster')])

    expect(markup).toContain('Primary cluster is the only eligible deployment target.')
    expect(markup).toContain('Replicas')
    expect(hasTargetChoice(markup)).toBe(false)
  })

  it('asks for one target when more than one is eligible', () => {
    const markup = renderForm([
      target('target-a', 'Primary cluster'),
      target('target-b', 'Recovery cluster'),
    ])

    expect(hasTargetChoice(markup)).toBe(true)
    expect(markup).toContain('Primary cluster')
    expect(markup).toContain('Recovery cluster')
    expect(markup).not.toContain('is the only eligible deployment target.')
    expect(markup).not.toContain('Replicas')
  })
})
