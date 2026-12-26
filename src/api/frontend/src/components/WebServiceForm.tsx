// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import {
  currentReplicas,
  fieldsFor,
  parseEnvironmentVariables,
} from '../modules/web-services/formModel'
import { useEffect, useId, useState } from 'react'
import { validationMessage } from '../api'
import { needsComputeProfile } from '../modules/web-services/needsComputeProfile'
import type { ComputeProfileChoices } from '../modules/web-services/useWebServiceEligibility'
import { Button, Notice, Field, RequiredFieldsNote } from '../ui/components'
import type {
  Cluster,
  ResourceGroup,
  IsolationScope,
  LoadStatus,
  WebService,
  WebServiceInput,
} from '../types'

interface PlacementDraft {
  computeProfileId?: string
  replicas: number
}

interface WebServiceFormProps {
  mode: 'create' | 'edit'
  resourceGroups: ResourceGroup[]
  /** The group to start with instead of the first one. It may be one that is not offered. */
  initialGroupId?: string
  initialValue?: WebService | null
  /** What is known about the cluster; nothing until it has loaded. */
  cluster?: Cluster
  /** The profiles to create with; an edit does not change the profile. */
  computeProfiles?: ComputeProfileChoices
  submitStatus: 'idle' | 'loading' | 'success' | 'error'
  submitError?: string
  scopeChoices?: { items: IsolationScope[]; status: LoadStatus; error: string; retry: () => void }
  onGroupChange?: (groupId: string) => void
  onSubmit: (input: WebServiceInput) => Promise<void>
  onCancelEdit?: () => void
  onDirtyChange?: (dirty: boolean) => void
  submitLabel?: string
  submitDisabled?: boolean
  imageHint?: string
  imageMode?: 'Image' | 'SourceBuild'
}

export function WebServiceForm({
  mode,
  resourceGroups,
  initialGroupId,
  initialValue,
  cluster,
  computeProfiles,
  submitStatus,
  submitError,
  scopeChoices,
  onGroupChange,
  onSubmit,
  onCancelEdit,
  onDirtyChange,
  submitLabel,
  submitDisabled = false,
  imageHint,
  imageMode = 'Image',
}: WebServiceFormProps) {
  const [name, setName] = useState(initialValue?.name ?? '')
  const [resourceGroupId, setResourceGroupId] = useState(
    initialValue?.resourceGroupId ?? (initialGroupId || resourceGroups[0]?.id || ''),
  )
  const unavailableGroup = Boolean(
    mode === 'create' &&
    resourceGroupId &&
    !resourceGroups.some((group) => group.id === resourceGroupId),
  )
  const [isolationScopeId, setIsolationScopeId] = useState(initialValue?.isolationScopeId ?? '')
  const scopes = scopeChoices ?? { items: [], status: 'idle', error: '', retry: () => {} }
  const unavailableScope = Boolean(
    isolationScopeId && !scopes.items.some((scope) => scope.id === isolationScopeId),
  )
  const [exposure, setExposure] = useState<'Private' | 'Public'>(
    initialValue?.exposure.mode ?? 'Private',
  )
  const [internetAccess, setInternetAccess] = useState(initialValue?.spec.internetAccess ?? false)
  const [imageServer, setImageServer] = useState(initialValue?.spec.image?.server ?? '')
  const [imageName, setImageName] = useState(initialValue?.spec.image?.name ?? '')
  const [imageTag, setImageTag] = useState(initialValue?.spec.image?.tag ?? 'latest')
  const [probePath, setProbePath] = useState(initialValue?.spec.probes?.readiness.path ?? '/health')
  const [servicePort, setServicePort] = useState(
    String(initialValue?.spec.config.portMappings[0]?.servicePort ?? 80),
  )
  const [targetPort, setTargetPort] = useState(
    initialValue?.spec.config.portMappings[0]?.targetPort ?? '8080',
  )
  // Undefined means that the probe port follows the container port.
  const [editedProbePort, setEditedProbePort] = useState(
    initialValue && fieldsFor(initialValue).probePort,
  )
  const probePort = editedProbePort ?? targetPort
  const probePortDiffers =
    probePort.trim() !== '' && targetPort.trim() !== '' && probePort.trim() !== targetPort.trim()
  const [portName, setPortName] = useState(
    initialValue?.spec.config.portMappings[0]?.name ?? 'http',
  )
  const [environmentText, setEnvironmentText] = useState(
    Object.entries(initialValue?.spec.config.environmentVariables ?? {})
      .map(([key, value]) => `${key}=${value}`)
      .join('\n'),
  )
  // Undefined until the user changes the profile or the replicas.
  const [placement, setPlacement] = useState<PlacementDraft | undefined>()
  // The page says above the form that the cluster takes nothing new.
  const paused = mode === 'create' && cluster?.acceptsWorkloads === false
  const noPublicAccess =
    mode === 'create' && exposure === 'Public' && !paused && cluster?.publicAccess === false
  const profiles = computeProfiles?.items ?? []
  const profilesStatus = computeProfiles?.status ?? 'idle'
  const computeProfileId =
    placement?.computeProfileId ??
    (profiles.length === 1 && !profiles[0].isDefault ? profiles[0].id : undefined)
  const replicas = placement?.replicas ?? 1
  const profileBlocked =
    mode === 'create' &&
    (profilesStatus !== 'success' ||
      (computeProfileId
        ? !profiles.some((profile) => profile.id === computeProfileId)
        : !profiles.some((profile) => profile.isDefault)))
  const [validationError, setValidationError] = useState('')
  const [failure, setFailure] = useState<unknown>(null)
  const fieldId = useId()
  const fieldError = (field: string) => validationMessage(failure, field)
  const snapshot = JSON.stringify({
    name,
    resourceGroupId,
    isolationScopeId,
    exposure,
    internetAccess,
    imageServer,
    imageName,
    imageTag,
    probePath,
    probePort,
    servicePort,
    targetPort,
    portName,
    environmentText,
    placement,
  })
  const [savedSnapshot, setSavedSnapshot] = useState(snapshot)
  const dirty = snapshot !== savedSnapshot
  const [loadedRevision, setLoadedRevision] = useState(initialValue?.activeRevision)
  // Adopt refreshed server values only when this form has no unsaved draft.
  if (initialValue && initialValue.activeRevision !== loadedRevision && !dirty) {
    const fields = fieldsFor(initialValue)
    setLoadedRevision(initialValue.activeRevision)
    setName(fields.name)
    setResourceGroupId(fields.resourceGroupId)
    setIsolationScopeId(fields.isolationScopeId)
    setExposure(fields.exposure)
    setInternetAccess(fields.internetAccess)
    setImageServer(fields.imageServer)
    setImageName(fields.imageName)
    setImageTag(fields.imageTag)
    setProbePath(fields.probePath)
    setEditedProbePort(fields.probePort)
    setServicePort(fields.servicePort)
    setTargetPort(fields.targetPort)
    setPortName(fields.portName)
    setEnvironmentText(fields.environmentText)
    setPlacement(undefined)
    setValidationError('')
    setFailure(null)
    setSavedSnapshot(JSON.stringify(fields))
  }
  useEffect(() => {
    onDirtyChange?.(dirty)
    return () => onDirtyChange?.(false)
  }, [dirty, onDirtyChange])

  const changePlacement = (change: Partial<PlacementDraft>) =>
    setPlacement({ computeProfileId, replicas, ...change })

  const handleSubmit = async (event: React.FormEvent<HTMLFormElement>) => {
    event.preventDefault()
    if (submitDisabled || paused || submitStatus === 'loading') return
    if (!name.trim()) {
      setValidationError('Name is required.')
      return
    }
    if (!resourceGroupId) {
      setValidationError('Resource group is required.')
      return
    }
    if (unavailableGroup) {
      setValidationError('Select an available resource group.')
      return
    }
    if (mode === 'create' && (scopes.status === 'loading' || unavailableScope)) {
      setValidationError('Select an available isolation scope or use the group default.')
      return
    }
    if (imageMode === 'Image' && (!imageServer.trim() || !imageName.trim() || !imageTag.trim())) {
      setValidationError('Image registry, name, and tag are required.')
      return
    }
    if (noPublicAccess) {
      setValidationError('The cluster has no public access. Make the service private.')
      return
    }
    if (profileBlocked) {
      setValidationError(
        'The service needs an available compute profile. Select one or ask a platform administrator to configure profiles.',
      )
      return
    }
    if (mode === 'create' && (!Number.isInteger(replicas) || replicas < 1 || replicas > 1000)) {
      setValidationError('Replicas must be a whole number from 1 to 1000.')
      return
    }

    setValidationError('')
    setFailure(null)
    try {
      await onSubmit({
        expectedRevision: mode === 'edit' ? loadedRevision : undefined,
        name: name.trim(),
        exposure,
        internetAccess,
        resourceGroupId,
        isolationScopeId: isolationScopeId.trim() || undefined,
        imageServer: imageServer.trim(),
        imageName: imageName.trim(),
        imageTag: imageTag.trim(),
        probePath: probePath.trim(),
        probePort: probePort.trim(),
        servicePort: Number(servicePort),
        targetPort: targetPort.trim(),
        portName: portName.trim(),
        environmentVariables: parseEnvironmentVariables(environmentText),
        connectionEnvironmentReferences:
          initialValue?.spec.config.connectionEnvironmentReferences ?? {},
        secretEnvironmentReferences: initialValue?.spec.config.secretEnvironmentReferences ?? {},
        tags: initialValue?.tags ?? [],
        autoscaling: initialValue?.spec.autoscaling ?? null,
        metrics: initialValue?.spec.metrics ?? null,
        ...(initialValue && mode === 'edit'
          ? { replicas: currentReplicas(initialValue) }
          : { computeProfileId, replicas }),
      })
      setSavedSnapshot(snapshot)
    } catch (error) {
      setFailure(error)
      setValidationError(error instanceof Error ? error.message : 'Unable to save the service.')
    }
  }

  return (
    <section className="panel web-service-form-panel">
      <div className="panel__header">
        <div>
          <p className="panel__eyebrow">{mode === 'create' ? 'Create' : 'Edit'}</p>
          <h2 className="panel__title">
            {mode === 'create' ? 'New web service' : 'Service configuration'}
          </h2>
        </div>
      </div>

      <form className="resource-group-form" onSubmit={(event) => void handleSubmit(event)}>
        <RequiredFieldsNote />
        {mode === 'edit' && dirty && initialValue?.activeRevision !== loadedRevision && (
          <div className="form-message" role="status">
            The service changed while this draft was open. Your draft is kept. Discard changes to
            load the latest configuration.
          </div>
        )}
        <fieldset
          className="web-service-form__fields"
          disabled={submitStatus === 'loading' || submitDisabled || paused}
        >
          <Field
            label="Name"
            required={mode === 'create'}
            hint={mode === 'edit' ? 'Web service names are fixed after creation.' : undefined}
          >
            <input
              className="field__control"
              disabled={mode === 'edit'}
              value={name}
              onChange={(event) => setName(event.target.value)}
              placeholder="pole-api"
              aria-invalid={Boolean(fieldError('name'))}
              aria-describedby={fieldError('name') ? `${fieldId}-name-error` : undefined}
            />
            {fieldError('name') && (
              <span id={`${fieldId}-name-error`} className="field-error">
                {fieldError('name')}
              </span>
            )}
          </Field>

          <Field label="Resource group" required={mode === 'create'}>
            <select
              className="field__control"
              disabled={mode === 'edit'}
              value={resourceGroupId}
              onChange={(event) => {
                setResourceGroupId(event.target.value)
                onGroupChange?.(event.target.value)
                setIsolationScopeId('')
              }}
            >
              <option value="">Select a group</option>
              {unavailableGroup && (
                <option value={resourceGroupId} disabled>
                  Selected group is no longer available
                </option>
              )}
              {resourceGroups.map((group) => (
                <option key={group.id} value={group.id}>
                  {group.name}
                </option>
              ))}
            </select>
            {unavailableGroup && (
              <span className="field-error">
                The selected resource group is no longer available. Select another one.
              </span>
            )}
            {fieldError('resourceGroupId') && (
              <span className="field-error">{fieldError('resourceGroupId')}</span>
            )}
          </Field>

          {mode === 'create' && (
            <div className="field">
              <label className="field__label" htmlFor="new-web-service-isolation-scope">
                Isolation scope
              </label>
              <select
                id="new-web-service-isolation-scope"
                className="field__control"
                value={isolationScopeId}
                disabled={
                  !resourceGroupId ||
                  unavailableGroup ||
                  scopes.status === 'loading' ||
                  !scopeChoices
                }
                onChange={(event) => setIsolationScopeId(event.target.value)}
              >
                <option value="">
                  {scopes.status === 'loading' ? 'Loading isolation scopes…' : 'Group default'}
                </option>
                {scopes.items
                  .filter((scope) => !scope.isDefault)
                  .map((scope) => (
                    <option key={scope.id} value={scope.id}>
                      {scope.name}
                    </option>
                  ))}
                {unavailableScope && (
                  <option value={isolationScopeId} disabled>
                    Selected scope unavailable
                  </option>
                )}
              </select>
              <span className="field__hint">
                Use the group's default isolation, or choose another scope by name.
              </span>
              {scopes.status === 'error' && (
                <Notice tone="error">
                  {scopes.error} You can use the group default.
                  <Button onClick={scopes.retry}>Retry scopes</Button>
                </Notice>
              )}
            </div>
          )}

          {imageMode === 'Image' && (
            <fieldset
              disabled={Boolean(
                initialValue?.spec.imageAuthority &&
                initialValue.spec.imageAuthority.mode !== 'Direct',
              )}
            >
              <div className="form-grid">
                <Field label="Image registry" required>
                  <input
                    className="field__control"
                    value={imageServer}
                    onChange={(event) => setImageServer(event.target.value)}
                    placeholder="docker.io"
                    aria-invalid={Boolean(fieldError('spec.image.server'))}
                    aria-describedby={
                      fieldError('spec.image') ? `${fieldId}-image-error` : undefined
                    }
                  />
                </Field>
                <Field label="Image name" required>
                  <input
                    className="field__control"
                    value={imageName}
                    onChange={(event) => setImageName(event.target.value)}
                    placeholder="nginxinc/nginx-unprivileged"
                    aria-invalid={Boolean(fieldError('spec.image.name'))}
                    aria-describedby={
                      fieldError('spec.image') ? `${fieldId}-image-error` : undefined
                    }
                  />
                </Field>
                <Field label="Tag" required>
                  <input
                    className="field__control"
                    value={imageTag}
                    onChange={(event) => setImageTag(event.target.value)}
                    placeholder="latest"
                    aria-invalid={Boolean(fieldError('spec.image.tag'))}
                    aria-describedby={
                      fieldError('spec.image') ? `${fieldId}-image-error` : undefined
                    }
                  />
                </Field>
              </div>
            </fieldset>
          )}
          {imageHint && <p className="field__hint">{imageHint}</p>}
          {fieldError('spec.image') && (
            <p id={`${fieldId}-image-error`} className="field-error">
              {fieldError('spec.image')}
            </p>
          )}

          <Field
            label="Exposure"
            hint="Private services have no public ingress; resource-to-resource access requires declared connections. Public services receive generated hostnames."
          >
            <select
              className="field__control"
              value={exposure}
              onChange={(event) => setExposure(event.target.value as 'Private' | 'Public')}
            >
              <option value="Private">Private</option>
              <option value="Public">Public</option>
            </select>
            {fieldError('exposure') && (
              <span className="field-error">{fieldError('exposure')}</span>
            )}
          </Field>

          <div className="field">
            <label className="toggle-row">
              <input
                type="checkbox"
                checked={internetAccess}
                aria-describedby={`${fieldId}-internet-access-hint`}
                onChange={(event) => setInternetAccess(event.target.checked)}
              />
              <span>Allow internet access</span>
            </label>
            <span id={`${fieldId}-internet-access-hint`} className="field__hint">
              Lets the service open connections to public addresses. Private networks stay closed.
              Other resources need a declared connection.
            </span>
          </div>

          {mode === 'create' && (
            <section className="form-message" aria-label="Placement">
              <strong>Placement</strong>
              {fieldError('placement') && <p className="field-error">{fieldError('placement')}</p>}
              {noPublicAccess && (
                <p>
                  The cluster has no public access. Make the service private or ask a platform
                  administrator to configure it.
                </p>
              )}
              {exposure === 'Public' && !noPublicAccess && cluster?.publicBaseDomain && (
                <p className="field__hint">Generated hostname: ….{cluster.publicBaseDomain}</p>
              )}
              {profileBlocked && (
                <p role="status">
                  {profilesStatus === 'error'
                    ? 'Compute profiles are unavailable. Retry loading them.'
                    : profilesStatus !== 'success'
                      ? 'Loading compute profiles…'
                      : profiles.length
                        ? 'Choose an available compute profile.'
                        : 'No eligible compute profile is available. Ask a platform administrator to configure one.'}
                  {profilesStatus === 'error' && (
                    <Button onClick={computeProfiles?.retry}>Retry profiles</Button>
                  )}
                </p>
              )}
              <div className="form-grid">
                <Field label="Replicas" required>
                  <input
                    className="field__control"
                    type="number"
                    min="1"
                    max="1000"
                    value={replicas}
                    onChange={(event) => changePlacement({ replicas: Number(event.target.value) })}
                  />
                </Field>
                <Field
                  label="Compute profile"
                  // The form selects the only profile itself.
                  required={profiles.length > 1 && needsComputeProfile(profiles)}
                  hint="CPU and memory for each replica."
                >
                  <select
                    className="field__control"
                    value={computeProfileId ?? ''}
                    onChange={(event) =>
                      changePlacement({ computeProfileId: event.target.value || undefined })
                    }
                  >
                    <option value="">
                      {profiles.some((profile) => profile.isDefault)
                        ? 'Default profile'
                        : 'Select a profile'}
                    </option>
                    {profiles.map((profile) => (
                      <option key={profile.id} value={profile.id}>
                        {profile.displayName}
                        {profile.isDefault ? ' (default)' : ''}
                      </option>
                    ))}
                  </select>
                </Field>
              </div>
            </section>
          )}

          <div className="form-grid form-grid--three">
            <Field label="Service port" required hint="The port that clients connect to.">
              <input
                className="field__control"
                type="number"
                min="1"
                max="65535"
                value={servicePort}
                onChange={(event) => setServicePort(event.target.value)}
              />
            </Field>
            <Field label="Container port" required hint="The port that the application listens on.">
              <input
                className="field__control"
                value={targetPort}
                onChange={(event) => setTargetPort(event.target.value)}
              />
            </Field>
            <Field label="Port name" hint="Optional, for example http.">
              <input
                className="field__control"
                value={portName}
                onChange={(event) => setPortName(event.target.value)}
              />
            </Field>
          </div>
          <div className="form-grid form-grid--three">
            <Field
              label="Probe path"
              required
              hint="The HTTP path that answers when the application is healthy."
            >
              <input
                className="field__control"
                value={probePath}
                onChange={(event) => setProbePath(event.target.value)}
              />
            </Field>
            <Field
              label="Probe port"
              required
              hint="The port for health checks, usually the container port."
            >
              <input
                className="field__control"
                value={probePort}
                aria-describedby={probePortDiffers ? `${fieldId}-probe-port-warning` : undefined}
                onChange={(event) => setEditedProbePort(event.target.value)}
              />
            </Field>
          </div>
          {probePortDiffers && (
            <Notice tone="warning" id={`${fieldId}-probe-port-warning`}>
              Health probes check port {probePort.trim()}, but traffic goes to container port{' '}
              {targetPort.trim()}. Make sure that the application listens on both.
            </Notice>
          )}

          <Field label="Environment variables" hint="One `KEY=value` per line.">
            <textarea
              className="field__control field__control--textarea"
              value={environmentText}
              onChange={(event) => setEnvironmentText(event.target.value)}
              placeholder={'ASPNETCORE_ENVIRONMENT=Production\nLOG_LEVEL=Information'}
            />
          </Field>

          {fieldError('spec.config') && <p className="field-error">{fieldError('spec.config')}</p>}
          {fieldError('spec.probes') && <p className="field-error">{fieldError('spec.probes')}</p>}
          {(validationError || submitError) && (
            <Notice tone="error">{validationError || submitError}</Notice>
          )}
          {mode === 'edit' && (
            <div className="form-message">
              Change replicas and the compute profile in the Deployments tab.
            </div>
          )}

          <div className="resource-group-form__actions">
            <Button
              variant="primary"
              disabled={
                submitDisabled ||
                profileBlocked ||
                submitStatus === 'loading' ||
                (mode === 'create' &&
                  (noPublicAccess || scopes.status === 'loading' || unavailableScope))
              }
              type="submit"
            >
              {submitStatus === 'loading'
                ? 'Saving…'
                : (submitLabel ?? (mode === 'create' ? 'Create service' : 'Save changes'))}
            </Button>
            {mode === 'edit' && onCancelEdit && (
              <button className="button" disabled={!dirty} onClick={onCancelEdit} type="button">
                Discard changes
              </button>
            )}
          </div>
        </fieldset>
      </form>
    </section>
  )
}
