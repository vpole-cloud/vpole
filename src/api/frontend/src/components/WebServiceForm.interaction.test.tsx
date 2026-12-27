// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// @vitest-environment jsdom
import { act } from 'react'
import { createRoot } from 'react-dom/client'
import { describe, expect, it, vi } from 'vitest'
import { openCluster, pausedCluster } from '../test/cluster'
import type { AvailableComputeProfile } from '../types'
import { requiredLabels } from '../test/requiredLabels'
import { WebServiceForm } from './WebServiceForm'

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
const large = { ...profile, id: 'large', displayName: 'Large', isDefault: false }
const profiles = (...items: AvailableComputeProfile[]) => ({
  items,
  status: 'success' as const,
  retry: vi.fn(),
})

async function creation() {
  Object.assign(globalThis, { IS_REACT_ACT_ENVIRONMENT: true })
  const container = document.createElement('div')
  const root = createRoot(container)
  const onSubmit = vi.fn().mockResolvedValue(undefined)
  const render = (props: Partial<Parameters<typeof WebServiceForm>[0]> = {}) =>
    act(async () =>
      root.render(
        <WebServiceForm
          resourceGroups={[
            { id: 'group', name: 'Group', description: '', resourceCount: 0, tags: [] },
          ]}
          cluster={openCluster}
          computeProfiles={profiles(profile, large)}
          submitStatus="idle"
          onSubmit={onSubmit}
          {...props}
        />,
      ),
    )
  await render()
  const field = (label: string) =>
    [...container.querySelectorAll('label')]
      .find((item) => item.querySelector('.field__label')?.textContent === label)!
      .querySelector<HTMLInputElement | HTMLSelectElement>('input,select')!
  const fill = (label: string, value: string) =>
    act(async () => {
      const input = field(label)
      Object.getOwnPropertyDescriptor(Object.getPrototypeOf(input), 'value')!.set!.call(
        input,
        value,
      )
      input.dispatchEvent(
        new Event(input instanceof HTMLSelectElement ? 'change' : 'input', { bubbles: true }),
      )
    })
  return {
    container,
    render,
    field,
    fill,
    onSubmit,
    create: () => container.querySelector<HTMLButtonElement>('button[type="submit"]')!,
    submit: () =>
      act(async () => {
        container
          .querySelector('form')!
          .dispatchEvent(new Event('submit', { bubbles: true, cancelable: true }))
      }),
    unmount: () => act(async () => root.unmount()),
  }
}

it('keeps the profile and the replicas when the exposure changes, and sends no target', async () => {
  const form = await creation()
  try {
    await form.fill('Name', 'service')
    await form.fill('Image registry', 'docker.io')
    await form.fill('Image name', 'library/nginx')
    await form.fill('Compute profile', 'large')
    await form.fill('Replicas', '3')
    await form.fill('Exposure', 'Public')
    expect(form.container.textContent).toContain('Generated hostname: ….apps.test')
    await form.submit()
    expect(form.onSubmit).toHaveBeenCalledOnce()
    const input = form.onSubmit.mock.calls[0][0]
    expect(input).toMatchObject({ exposure: 'Public', computeProfileId: 'large', replicas: 3 })
    expect(input).not.toHaveProperty('deploymentTargetId')
  } finally {
    await form.unmount()
  }
})

it('refuses only a public service when the cluster has no public access', async () => {
  const form = await creation()
  const refused = () => form.container.textContent!.includes('The cluster has no public access.')
  try {
    await form.fill('Exposure', 'Public')
    await form.render({ cluster: { ...openCluster, publicAccess: false } })
    expect(refused()).toBe(true)
    expect(form.create().disabled).toBe(true)
    await form.fill('Exposure', 'Private')
    expect(refused()).toBe(false)
    expect(form.create().disabled).toBe(false)

    // Unknown public access, or a pause, is not missing public access.
    await form.fill('Exposure', 'Public')
    await form.render({ cluster: undefined })
    expect(refused()).toBe(false)
    expect(form.create().disabled).toBe(false)
    await form.render({ cluster: { ...pausedCluster, publicAccess: false } })
    expect(refused()).toBe(false)
    expect(form.container.querySelector('fieldset')!.disabled).toBe(true)
  } finally {
    await form.unmount()
  }
})

it('blocks creation without eligible compute profiles and recovers once an eligible default is available', async () => {
  const form = await creation()
  try {
    await form.render({ computeProfiles: profiles() })
    expect(form.container.textContent).toContain('No eligible compute profile is available.')
    expect(form.create().disabled).toBe(true)
    await form.render({ computeProfiles: profiles(profile) })
    expect(form.container.textContent).not.toContain('No eligible compute profile is available.')
    expect(form.create().disabled).toBe(false)
    expect(requiredLabels(form.container)).not.toContain('Compute profile')
    await form.render({ computeProfiles: profiles({ ...profile, isDefault: false }, large) })
    expect(form.create().disabled).toBe(true)
    expect(requiredLabels(form.container)).toContain('Compute profile')
    await form.fill('Compute profile', 'large')
    expect(form.create().disabled).toBe(false)
    // A chosen profile that is gone is not replaced.
    await form.render({ computeProfiles: profiles(profile) })
    expect(form.create().disabled).toBe(true)
  } finally {
    await form.unmount()
  }
})

describe('container and probe ports', () => {
  const setup = async () => {
    Object.assign(globalThis, { IS_REACT_ACT_ENVIRONMENT: true })
    const container = document.createElement('div')
    const root = createRoot(container)
    await act(async () => {
      root.render(<WebServiceForm resourceGroups={[]} submitStatus="idle" onSubmit={vi.fn()} />)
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

  it('keeps internet access blocked by default', async () => {
    const form = await setup()
    try {
      expect(form.container.querySelector<HTMLInputElement>('.toggle-row input')!.checked).toBe(
        false,
      )
    } finally {
      await form.unmount()
    }
  })
})
