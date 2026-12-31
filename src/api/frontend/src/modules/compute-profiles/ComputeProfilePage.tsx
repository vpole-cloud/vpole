// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import { useSettingsDraft } from '../../hooks/useSettingsDraft'
import { useAppServices } from '../../shell/AppContext'
import { createId } from '../../shell/resourceIds'
import {
  Button,
  EmptyState,
  Field,
  Notice,
  RequiredFieldsNote,
  StatusBadge,
} from '../../ui/components'
import { Facts } from '../../ui/Facts'
import { ChevronIcon } from '../../ui/icons'
import { Menu } from '../../ui/Menu'
import { PageHeader } from '../../ui/ResourcePage'
import { ConflictQuestion } from '../../ui/Settings'
import { DeleteComputeProfileDialog } from './DeleteComputeProfileDialog'
import {
  choosesNodes,
  describeArchitecture,
  describeDeleted,
  describeExtended,
  describeSize,
  describeTypes,
  describeUsage,
  policyOf,
} from './model'
import { computeProfiles } from './pages'
import { PolicyCheck, ResourceTypeFields, TenantAccessText } from './PolicyFields'
import { refusalText } from './refusals'
import type { ComputeProfile } from './types'
import {
  useComputeProfile,
  useComputeProfileUsage,
  useComputeProfileWrites,
  useDefaultProfileHint,
} from './useComputeProfiles'

export function ComputeProfilePage({ id }: { id: string }) {
  const { navigation } = useAppServices()
  const read = useComputeProfile(id)
  const parent = { label: 'Compute profiles', href: navigation.href(computeProfiles) }
  if (read.errorStatus === 404 || (!read.resource && read.errorStatus === 400))
    return (
      <div className="page">
        <PageHeader parent={parent} title="This compute profile was not found" />
        <section className="panel not-found">
          <p>It may have been deleted.</p>
          <a href={parent.href}>All compute profiles</a>
        </section>
      </div>
    )
  if (!read.resource)
    return (
      <div className="page">
        <PageHeader parent={parent} title="Compute profile" />
        {read.failure ? (
          <EmptyState title="Unable to open this compute profile." error>
            <p>{read.failure}</p>
            <Button onClick={() => void read.refresh()}>Try again</Button>
          </EmptyState>
        ) : (
          <EmptyState title="Loading compute profile…" />
        )}
      </div>
    )
  return (
    <Profile
      key={id}
      profile={read.resource}
      parent={parent}
      failure={read.failure}
      onRefresh={() => void read.refresh()}
    />
  )
}

function Profile({
  profile,
  parent,
  failure,
  onRefresh,
}: {
  profile: ComputeProfile
  parent: { label: string; href: string }
  failure: string
  onRefresh: () => void
}) {
  const { navigation } = useAppServices()
  const [deleting, setDeleting] = useState(false)
  const size = describeSize(profile.resources)
  return (
    <div className="page">
      <PageHeader
        parent={parent}
        title={profile.displayName}
        status={
          profile.isDefault ? (
            <StatusBadge>Default</StatusBadge>
          ) : (
            !profile.isEnabled && <StatusBadge>Turned off</StatusBadge>
          )
        }
        actions={
          <Menu
            label="More actions"
            className="ui-menu--actions"
            trigger={
              <>
                More actions <ChevronIcon />
              </>
            }
            groups={[
              {
                items: [
                  {
                    id: 'delete',
                    label: 'Delete profile',
                    danger: true,
                    onSelect: () => setDeleting(true),
                  },
                ],
              },
            ]}
          />
        }
      />
      {failure && (
        <Notice tone="error">
          {failure} The profile shown may be out of date.{' '}
          <Button onClick={onRefresh}>Try again</Button>
        </Notice>
      )}
      <section className="panel">
        <h2 className="panel__title">Size of one instance</h2>
        <Facts
          facts={[
            ['CPU', size.cpu],
            ['Memory', size.memory],
            ['Processor', describeArchitecture(profile.architecture)],
            ['Technical name', <code key="name">{profile.technicalName}</code>],
            ['Also needs', describeExtended(profile) || null],
            ['Nodes', choosesNodes(profile) ? 'Limited by rules that only the API shows' : null],
          ]}
        />
        <p className="panel__meta">
          These values cannot change after creation. For another size, create another profile and
          turn this one off.
        </p>
        <a
          className="button"
          href={`${navigation.href(computeProfiles, createId)}?${new URLSearchParams({ from: profile.id })}`}
        >
          Create another profile with these values
        </a>
      </section>
      <Usage id={profile.id} />
      <Settings profile={profile} />
      {deleting && (
        <DeleteComputeProfileDialog profile={profile} onClose={() => setDeleting(false)} />
      )}
    </div>
  )
}

function Usage({ id }: { id: string }) {
  const { resource: usage, failure, refresh } = useComputeProfileUsage(id)
  return (
    <section className="panel">
      <h2 className="panel__title">Used by</h2>
      {failure ? (
        <Notice tone="error">
          The numbers could not be loaded. {failure}{' '}
          <Button onClick={() => void refresh()}>Try again</Button>
        </Notice>
      ) : usage ? (
        <>
          <p>
            <strong>{describeUsage(usage)}</strong>
          </p>
          {usage.deletedResources > 0 && <p className="panel__meta">{describeDeleted(usage)}</p>}
        </>
      ) : (
        <p role="status">Counting…</p>
      )}
    </section>
  )
}

type SettingName =
  'displayName' | 'description' | 'allowedResourceTypes' | 'isEnabled' | 'isDefault'

/** The types have no order, so another order is no change. */
const joined = (types: readonly string[]) => [...types].sort().join(' ')

function Settings({ profile }: { profile: ComputeProfile }) {
  const writes = useComputeProfileWrites()
  const defaultHint = useDefaultProfileHint()
  const draft = useSettingsDraft<SettingName>({
    resource: { name: profile.displayName, revision: profile.revision },
    saved: {
      displayName: profile.displayName,
      description: profile.description,
      allowedResourceTypes: joined(profile.allowedResourceTypes),
      isEnabled: String(profile.isEnabled),
      isDefault: String(profile.isDefault),
    },
    editable: true,
  })
  const { dirty } = draft
  const shown = policyOf(profile, {
    displayName: draft.valueOf('displayName'),
    description: draft.valueOf('description'),
    allowedResourceTypes:
      draft.changed.allowedResourceTypes?.to.split(' ').filter(Boolean) ??
      profile.allowedResourceTypes,
    isEnabled: draft.valueOf('isEnabled') === 'true',
    isDefault: draft.valueOf('isDefault') === 'true',
  })
  const change = (name: SettingName, value: string) => {
    draft.change(name, value)
    writes.clearError()
  }
  const conflict = (
    name: 'displayName' | 'description' | 'allowedResourceTypes',
    label: string,
  ) => {
    if (!draft.conflicts.includes(name)) return null
    const value =
      name === 'allowedResourceTypes' ? describeTypes(profile.allowedResourceTypes) : profile[name]
    return (
      <ConflictQuestion
        text={
          value
            ? `Somebody changed ${label} to “${value}” while you edited it.`
            : `Somebody removed ${label} while you edited it.`
        }
        server="Use the new value"
        mine="Keep mine"
        onResolve={(keep) => {
          draft.resolve(name, keep)
          writes.clearError()
        }}
      />
    )
  }
  const refusal = refusalText(writes.error)
  return (
    <form
      className="page-form"
      onSubmit={(event) => {
        event.preventDefault()
        if (!dirty) return
        if (draft.conflicts.length)
          return event.currentTarget.querySelector<HTMLElement>('.setting-conflict button')?.focus()
        void writes.update(
          profile.id,
          {
            ...shown,
            displayName: shown.displayName.trim(),
            description: shown.description.trim(),
            revision: profile.revision,
          },
          draft.discard,
        )
      }}
    >
      <fieldset className="plain-fieldset" disabled={writes.busy}>
        <section className="panel">
          <h2 className="panel__title">Settings</h2>
          <RequiredFieldsNote />
          <div className="field-stack">
            <div className="field-pair">
              <Field label="Name">
                <input
                  className="field__control"
                  value={shown.displayName}
                  maxLength={80}
                  required
                  autoComplete="off"
                  onChange={(event) => change('displayName', event.target.value)}
                />
              </Field>
              <Field label="Description" hint="People see it when they choose a size.">
                <input
                  className="field__control"
                  value={shown.description}
                  maxLength={500}
                  onChange={(event) => change('description', event.target.value)}
                />
              </Field>
            </div>
            {conflict('displayName', 'the name')}
            {conflict('description', 'the description')}
            <ResourceTypeFields
              value={shown.allowedResourceTypes}
              onChange={(types) => change('allowedResourceTypes', joined(types))}
            />
            {conflict('allowedResourceTypes', 'this choice')}
            <TenantAccessText access={profile.tenantAccess} />
            <PolicyCheck
              label="People can choose this profile"
              hint={
                shown.isDefault
                  ? 'The default profile cannot be turned off. Make another profile the default first.'
                  : 'Turned off, it is not offered for new resources. What already runs keeps its size.'
              }
              checked={shown.isEnabled}
              disabled={shown.isDefault}
              onChange={(isEnabled) => change('isEnabled', String(isEnabled))}
            />
            <PolicyCheck
              label="Default profile"
              hint={
                profile.isDefault
                  ? 'Exactly one profile is the default. To change it, make another profile the default.'
                  : !shown.isEnabled
                    ? 'Only a profile that people can choose can be the default.'
                    : defaultHint
              }
              checked={shown.isDefault}
              // Turned off meanwhile, a profile that is already marked can still be unmarked.
              disabled={profile.isDefault || (!shown.isEnabled && !shown.isDefault)}
              onChange={(isDefault) => change('isDefault', String(isDefault))}
            />
          </div>
        </section>
      </fieldset>
      {refusal && <Notice tone="error">{refusal}</Notice>}
      <div className="row-actions">
        <Button
          type="submit"
          variant="primary"
          disabled={
            !dirty || writes.busy || !shown.displayName.trim() || !shown.allowedResourceTypes.length
          }
        >
          {writes.busy ? 'Saving…' : 'Save changes'}
        </Button>
        <Button
          disabled={!dirty || writes.busy}
          onClick={() => {
            draft.discard()
            writes.clearError()
          }}
        >
          Cancel
        </Button>
      </div>
    </form>
  )
}
