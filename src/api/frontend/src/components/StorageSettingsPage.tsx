// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useLayoutEffect, useMemo, useRef, useState, type FormEvent } from 'react'
import type {
  KubernetesPersistentVolume,
  KubernetesPersistentVolumeClaim,
  KubernetesStorageClass,
  LoadStatus,
  PoleResourceType,
  StorageMediaType,
  StoragePerformanceTier,
  StorageProfile,
  CreateStorageProfileInput,
  UpdateStorageProfileInput,
  StorageProfileTenantAccessMode,
  PlatformDeploymentTarget,
} from '../types'
import {
  createStorageProfileCommand,
  updateStorageProfileCommand,
} from '../modules/platform/storageModel'
import { ConfirmationDialog, Field, Notice, RequiredFieldsNote } from '../ui/components'
import { useUnsavedChanges } from '../shell/useUnsavedChanges'

interface StorageSettingsPageProps {
  profiles: StorageProfile[]
  targets: PlatformDeploymentTarget[]
  deploymentTargetId: string
  onSelectTarget: (id: string) => void
  hasDiscovery: boolean
  discoveryCurrent: boolean
  storageClasses: KubernetesStorageClass[]
  persistentVolumes: KubernetesPersistentVolume[]
  persistentVolumeClaims: KubernetesPersistentVolumeClaim[]
  status: LoadStatus
  error?: string
  submitStatus: LoadStatus
  submitError?: string
  onRefresh: () => Promise<void>
  onCreate: (input: CreateStorageProfileInput) => Promise<void>
  onUpdate: (id: string, input: UpdateStorageProfileInput) => Promise<void>
  onDelete: (id: string, revision: number) => Promise<void>
  onDeleteDismissed: () => void
  removing: boolean
  removeError: string
  canManage?: boolean
}

const mediaTypes: StorageMediaType[] = ['Unknown', 'HDD', 'SSD', 'NVMe', 'Network']
const performanceTiers: StoragePerformanceTier[] = ['Standard', 'Bulk', 'Fast', 'Ultra']
const resourceTypes: PoleResourceType[] = ['pole/redis', 'pole/postgresql', 'pole/seaweedfs']

const toggleValue = <T extends string>(current: T[], value: T) =>
  current.includes(value) ? current.filter((item) => item !== value) : [...current, value]

const ownerLabel = (
  owner: KubernetesPersistentVolume['owner'] | KubernetesPersistentVolumeClaim['owner'],
) => {
  const parts = [
    owner.resourceType,
    owner.resourceName,
    owner.resourceId,
    owner.resourceGroupId,
    owner.tenantId,
  ].filter(Boolean)

  return parts.length > 0 ? parts.join(' / ') : 'Unmanaged'
}

const profileResourceLabel = (profile: StorageProfile) =>
  profile.allowedResourceTypes.length > 0
    ? profile.allowedResourceTypes.join(', ')
    : 'No resource types'

const profileTenantLabel = (profile: StorageProfile) =>
  profile.tenantAccess.mode === 'AllTenants'
    ? 'All tenants'
    : profile.tenantAccess.tenantIds.join(', ') || 'No tenants'

export function StorageSettingsPage({
  profiles,
  targets,
  deploymentTargetId,
  onSelectTarget,
  hasDiscovery,
  discoveryCurrent,
  storageClasses,
  persistentVolumes,
  persistentVolumeClaims,
  status,
  error,
  submitStatus,
  submitError,
  onRefresh,
  onCreate,
  onUpdate,
  onDelete,
  onDeleteDismissed,
  removing,
  removeError,
  canManage = false,
}: StorageSettingsPageProps) {
  const mounted = useRef(false)
  useLayoutEffect(() => {
    mounted.current = true
    return () => {
      mounted.current = false
    }
  }, [])
  const [query, setQuery] = useState('')
  const [selectedId, setSelectedId] = useState<string | null>(null)
  const [copySource, setCopySource] = useState<StorageProfile | null>(null)
  const [dirty, setDirty] = useState(false)
  const [formGeneration, setFormGeneration] = useState(0)
  const [pending, setPending] = useState<{ run: () => void } | null>(null)
  const [deleting, setDeleting] = useState<StorageProfile | null>(null)
  useUnsavedChanges(dirty, 'Storage profile')
  const change = (run: () => void) => {
    const transition = () => {
      setDirty(false)
      setFormGeneration((current) => current + 1)
      run()
    }
    if (dirty) setPending({ run: transition })
    else transition()
  }
  const open = (profile: StorageProfile | null) =>
    change(() => {
      setSelectedId(profile?.id ?? null)
      setCopySource(null)
    })
  const copy = (profile: StorageProfile) =>
    change(() => {
      setSelectedId(null)
      setCopySource(profile)
    })
  const closeDeletion = () => {
    onDeleteDismissed()
    setDeleting(null)
  }
  const confirmDeletion = async (profile: StorageProfile) => {
    try {
      await onDelete(profile.id, profile.revision)
    } catch {
      // The dialog stays open and shows removeError.
      return
    }
    if (!mounted.current) return
    setDeleting(null)
    if (selectedId === profile.id) {
      setDirty(false)
      setSelectedId(null)
    }
  }
  const targetName = (id: string) =>
    targets.find((target) => target.id === id)?.displayName ?? 'Unavailable target'
  const classLabel = (profile: StorageProfile) =>
    profile.targetMappings
      .map((mapping) => `${targetName(mapping.deploymentTargetId)}: ${mapping.storageClassName}`)
      .join(', ')

  const filteredProfiles = profiles.filter((profile) =>
    [
      profile.displayName,
      profile.description,
      classLabel(profile),
      profile.allowedResourceTypes.join(' '),
      profileTenantLabel(profile),
    ]
      .join(' ')
      .toLowerCase()
      .includes(query.trim().toLowerCase()),
  )

  const selectedProfile =
    filteredProfiles.find((profile) => profile.id === selectedId) ??
    profiles.find((profile) => profile.id === selectedId) ??
    null

  const [formRevision, setFormRevision] = useState({ id: '', revision: 0 })
  const selectedRevision = selectedProfile?.revision ?? 0
  const selectedIdentity = selectedProfile?.id ?? ''
  if (
    !dirty &&
    (formRevision.id !== selectedIdentity || formRevision.revision !== selectedRevision)
  ) {
    setFormRevision({ id: selectedIdentity, revision: selectedRevision })
  }

  return (
    <div className="resource-groups-page">
      <section className="hero-panel">
        <div className="hero-panel__main">
          <p className="hero-panel__eyebrow">Storage</p>
          <h1 className="hero-panel__title">Volume profiles</h1>
          <p className="hero-panel__description">
            Discover cluster storage classes, publish tenant-safe volume profiles, and keep resource
            storage selections tied to managed policy.
          </p>
        </div>

        <aside className="hero-panel__utility">
          <div className="utility-card">
            <div>
              <p className="utility-card__label">Platform tools</p>
              <p className="utility-card__value">Storage inventory</p>
            </div>
            <div className="utility-card__actions">
              <button
                className="button"
                disabled={!canManage || submitStatus === 'loading'}
                onClick={() =>
                  change(() => {
                    void onRefresh()
                  })
                }
                type="button"
              >
                Refresh
              </button>
              <button
                className="button"
                disabled={!canManage || submitStatus === 'loading'}
                onClick={() => open(null)}
                type="button"
              >
                New profile
              </button>
            </div>
            <p className="utility-card__note">
              Profiles marked as default are the first choice resource forms can preselect for new
              volumes.
            </p>
          </div>
        </aside>
      </section>

      {canManage && (
        <Field
          label="Deployment target"
          hint="Inventory and the storage class in the form belong to this target. The profile keeps its other targets."
        >
          <select
            className="field__control"
            value={deploymentTargetId}
            disabled={submitStatus === 'loading'}
            onChange={(event) => {
              const id = event.target.value
              change(() => onSelectTarget(id))
            }}
          >
            {targets.length === 0 && <option value="">No deployment targets</option>}
            {targets.map((target) => (
              <option key={target.id} value={target.id}>
                {target.displayName}
                {target.enabled ? '' : ' · Disabled'}
              </option>
            ))}
          </select>
        </Field>
      )}

      {!canManage && (
        <section className="panel">
          <div className="empty-state empty-state--error">
            Platform administrator access is required for storage settings.
          </div>
        </section>
      )}

      <div className="storage-summary-grid">
        <section className="summary-panel">
          <p className="summary-panel__label">Profiles</p>
          <p className="summary-panel__value">{profiles.length}</p>
          <p className="summary-panel__helper">
            {profiles.filter((profile) => profile.isEnabled).length} enabled
          </p>
        </section>
        <section className="summary-panel">
          <p className="summary-panel__label">Storage classes</p>
          <p className="summary-panel__value">{storageClasses.length}</p>
          <p className="summary-panel__helper">
            {storageClasses.find((item) => item.isDefault)?.name ?? 'No default'}
          </p>
        </section>
        <section className="summary-panel">
          <p className="summary-panel__label">Persistent volumes</p>
          <p className="summary-panel__value">{persistentVolumes.length}</p>
          <p className="summary-panel__helper">
            {persistentVolumes.filter((item) => item.owner.resourceId).length} managed
          </p>
        </section>
        <section className="summary-panel">
          <p className="summary-panel__label">Volume claims</p>
          <p className="summary-panel__value">{persistentVolumeClaims.length}</p>
          <p className="summary-panel__helper">
            {persistentVolumeClaims.filter((item) => item.owner.resourceId).length} managed
          </p>
        </section>
      </div>

      <div className="resource-groups-layout resource-groups-layout--wide-form">
        <section className="panel resource-groups-list-panel">
          <div className="panel__header">
            <div>
              <p className="panel__eyebrow">Policy</p>
              <h2 className="panel__title">Storage profiles</h2>
            </div>
            <span className="panel__meta">{filteredProfiles.length} visible</span>
          </div>

          <label className="field">
            <span className="field__label">Search</span>
            <input
              className="field__control"
              value={query}
              onChange={(event) => setQuery(event.target.value)}
              placeholder="Find by name, class, tenant, or resource type"
            />
          </label>

          {status === 'loading' && <div className="empty-state">Loading storage settings...</div>}

          {status === 'error' && (
            <div className="empty-state empty-state--error">
              {error || 'Unable to load storage settings.'}
            </div>
          )}

          {status === 'success' && filteredProfiles.length === 0 && (
            <div className="empty-state">
              {profiles.length === 0
                ? 'No storage profiles exist yet.'
                : 'No storage profiles match this search.'}
            </div>
          )}

          {filteredProfiles.length > 0 && (
            <div className="list">
              {filteredProfiles.map((profile) => (
                <article
                  data-testid={`storage-profile-row-${profile.id}`}
                  className={`list-row list-row--interactive${selectedId === profile.id ? ' is-selected' : ''}`}
                  key={profile.id}
                >
                  <button
                    className="list-row__button"
                    disabled={submitStatus === 'loading'}
                    onClick={() => open(profile)}
                    type="button"
                  >
                    <div className="list-row__primary">
                      <h3>{profile.displayName}</h3>
                      <p>{profile.description || 'No description provided yet.'}</p>
                    </div>
                    <div className="list-row__secondary">
                      <span
                        className={`status-pill${profile.isDefault ? ' status-pill--accent' : ''}`}
                      >
                        {profile.isDefault ? 'Default' : profile.isEnabled ? 'Enabled' : 'Disabled'}
                      </span>
                      <span className="list-row__meta">
                        {classLabel(profile)} · {profileResourceLabel(profile)}
                      </span>
                    </div>
                  </button>

                  <div className="row-actions">
                    <button
                      className="button"
                      disabled={!canManage || submitStatus === 'loading'}
                      onClick={() => open(profile)}
                      type="button"
                    >
                      Edit
                    </button>
                    <button
                      className="button"
                      disabled={!canManage || submitStatus === 'loading'}
                      onClick={() => copy(profile)}
                      type="button"
                    >
                      Create a copy
                    </button>
                    <button
                      className="button"
                      disabled={!canManage || profile.isDefault || submitStatus === 'loading'}
                      onClick={() => setDeleting(profile)}
                      title={
                        profile.isDefault
                          ? 'Make another profile the default before deleting this one.'
                          : undefined
                      }
                      type="button"
                    >
                      Delete
                    </button>
                  </div>
                </article>
              ))}
            </div>
          )}
        </section>

        {canManage && deploymentTargetId && hasDiscovery ? (
          <StorageProfileForm
            key={`${selectedProfile?.id ?? `create:${copySource?.id ?? ''}`}:${formRevision.revision}:${deploymentTargetId}:${formGeneration}`}
            deploymentTargetId={deploymentTargetId}
            targetName={targetName}
            onDirtyChange={setDirty}
            profile={selectedProfile}
            copySource={copySource}
            storageClasses={storageClasses}
            submitStatus={submitStatus}
            submitError={submitError}
            onUpdate={async (id, input) => {
              await onUpdate(id, input)
              if (mounted.current) setDirty(false)
            }}
            onCreate={async (input) => {
              await onCreate(input)
              if (!mounted.current) return
              setDirty(false)
              setCopySource(null)
            }}
            onCancel={selectedProfile || copySource ? () => open(null) : undefined}
          />
        ) : (
          <section className="panel">
            <div className="empty-state">
              {canManage
                ? deploymentTargetId
                  ? 'Load storage inventory to edit profiles.'
                  : 'Load a deployment target to edit profiles.'
                : 'Storage profile editing requires platform administrator access.'}
            </div>
          </section>
        )}
      </div>

      {pending && (
        <ConfirmationDialog
          title="Discard storage changes?"
          confirmLabel="Discard changes"
          onCancel={() => setPending(null)}
          onConfirm={() => {
            setDirty(false)
            pending.run()
            setPending(null)
          }}
        >
          The unsaved storage profile will be discarded.
        </ConfirmationDialog>
      )}
      {canManage && deleting && (
        <ConfirmationDialog
          title={`Delete ${deleting.displayName}?`}
          confirmLabel="Delete profile"
          busy={removing}
          onCancel={closeDeletion}
          onConfirm={() => void confirmDeletion(deleting)}
        >
          Only a profile that no resource uses can be deleted. Restoring a backup of a resource that
          used it will require another profile.
          {removeError && <Notice tone="error">{removeError}</Notice>}
        </ConfirmationDialog>
      )}
      {canManage && hasDiscovery && !discoveryCurrent && (
        <p role="status">
          Storage inventory is stale or incomplete. Saving a profile reads it again first.
        </p>
      )}
      <div className="storage-inventory-grid">
        <section className="panel">
          <div className="panel__header">
            <div>
              <p className="panel__eyebrow">Kubernetes</p>
              <h2 className="panel__title">Storage classes</h2>
            </div>
            <span className="panel__meta">{storageClasses.length} total</span>
          </div>
          <div className="storage-table">
            {storageClasses.map((item) => (
              <div className="storage-table__row" key={item.name}>
                <div>
                  <strong>{item.name}</strong>
                  <span>{item.provisioner}</span>
                </div>
                <span>{item.isDefault ? 'Default' : (item.volumeBindingMode ?? 'Class')}</span>
                <span>
                  {item.allowVolumeExpansion
                    ? 'Expandable'
                    : (item.reclaimPolicy ?? 'Policy unset')}
                </span>
              </div>
            ))}
            {hasDiscovery && storageClasses.length === 0 && (
              <div className="empty-state">No storage classes discovered.</div>
            )}
          </div>
        </section>

        <section className="panel">
          <div className="panel__header">
            <div>
              <p className="panel__eyebrow">Kubernetes</p>
              <h2 className="panel__title">Volume claims</h2>
            </div>
            <span className="panel__meta">{persistentVolumeClaims.length} total</span>
          </div>
          <div className="storage-table">
            {persistentVolumeClaims.slice(0, 8).map((item) => (
              <div className="storage-table__row" key={`${item.namespace}/${item.name}`}>
                <div>
                  <strong>{item.name}</strong>
                  <span>{item.namespace}</span>
                </div>
                <span>{item.storageClassName ?? 'No class'}</span>
                <span>
                  {item.requestedCapacity ?? item.capacity ?? item.status ?? 'No capacity'}
                </span>
                <span>{ownerLabel(item.owner)}</span>
              </div>
            ))}
            {hasDiscovery && persistentVolumeClaims.length === 0 && (
              <div className="empty-state">No volume claims discovered.</div>
            )}
          </div>
        </section>
      </div>
    </div>
  )
}

interface StorageProfileFormProps {
  deploymentTargetId: string
  targetName: (id: string) => string
  onDirtyChange: (dirty: boolean) => void
  /** The profile to edit; without one the form creates a profile. */
  profile: StorageProfile | null
  /** The profile that prefills a new one. */
  copySource: StorageProfile | null
  storageClasses: KubernetesStorageClass[]
  submitStatus: LoadStatus
  submitError?: string
  onCreate: (input: CreateStorageProfileInput) => Promise<void>
  onUpdate: (id: string, input: UpdateStorageProfileInput) => Promise<void>
  onCancel?: () => void
}

const copyName = (name: string) => `${name.slice(0, 75)} copy`

function StorageProfileForm({
  deploymentTargetId,
  targetName,
  onDirtyChange,
  profile,
  copySource,
  storageClasses,
  submitStatus,
  submitError,
  onCreate,
  onUpdate,
  onCancel,
}: StorageProfileFormProps) {
  const mounted = useRef(false)
  useLayoutEffect(() => {
    mounted.current = true
    return () => {
      mounted.current = false
    }
  }, [])
  const [baseline] = useState(profile)
  const source = baseline ?? copySource
  const conflict =
    submitStatus !== 'loading' &&
    Boolean(baseline && profile && baseline.revision !== profile.revision)
  const defaultStorageClassName = useMemo(
    () => storageClasses.find((item) => item.isDefault)?.name ?? storageClasses[0]?.name ?? '',
    [storageClasses],
  )
  const [technicalName, setTechnicalName] = useState(baseline?.technicalName ?? '')
  const [displayName, setDisplayName] = useState(
    baseline?.displayName ?? (copySource ? copyName(copySource.displayName) : ''),
  )
  const [description, setDescription] = useState(source?.description ?? '')
  const [mediaType, setMediaType] = useState<StorageMediaType>(source?.mediaType ?? 'SSD')
  const [performanceTier, setPerformanceTier] = useState<StoragePerformanceTier>(
    source?.performanceTier ?? 'Standard',
  )
  const [isEnabled, setIsEnabled] = useState(source?.isEnabled ?? true)
  const [isDefault, setIsDefault] = useState(baseline?.isDefault ?? false)
  const sourceClass = source?.targetMappings.find(
    (mapping) => mapping.deploymentTargetId === deploymentTargetId,
  )?.storageClassName
  const fixedClass = baseline ? sourceClass : undefined
  const otherMappings = (source?.targetMappings ?? []).filter(
    (mapping) => mapping.deploymentTargetId !== deploymentTargetId,
  )
  const [removesTarget, setRemovesTarget] = useState(false)
  // A profile that does not use this target yet must not gain it by accident.
  const [storageClassName, setStorageClassName] = useState(
    sourceClass ?? (source ? '' : defaultStorageClassName),
  )
  const [allowedResourceTypes, setAllowedResourceTypes] = useState<PoleResourceType[]>(
    source?.allowedResourceTypes ?? ['pole/redis', 'pole/postgresql', 'pole/seaweedfs'],
  )
  const [tenantAccessMode, setTenantAccessMode] = useState<StorageProfileTenantAccessMode>(
    source?.tenantAccess.mode ?? 'AllTenants',
  )
  const [tenantIdsText, setTenantIdsText] = useState(
    source?.tenantAccess.tenantIds.join(', ') ?? '',
  )
  const [minSizeGb, setMinSizeGb] = useState(source?.sizeLimits?.minSizeGb?.toString() ?? '')
  const [maxSizeGb, setMaxSizeGb] = useState(source?.sizeLimits?.maxSizeGb?.toString() ?? '')
  const [validationError, setValidationError] = useState('')

  const handleSubmit = async (event: FormEvent<HTMLFormElement>) => {
    event.preventDefault()
    if (submitStatus === 'loading' || conflict) return

    const draft = {
      technicalName,
      displayName,
      description,
      mediaType,
      performanceTier,
      isEnabled,
      isDefault,
      storageClassName: removesTarget ? '' : storageClassName,
      allowedResourceTypes,
      tenantAccessMode,
      tenantIdsText,
      minSizeGb,
      maxSizeGb,
    }
    let save: () => Promise<void>
    if (baseline) {
      const command = updateStorageProfileCommand(draft, baseline, deploymentTargetId)
      if ('error' in command) return setValidationError(command.error)
      save = () => onUpdate(baseline.id, command.input)
    } else {
      const command = createStorageProfileCommand(
        draft,
        copySource?.targetMappings ?? [],
        deploymentTargetId,
      )
      if ('error' in command) return setValidationError(command.error)
      save = () => onCreate(command.input)
    }
    setValidationError('')
    try {
      await save()
    } catch {
      return
    }
    if (!mounted.current) return

    if (!baseline) {
      setTechnicalName('')
      setDisplayName('')
      setDescription('')
      setIsDefault(false)
      setTenantAccessMode('AllTenants')
      setTenantIdsText('')
      setMinSizeGb('')
      setMaxSizeGb('')
    }
  }

  return (
    <section className="panel web-service-form-panel">
      <div className="panel__header">
        <div>
          <p className="panel__eyebrow">{baseline ? 'Edit' : 'Create'}</p>
          <h2 className="panel__title">
            {baseline
              ? 'Edit storage profile'
              : copySource
                ? `Copy of ${copySource.displayName}`
                : 'New storage profile'}
          </h2>
        </div>
      </div>

      {baseline && (
        <p className="panel__meta">
          The technical name, media, tier and storage classes are fixed. To use other values, create
          a copy.
        </p>
      )}
      {conflict && (
        <div className="form-message form-message--error">
          This profile changed on the server. Refresh and explicitly discard this draft before
          editing the current revision.
        </div>
      )}
      <form
        className="resource-group-form"
        onChange={() => onDirtyChange(true)}
        onSubmit={(event) => void handleSubmit(event)}
      >
        <RequiredFieldsNote />
        <fieldset
          disabled={submitStatus === 'loading'}
          style={{ border: 0, padding: 0, minWidth: 0 }}
        >
          <Field label="Technical name">
            <input
              className="field__control"
              value={technicalName}
              onChange={(event) => setTechnicalName(event.target.value)}
              readOnly={Boolean(baseline)}
              maxLength={63}
              required={!baseline}
              pattern="[a-z]([a-z0-9-]*[a-z0-9])?"
              placeholder="default-ssd"
            />
          </Field>
          <Field label="Display name" required>
            <input
              className="field__control"
              value={displayName}
              onChange={(event) => setDisplayName(event.target.value)}
              maxLength={80}
              placeholder="Default SSD"
            />
          </Field>

          <Field label="Description">
            <textarea
              className="field__control field__control--textarea"
              value={description}
              onChange={(event) => setDescription(event.target.value)}
              maxLength={500}
              placeholder="General-purpose profile for tenant data services."
            />
          </Field>

          <div className="form-grid form-grid--three">
            <Field label="Media">
              {baseline ? (
                <input className="field__control" value={mediaType} readOnly />
              ) : (
                <select
                  className="field__control"
                  value={mediaType}
                  onChange={(event) => setMediaType(event.target.value as StorageMediaType)}
                >
                  {mediaTypes.map((item) => (
                    <option key={item} value={item}>
                      {item}
                    </option>
                  ))}
                </select>
              )}
            </Field>
            <Field label="Tier">
              {baseline ? (
                <input className="field__control" value={performanceTier} readOnly />
              ) : (
                <select
                  className="field__control"
                  value={performanceTier}
                  onChange={(event) =>
                    setPerformanceTier(event.target.value as StoragePerformanceTier)
                  }
                >
                  {performanceTiers.map((item) => (
                    <option key={item} value={item}>
                      {item}
                    </option>
                  ))}
                </select>
              )}
            </Field>
            <Field label="Tenant access">
              <select
                className="field__control"
                value={tenantAccessMode}
                onChange={(event) =>
                  setTenantAccessMode(event.target.value as StorageProfileTenantAccessMode)
                }
              >
                <option value="AllTenants">All tenants</option>
                <option value="SelectedTenants">Selected tenants</option>
              </select>
            </Field>
          </div>

          <div className="toggle-grid">
            <label className="toggle-row">
              <input
                checked={isEnabled}
                onChange={(event) => setIsEnabled(event.target.checked)}
                type="checkbox"
              />
              <span>Enabled</span>
            </label>
            <label className="toggle-row">
              <input
                checked={isDefault}
                onChange={(event) => setIsDefault(event.target.checked)}
                type="checkbox"
              />
              <span>Default profile</span>
            </label>
          </div>

          <Field
            label="Storage class"
            required={fixedClass === undefined && otherMappings.length === 0}
            hint={
              otherMappings.length > 0
                ? `Other targets: ${otherMappings
                    .map(
                      (mapping) =>
                        `${targetName(mapping.deploymentTargetId)}: ${mapping.storageClassName}`,
                    )
                    .join(', ')}`
                : undefined
            }
          >
            {fixedClass !== undefined ? (
              <input className="field__control" value={fixedClass} readOnly />
            ) : storageClasses.length > 0 ? (
              <select
                className="field__control"
                value={storageClassName}
                onChange={(event) => setStorageClassName(event.target.value)}
              >
                <option value="">
                  {otherMappings.length > 0 ? 'Not on this target' : 'Choose a storage class'}
                </option>
                {storageClassName &&
                  !storageClasses.some((item) => item.name === storageClassName) && (
                    <option value={storageClassName}>{storageClassName} · Unavailable</option>
                  )}
                {storageClasses.map((item) => (
                  <option key={item.name} value={item.name}>
                    {item.name}
                    {item.isDefault ? ' · Default' : ''}
                  </option>
                ))}
              </select>
            ) : (
              <input
                className="field__control"
                value={storageClassName}
                onChange={(event) => setStorageClassName(event.target.value)}
                placeholder="standard"
              />
            )}
          </Field>
          {fixedClass !== undefined && otherMappings.length > 0 && (
            <label className="toggle-row">
              <input
                checked={removesTarget}
                onChange={(event) => setRemovesTarget(event.target.checked)}
                type="checkbox"
              />
              <span>
                Remove {targetName(deploymentTargetId)} from this profile. This works only while no
                resource uses the profile there.
              </span>
            </label>
          )}

          <div className="field">
            <span className="field__label">Allowed resource types</span>
            <div className="toggle-grid">
              {resourceTypes.map((item) => (
                <label className="toggle-row" key={item}>
                  <input
                    checked={allowedResourceTypes.includes(item)}
                    onChange={() =>
                      setAllowedResourceTypes((current) => toggleValue(current, item))
                    }
                    type="checkbox"
                  />
                  <span>{item}</span>
                </label>
              ))}
            </div>
          </div>

          {tenantAccessMode === 'SelectedTenants' && (
            <Field label="Tenant ids" required hint="Separate tenant ids with commas.">
              <input
                className="field__control"
                value={tenantIdsText}
                onChange={(event) => setTenantIdsText(event.target.value)}
                placeholder="tenant-a, tenant-b"
              />
            </Field>
          )}

          <div className="form-grid form-grid--three">
            <Field label="Minimum GB" hint="Leave empty for no minimum.">
              <input
                className="field__control"
                min="1"
                value={minSizeGb}
                onChange={(event) => setMinSizeGb(event.target.value)}
                type="number"
              />
            </Field>
            <Field label="Maximum GB" hint="Leave empty for no maximum.">
              <input
                className="field__control"
                min="1"
                value={maxSizeGb}
                onChange={(event) => setMaxSizeGb(event.target.value)}
                type="number"
              />
            </Field>
          </div>

          {(validationError || submitError) && (
            <div className="form-message form-message--error">{validationError || submitError}</div>
          )}

          <div className="resource-group-form__actions">
            <button
              className="button button--primary"
              disabled={submitStatus === 'loading' || conflict}
              type="submit"
            >
              {submitStatus === 'loading'
                ? 'Saving...'
                : baseline
                  ? 'Save changes'
                  : 'Create profile'}
            </button>
            {onCancel && (
              <button className="button" onClick={onCancel} type="button">
                Cancel
              </button>
            )}
          </div>
        </fieldset>
      </form>
    </section>
  )
}
