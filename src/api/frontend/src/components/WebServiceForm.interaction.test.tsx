// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// @vitest-environment jsdom
import { act } from 'react'
import { createRoot } from 'react-dom/client'
import { describe, expect, it, vi } from 'vitest'
import { webService } from '../test/fixtures'
import type { WebService } from '../types'
import { requiredLabels } from '../test/requiredLabels'
import { WebServiceForm } from './WebServiceForm'

it('selects an asynchronously loaded default target but preserves an explicit deselection', async () => {
  Object.assign(globalThis, { IS_REACT_ACT_ENVIRONMENT: true })
  const container = document.createElement('div')
  const root = createRoot(container)
  const onLoadComputeProfiles = vi.fn().mockResolvedValue([])
  const props = {
    mode: 'create' as const,
    resourceGroups: [],
    targetsStatus: 'success' as const,
    computeProfilesByTarget: {},
    submitStatus: 'idle' as const,
    onLoadTargets: vi.fn().mockResolvedValue([]),
    onLoadComputeProfiles,
    onSubmit: vi.fn(),
  }
  const target = {
    id: 'target',
    technicalName: 'target',
    displayName: 'Target',
    workloadConfigurationRevision: 1,
    hasPublicIngress: true,
  }
  try {
    await act(async () => {
      root.render(<WebServiceForm {...props} availableTargets={[]} />)
    })
    await act(async () => {
      root.render(<WebServiceForm {...props} availableTargets={[target]} />)
    })
    expect(onLoadComputeProfiles).toHaveBeenCalledWith('target')
    const options = [...container.querySelectorAll('button')].find(
      (button) => button.textContent === 'Placement options',
    )!
    await act(async () => {
      options.click()
    })
    const checkbox = container.querySelector<HTMLInputElement>(
      'input[type="checkbox"]:not(.toggle-row input)',
    )!
    expect(checkbox.checked).toBe(true)
    await act(async () => {
      checkbox.click()
    })
    await act(async () => {
      root.render(<WebServiceForm {...props} availableTargets={[{ ...target }]} />)
    })
    expect(checkbox.checked).toBe(false)
  } finally {
    await act(async () => {
      root.unmount()
    })
  }
})

it('replaces private target selections with the refreshed public placement before submitting', async () => {
  Object.assign(globalThis, { IS_REACT_ACT_ENVIRONMENT: true })
  const container = document.createElement('div')
  const root = createRoot(container)
  const onSubmit = vi.fn().mockResolvedValue(undefined)
  const props = {
    mode: 'create' as const,
    resourceGroups: [{ id: 'group', name: 'Group', description: '', resourceCount: 0, tags: [] }],
    targetsStatus: 'success' as const,
    computeProfilesByTarget: {},
    submitStatus: 'idle' as const,
    onLoadTargets: vi.fn().mockResolvedValue([]),
    onLoadComputeProfiles: vi.fn().mockResolvedValue([]),
    onSubmit,
  }
  const privateTarget = {
    id: 'private',
    technicalName: 'private',
    displayName: 'Private cluster',
    workloadConfigurationRevision: 1,
    hasPublicIngress: false,
  }
  const publicTarget = {
    id: 'public',
    technicalName: 'public',
    displayName: 'Public cluster',
    workloadConfigurationRevision: 1,
    hasPublicIngress: true,
  }
  try {
    await act(async () => {
      root.render(<WebServiceForm {...props} availableTargets={[privateTarget, publicTarget]} />)
    })
    for (const [placeholder, value] of [
      ['pole-api', 'service'],
      ['docker.io', 'docker.io'],
      ['nginxinc/nginx-unprivileged', 'library/nginx'],
    ]) {
      const input = container.querySelector<HTMLInputElement>(
        `input[placeholder="${placeholder}"]`,
      )!
      await act(async () => {
        Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(
          input,
          value,
        )
        input.dispatchEvent(new Event('input', { bubbles: true }))
      })
    }
    await act(async () => {
      container
        .querySelector<HTMLInputElement>('input[type="checkbox"]:not(.toggle-row input)')!
        .click()
    })
    const exposure = [...container.querySelectorAll('select')].find(
      (select) => select.value === 'Private',
    )!
    await act(async () => {
      exposure.value = 'Public'
      exposure.dispatchEvent(new Event('change', { bubbles: true }))
    })
    await act(async () => {
      root.render(
        <WebServiceForm
          {...props}
          availableTargets={[privateTarget, publicTarget]}
          targetsStatus="loading"
        />,
      )
    })
    const disabledWhileLoading =
      container.querySelector<HTMLButtonElement>('button[type="submit"]')!.disabled
    await act(async () => {
      root.render(<WebServiceForm {...props} availableTargets={[publicTarget]} />)
    })
    await act(async () => {
      container
        .querySelector('form')!
        .dispatchEvent(new Event('submit', { bubbles: true, cancelable: true }))
    })
    expect(onSubmit).toHaveBeenCalledOnce()
    expect(onSubmit.mock.calls[0][0].targets).toEqual([
      { deploymentTargetId: 'public', fixedReplicas: 1 },
    ])
    expect(disabledWhileLoading).toBe(true)
  } finally {
    await act(async () => {
      root.unmount()
    })
  }
})

it('blocks creation without eligible compute profiles and recovers once an eligible default is available', async () => {
  Object.assign(globalThis, { IS_REACT_ACT_ENVIRONMENT: true })
  const container = document.createElement('div')
  const root = createRoot(container)
  const props = {
    mode: 'create' as const,
    resourceGroups: [{ id: 'group', name: 'Group', description: '', tags: [], resourceCount: 0 }],
    availableTargets: [
      {
        id: 'target',
        technicalName: 'target',
        displayName: 'Cluster',
        workloadConfigurationRevision: 1,
        hasPublicIngress: true,
      },
    ],
    targetsStatus: 'success' as const,
    computeProfilesStatusByTarget: { target: 'success' as const },
    submitStatus: 'idle' as const,
    onLoadTargets: vi.fn().mockResolvedValue([]),
    onLoadComputeProfiles: vi.fn().mockResolvedValue([]),
    onSubmit: vi.fn(),
  }
  try {
    await act(async () =>
      root.render(<WebServiceForm {...props} computeProfilesByTarget={{ target: [] }} />),
    )
    expect(container.textContent).toContain('No eligible compute profile is available.')
    expect(container.querySelector<HTMLButtonElement>('button[type="submit"]')!.disabled).toBe(true)
    const profile = {
      id: 'default',
      technicalName: 'default',
      displayName: 'Default',
      description: '',
      isDefault: true,
      architecture: 'amd64',
      extendedResources: [],
      revision: 1,
      resources: {
        requests: { cpuMillis: 100, memoryMi: 128 },
        limits: { cpuMillis: 200, memoryMi: 256 },
      },
    }
    await act(async () =>
      root.render(<WebServiceForm {...props} computeProfilesByTarget={{ target: [profile] }} />),
    )
    expect(container.textContent).not.toContain('No eligible compute profile is available.')
    expect(container.querySelector<HTMLButtonElement>('button[type="submit"]')!.disabled).toBe(
      false,
    )
    await act(async () =>
      [...container.querySelectorAll('button')]
        .find((item) => item.textContent === 'Placement options')!
        .click(),
    )
    expect(requiredLabels(container)).not.toContain('Compute profile')
    await act(async () =>
      root.render(
        <WebServiceForm
          {...props}
          computeProfilesByTarget={{
            target: [
              { ...profile, isDefault: false },
              { ...profile, id: 'large', isDefault: false },
            ],
          }}
        />,
      ),
    )
    expect(container.querySelector<HTMLButtonElement>('button[type="submit"]')!.disabled).toBe(true)
    expect(requiredLabels(container)).toContain('Compute profile')
  } finally {
    await act(async () => root.unmount())
  }
})

describe('container and probe ports', () => {
  const setup = async (initialValue?: WebService, onSubmit = vi.fn()) => {
    Object.assign(globalThis, { IS_REACT_ACT_ENVIRONMENT: true })
    const container = document.createElement('div')
    const root = createRoot(container)
    await act(async () => {
      root.render(
        <WebServiceForm
          mode={initialValue ? 'edit' : 'create'}
          initialValue={initialValue}
          resourceGroups={[]}
          availableTargets={[]}
          targetsStatus="success"
          computeProfilesByTarget={{}}
          submitStatus="idle"
          onLoadTargets={vi.fn().mockResolvedValue([])}
          onLoadComputeProfiles={vi.fn().mockResolvedValue([])}
          onSubmit={onSubmit}
        />,
      )
    })
    const field = (label: string) =>
      [...container.querySelectorAll('label')]
        .find((item) => item.querySelector('.field__label')?.textContent === label)!
        .querySelector('input')!
    const type = (label: string, value: string) =>
      act(async () => {
        const input = field(label)
        Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(
          input,
          value,
        )
        input.dispatchEvent(new Event('input', { bubbles: true }))
      })
    return {
      container,
      field,
      type,
      warning: () => container.querySelector('.ui-notice--warning'),
      unmount: () => act(async () => root.unmount()),
    }
  }

  it('moves the probe port with the container port until the probe port is edited', async () => {
    const form = await setup()
    try {
      expect(form.field('Container port').value).toBe('8080')
      expect(form.field('Probe port').value).toBe('8080')

      await form.type('Container port', '80')
      expect(form.field('Probe port').value).toBe('80')
      expect(form.warning()).toBeNull()

      await form.type('Probe port', '9000')
      await form.type('Container port', '3000')
      expect(form.field('Probe port').value).toBe('9000')
      expect(form.warning()?.textContent).toContain('9000')
      expect(form.warning()?.textContent).toContain('3000')

      await form.type('Probe port', '')
      expect(form.warning()).toBeNull()

      await form.type('Probe port', '3000')
      expect(form.warning()).toBeNull()
    } finally {
      await form.unmount()
    }
  })

  it('keeps internet access blocked by default and submits a saved choice', async () => {
    const created = await setup()
    try {
      expect(created.container.querySelector<HTMLInputElement>('.toggle-row input')!.checked).toBe(
        false,
      )
    } finally {
      await created.unmount()
    }

    const service = webService()
    const onSubmit = vi.fn()
    const form = await setup(
      { ...service, spec: { ...service.spec, internetAccess: true } },
      onSubmit,
    )
    try {
      const toggle = form.container.querySelector<HTMLInputElement>('.toggle-row input')!
      expect(toggle.checked).toBe(true)
      await act(async () => toggle.click())
      await act(async () =>
        form.container
          .querySelector('form')!
          .dispatchEvent(new Event('submit', { bubbles: true, cancelable: true })),
      )
      expect(onSubmit).toHaveBeenCalledWith(expect.objectContaining({ internetAccess: false }))
    } finally {
      await form.unmount()
    }
  })

  it('keeps the saved probe port of an existing service', async () => {
    const service = webService()
    const port = { path: '/', port: '9000' }
    const form = await setup({
      ...service,
      spec: { ...service.spec, probes: { startup: port, liveness: port, readiness: port } },
    })
    try {
      expect(form.field('Container port').value).toBe('80')
      expect(form.field('Probe port').value).toBe('9000')

      await form.type('Container port', '3000')
      expect(form.field('Probe port').value).toBe('9000')
    } finally {
      await form.unmount()
    }
  })
})
