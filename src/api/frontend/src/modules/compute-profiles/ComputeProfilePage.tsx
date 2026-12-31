// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import { useAppServices } from '../../shell/AppContext'
import { createId } from '../../shell/resourceIds'
import { useUnsavedChanges } from '../../shell/useUnsavedChanges'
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
import { DeleteComputeProfileDialog } from './DeleteComputeProfileDialog'
import {
  choosesNodes,
  describeArchitecture,
  describeDeleted,
  describeExtended,
  describeSize,
  describeUsage,
  policyOf,
  withoutStored,
} from './model'
import { computeProfiles } from './pages'
import { PolicyCheck, ResourceTypeFields, TenantAccessText } from './PolicyFields'
import { refusalText } from './refusals'
import type { ComputeProfile, ComputeProfilePolicy } from './types'
import {
  useComputeProfile,
  useComputeProfileUsage,
  useComputeProfileWrites,
  useDefaultProfile,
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

function Settings({ profile }: { profile: ComputeProfile }) {
  const writes = useComputeProfileWrites()
  const defaultProfile = useDefaultProfile()
  // Only what the reader changed: a change that somebody else saves meanwhile appears in the other fields.
  const [edited, setEdited] = useState<Partial<ComputeProfilePolicy>>({})
  const changes = withoutStored(profile, edited)
  const dirty = Object.keys(changes).length > 0
  useUnsavedChanges(dirty, profile.displayName)
  const shown = policyOf(profile, changes)
  const change = (values: Partial<ComputeProfilePolicy>) => {
    setEdited((current) => ({ ...current, ...values }))
    writes.clearError()
  }
  const refusal = refusalText(writes.error)
  return (
    <form
      className="page-form"
      onSubmit={(event) => {
        event.preventDefault()
        if (!dirty) return
        void writes.update(
          profile.id,
          {
            ...shown,
            displayName: shown.displayName.trim(),
            description: shown.description.trim(),
            revision: profile.revision,
          },
          () => setEdited({}),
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
                  onChange={(event) => change({ displayName: event.target.value })}
                />
              </Field>
              <Field label="Description" hint="People see it when they choose a size.">
                <input
                  className="field__control"
                  value={shown.description}
                  maxLength={500}
                  onChange={(event) => change({ description: event.target.value })}
                />
              </Field>
            </div>
            <ResourceTypeFields
              value={shown.allowedResourceTypes}
              onChange={(allowedResourceTypes) => change({ allowedResourceTypes })}
            />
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
              onChange={(isEnabled) => change({ isEnabled })}
            />
            <PolicyCheck
              label="Default profile"
              hint={
                profile.isDefault
                  ? 'Exactly one profile is the default. To change it, make another profile the default.'
                  : !shown.isEnabled
                    ? 'Only a profile that people can choose can be the default.'
                    : `Exactly one profile is the default. ${
                        defaultProfile
                          ? `This one would replace “${defaultProfile.displayName}”.`
                          : 'There is none yet.'
                      }`
              }
              checked={shown.isDefault}
              disabled={profile.isDefault || !shown.isEnabled}
              onChange={(isDefault) => change({ isDefault })}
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
            setEdited({})
            writes.clearError()
          }}
        >
          Cancel
        </Button>
      </div>
    </form>
  )
}
