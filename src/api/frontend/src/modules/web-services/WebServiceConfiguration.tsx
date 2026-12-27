// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useEffect, useId, useRef, useState, type ReactNode } from 'react'
import { ApiError, validationMessage } from '../../api'
import { quotaRefusal } from '../../data/quotaRefusal'
import { useProviderInvalidation } from '../../data/useProviderInvalidation'
import { useScopedMutation } from '../../hooks/useScopedMutation'
import { useAppServices } from '../../shell/AppContext'
import { accessDenied } from '../../shell/permissions'
import { Button, ConfirmationDialog, Field, Notice } from '../../ui/components'
import { EditedSetting, ReadOnlySetting, SaveBar, SettingsSection } from '../../ui/Settings'
import { gitProviderPermissions } from '../platform/permissions'
import { saveWebServiceConfiguration } from './api'
import {
  changeSettings,
  conflictsOf,
  describeChanges,
  editedSettings,
  emptyDraft,
  hasOneHealthCheck,
  problemsOf,
  resolveConflict,
  savedSettings,
  settingText,
  specOf,
  withoutSettled,
  type ConfigurationDraft,
  type Conflict,
  type SettingName,
  type Settings,
} from './configurationDraft'
import { invalidateWebServiceState } from './invalidate'
import type { WebService } from './types'
import { useSourceBuildsManager } from './useSourceBuilds'
import { useWebServiceEligibility } from './useWebServiceEligibility'
import { VariableFields } from './VariableFields'
import { WebServiceDomains } from './WebServiceDomains'
import { WebServiceSource } from './WebServiceSource'

/** The names that the server gives the settings when it refuses one. */
const serverFields: Partial<Record<SettingName, string>> = {
  imageServer: 'spec.image.server',
  imageName: 'spec.image.name',
  imageTag: 'spec.image.tag',
  instances: 'replicas',
  computeProfileId: 'computeProfileId',
  exposure: 'exposure',
  targetPort: 'spec.config.portMappings.targetPort',
  servicePort: 'spec.config.portMappings.servicePort',
  portName: 'spec.config.portMappings.name',
  startupPath: 'spec.probes.startup.path',
  startupPort: 'spec.probes.startup.port',
  livenessPath: 'spec.probes.liveness.path',
  livenessPort: 'spec.probes.liveness.port',
  readinessPath: 'spec.probes.readiness.path',
  readinessPort: 'spec.probes.readiness.port',
}
const advancedSettings: SettingName[] = [
  'servicePort',
  'portName',
  'startupPath',
  'startupPort',
  'livenessPath',
  'livenessPort',
  'readinessPath',
  'readinessPort',
]
const healthChecks = [
  ['Startup', ['startupPath'], ['startupPort']],
  ['Liveness', ['livenessPath'], ['livenessPort']],
  ['Readiness', ['readinessPath'], ['readinessPort']],
] as const satisfies [string, SettingName[], SettingName[]][]
const allPaths: SettingName[] = ['readinessPath', 'livenessPath', 'startupPath']
const allPorts: SettingName[] = ['readinessPort', 'livenessPort', 'startupPort']

export function WebServiceConfiguration({
  service,
  active,
  canConfigure,
  canBuild,
  onDirtyChange,
  onRefresh,
  onChanged,
}: {
  service: WebService
  /** Whether the section is open; it stays mounted, so a draft survives a look at another one. */
  active: boolean
  canConfigure: boolean
  canBuild: boolean
  onDirtyChange: (dirty: boolean) => void
  onRefresh: () => Promise<WebService | null>
  onChanged: () => Promise<unknown>
}) {
  const { api, tenant, navigation, notifications } = useAppServices()
  const origin = useProviderInvalidation(api)
  const profiles = useWebServiceEligibility(api, active && canConfigure, service.resourceGroupId)
  const builds = useSourceBuildsManager({
    apiBaseUrl: api.baseUrl,
    token: api.token,
    tenantId: api.tenantId,
    webServiceId: service.id,
    canWrite: canBuild,
    readSources: !accessDenied(tenant, gitProviderPermissions.read),
    enabled: active,
  })
  const mutation = useScopedMutation(`${origin.identity}:${service.id}:${canConfigure}`)
  const formId = useId()
  const domainsId = useId()
  const form = useRef<HTMLDivElement>(null)

  const [draft, setDraft] = useState<ConfigurationDraft>(emptyDraft)
  const [seenRevision, setSeenRevision] = useState(service.activeRevision)
  const [acceptedRevision, setAcceptedRevision] = useState<number | null>(null)
  if (acceptedRevision !== null && service.activeRevision >= acceptedRevision) {
    // The page can read the new version before or after the answer to the save arrives.
    setAcceptedRevision(null)
    setSeenRevision(service.activeRevision)
    setDraft(emptyDraft)
  } else if (service.activeRevision !== seenRevision) {
    setSeenRevision(service.activeRevision)
    setDraft(withoutSettled(service, draft))
  }
  // Without the permission nobody could save or discard the draft.
  if (!canConfigure && draft !== emptyDraft) setDraft(emptyDraft)
  const [tried, setTried] = useState(false)
  /** What the last save sent: its refusal is about these values and not about later ones. */
  const [sent, setSent] = useState<Settings | null>(null)
  const [discarding, setDiscarding] = useState(false)
  const [advancedOpen, setAdvancedOpen] = useState(false)
  const [sourceDirty, setSourceDirty] = useState(false)
  const [domainsDirty, setDomainsDirty] = useState(false)

  const saved = savedSettings(service)
  const settings = editedSettings(service, draft)
  const conflicts = conflictsOf(service, draft)
  const problems = problemsOf(service, draft)
  const { compute } = service.placement ?? {}
  const sizeOf = (name: string, requests: { cpuMillis: number; memoryMi: number }) =>
    `${name}: ${requests.cpuMillis} mCPU, ${requests.memoryMi} MiB`
  const profileName = (id: string) =>
    (id === saved.computeProfileId
      ? compute?.displayName
      : profiles.items.find((profile) => profile.id === id)?.displayName) ?? 'another profile'
  const changes = describeChanges(service, draft, profileName)
  // An accepted save is not lost when the reader leaves.
  const dirty = changes.length > 0 && acceptedRevision === null
  const anyDirty = dirty || sourceDirty || domainsDirty
  useEffect(() => {
    onDirtyChange(anyDirty)
    return () => onDirtyChange(false)
  }, [anyDirty, onDirtyChange])

  const locked = mutation.busy || acceptedRevision !== null
  const change = (next: Partial<Settings>) =>
    setDraft((current) => changeSettings(service, current, next))
  const refusal = (names: readonly SettingName[]) => {
    if (names.some((name) => sent?.[name] !== settings[name])) return ''
    return (
      names
        .map((name) => serverFields[name] && validationMessage(mutation.error, serverFields[name]))
        .find(Boolean) ||
      (names[0] === 'instances' && quotaRefusal(mutation.error, ['WorkloadInstances'], 'change')) ||
      (names[0] === 'computeProfileId' &&
        quotaRefusal(mutation.error, ['CpuMillis', 'MemoryMi'], 'change')) ||
      ''
    )
  }
  const errorOf = (names: readonly SettingName[]) =>
    names.map((name) => problems.settings[name]).find(Boolean) || refusal(names)

  const resolve = (resolved: Conflict[], keep: 'mine' | 'server') =>
    setDraft((current) =>
      resolved.reduce((result, conflict) => resolveConflict(result, conflict, keep), current),
    )
  /** Several names are one field: the health checks, while all of them are the same. */
  const settingConflict = (names: readonly SettingName[]) => {
    const both = conflicts.filter(
      (item) => item.kind === 'setting' && names.includes(item.name),
    ) as Extract<Conflict, { kind: 'setting' }>[]
    if (both.length === 0) return null
    const [{ name, server }] = both
    return (
      <ConflictQuestion
        text={`Somebody changed this to “${settingText(name, server, profileName)}” while you edited it.`}
        server="Use the new value"
        mine="Keep mine"
        onResolve={(keep) => resolve(both, keep)}
      />
    )
  }
  const variableConflicts = Object.fromEntries(
    conflicts.flatMap((conflict) =>
      conflict.kind === 'variable'
        ? [
            [
              conflict.id,
              <ConflictQuestion
                text={
                  conflict.server === null
                    ? 'Somebody removed this variable while you edited it.'
                    : `Somebody changed ${conflict.name} to “${conflict.server}” while you edited it.`
                }
                server={conflict.server === null ? 'Remove it' : 'Use the new value'}
                mine={conflict.edit.removed ? 'Remove it anyway' : 'Keep mine'}
                onResolve={(keep) => resolve([conflict], keep)}
              />,
            ],
          ]
        : [],
    ),
  )
  const was = (name: SettingName) =>
    name in draft.settings ? `was ${settingText(name, saved[name], profileName)}` : undefined

  const text = (
    label: string,
    names: readonly SettingName[],
    { hint, numeric, wide }: { hint?: string; numeric?: boolean; wide?: boolean } = {},
  ) => {
    const [name] = names
    const value = String(settings[name])
    if (!canConfigure)
      return (
        <ReadOnlySetting key={label} label={label}>
          {value || 'None'}
        </ReadOnlySetting>
      )
    const error = errorOf(names)
    return (
      <EditedSetting key={label} changed={name in draft.settings} wide={wide}>
        <Field label={label} hint={hint} note={was(name)}>
          <input
            className="field__control"
            inputMode={numeric ? 'numeric' : undefined}
            autoComplete="off"
            spellCheck={false}
            aria-invalid={Boolean(error)}
            value={value}
            onChange={(event) =>
              change(Object.fromEntries(names.map((item) => [item, event.target.value])))
            }
          />
          {error && <span className="field-error">{error}</span>}
        </Field>
        {settingConflict(names)}
      </EditedSetting>
    )
  }

  const save = () => {
    if (locked || !dirty) return
    setTried(true)
    if (
      conflicts.length > 0 ||
      Object.keys(problems.settings).length > 0 ||
      Object.keys(problems.variables).length > 0
    ) {
      setAdvancedOpen(
        (open) =>
          open ||
          advancedSettings.some(
            (name) =>
              problems.settings[name] ||
              conflicts.some((item) => item.kind === 'setting' && item.name === name),
          ),
      )
      // The fields of a section that opens now exist only after this render.
      requestAnimationFrame(() =>
        form.current
          ?.querySelector<HTMLElement>('[aria-invalid="true"], .setting-conflict button')
          ?.focus(),
      )
      return
    }
    const submitted = draft
    setSent(settings)
    void mutation
      .run(
        (signal) =>
          saveWebServiceConfiguration(
            api.baseUrl,
            service,
            {
              spec: specOf(service, submitted),
              exposure: settings.exposure,
              replicas: Number(settings.instances),
              // Without a profile the service keeps the values that the current one had when it was chosen.
              ...('computeProfileId' in submitted.settings && {
                computeProfileId: settings.computeProfileId,
              }),
            },
            origin.credential(),
            api.tenantId,
            signal,
          ),
        async (accepted) => {
          setTried(false)
          setAcceptedRevision(accepted.resourceRevision)
          await invalidateWebServiceState(origin)
          await onChanged()
          if (origin.isCurrent())
            notifications.publish(`The changes of ${service.name} are saved and roll out now.`)
        },
      )
      .catch((error: unknown) => {
        // Somebody was faster: their version shows which fields need a choice.
        if (isOutdated(error)) void onRefresh()
      })
  }

  const shownProblems = Object.fromEntries(
    Object.entries(problems.variables).filter(
      ([id]) => tried || draft.variables.find((row) => row.id === id)?.name.trim(),
    ),
  )
  const oneCheck = hasOneHealthCheck(saved) && hasOneHealthCheck(settings)
  const checkedPorts = [settings.startupPort, settings.livenessPort, settings.readinessPort]
  const otherPort = checkedPorts.find((port) => port.trim() !== settings.targetPort.trim())
  const { autoscaling, config } = service.spec
  const otherPorts = config.portMappings.slice(1)
  const fromElsewhere = [
    ...Object.keys(config.connectionEnvironmentReferences ?? {}).map(
      (name) => [name, 'from a connection'] as const,
    ),
    ...Object.keys(config.secretEnvironmentReferences ?? {}).map(
      (name) => [name, 'from a secret'] as const,
    ),
  ].sort(([left], [right]) => left.localeCompare(right))
  const variables = Object.entries(config.environmentVariables).sort(([left], [right]) =>
    left.localeCompare(right),
  )
  const authority = service.spec.imageAuthority
  const fromImage = !authority || authority.mode === 'Direct'
  const hasSource =
    !fromImage || builds.configurations.some((item) => item.webServiceId === service.id)
  const failure = isOutdated(mutation.error)
    ? 'Somebody else changed the service, so nothing was saved. Your changes are kept. Look at the page and save again.'
    : mutation.error instanceof Error
      ? mutation.error.message
      : undefined

  const sections = (
    <>
      {fromImage && (
        <SettingsSection title="Source" description="The container image that every instance runs.">
          {text('Registry', ['imageServer'])}
          {text('Image', ['imageName'])}
          {text('Tag', ['imageTag'])}
        </SettingsSection>
      )}
      <SettingsSection title="Size" description="Each instance gets the resources of the profile.">
        {autoscaling ? (
          <ReadOnlySetting label="Instances">
            {autoscaling.minReplicas} to {autoscaling.maxReplicas}. Autoscaling sets the number, so
            it cannot change here.
          </ReadOnlySetting>
        ) : (
          text('Instances', ['instances'], { numeric: true })
        )}
        {canConfigure ? (
          <EditedSetting changed={'computeProfileId' in draft.settings} wide>
            <Field
              label="Compute profile"
              note={was('computeProfileId')}
              hint={
                'computeProfileId' in draft.settings
                  ? undefined
                  : 'The service keeps the values that the profile had when it was chosen.'
              }
            >
              <select
                className="field__control"
                aria-invalid={Boolean(errorOf(['computeProfileId']))}
                value={settings.computeProfileId}
                onChange={(event) => change({ computeProfileId: event.target.value })}
              >
                <option value={saved.computeProfileId}>
                  {compute ? sizeOf(compute.displayName, compute.requests) : 'None'}
                </option>
                {profiles.items
                  .filter((profile) => profile.id !== saved.computeProfileId)
                  .map((profile) => (
                    <option key={profile.id} value={profile.id}>
                      {sizeOf(profile.displayName, profile.resources.requests)}
                    </option>
                  ))}
              </select>
              {errorOf(['computeProfileId']) && (
                <span className="field-error">{errorOf(['computeProfileId'])}</span>
              )}
            </Field>
            {settingConflict(['computeProfileId'])}
            {profiles.status === 'error' && (
              <Notice tone="error">
                The other profiles could not be loaded.{' '}
                <Button onClick={profiles.retry}>Try again</Button>
              </Notice>
            )}
          </EditedSetting>
        ) : (
          <ReadOnlySetting label="Compute profile">
            {compute ? sizeOf(compute.displayName, compute.requests) : 'None'}
          </ReadOnlySetting>
        )}
      </SettingsSection>
      <SettingsSection
        title="Network"
        description="Where the application listens and who can open it."
      >
        {text('Application port', ['targetPort'], { numeric: true })}
        {canConfigure ? (
          <>
            <EditedSetting changed={'exposure' in draft.settings} wide>
              <Field label="Who can open it" note={was('exposure')}>
                <select
                  className="field__control"
                  aria-invalid={Boolean(errorOf(['exposure']))}
                  value={settings.exposure}
                  onChange={(event) =>
                    change({ exposure: event.target.value as Settings['exposure'] })
                  }
                >
                  <option value="Private">Only connected resources</option>
                  <option value="Public">Everyone on the internet</option>
                </select>
                {errorOf(['exposure']) && (
                  <span className="field-error">{errorOf(['exposure'])}</span>
                )}
              </Field>
              {settingConflict(['exposure'])}
            </EditedSetting>
            <div className="settings-section__wide">
              <EditedSetting changed={'internetAccess' in draft.settings}>
                <label className="settings-check">
                  <input
                    type="checkbox"
                    checked={settings.internetAccess}
                    onChange={(event) => change({ internetAccess: event.target.checked })}
                  />
                  The application may call addresses on the internet
                </label>
                {settingConflict(['internetAccess'])}
              </EditedSetting>
            </div>
          </>
        ) : (
          <>
            <ReadOnlySetting label="Who can open it">
              {saved.exposure === 'Public'
                ? 'Everyone on the internet'
                : 'Only connected resources'}
            </ReadOnlySetting>
            <ReadOnlySetting label="Calls to the internet">
              {saved.internetAccess ? 'Allowed' : 'Not allowed'}
            </ReadOnlySetting>
          </>
        )}
      </SettingsSection>
      <SettingsSection
        title="Variables"
        description="The application reads them when an instance starts."
      >
        <div className="settings-section__wide">
          {canConfigure ? (
            <VariableFields
              service={service}
              draft={draft}
              problems={shownProblems}
              conflicts={variableConflicts}
              onChange={setDraft}
            />
          ) : variables.length > 0 ? (
            <dl className="variable-values">
              {variables.map(([name, value]) => (
                <div key={name}>
                  <dt>{name}</dt>
                  <dd>{value}</dd>
                </div>
              ))}
            </dl>
          ) : (
            <p>This service has no variables of its own.</p>
          )}
          {fromElsewhere.length > 0 && (
            <div className="variables-elsewhere">
              <p>
                Set on{' '}
                <a href={navigation.href('web-services', service.id, 'connections')}>Connections</a>
                :
              </p>
              <ul>
                {fromElsewhere.map(([name, origin]) => (
                  <li key={name}>
                    <code>{name}</code> {origin}
                  </li>
                ))}
              </ul>
            </div>
          )}
        </div>
      </SettingsSection>
      <details
        className="settings__advanced"
        open={advancedOpen}
        onToggle={(event) => setAdvancedOpen(event.currentTarget.open)}
      >
        <summary>
          <h2>Advanced: health check, ports</h2>
        </summary>
        <SettingsSection
          title="Health check"
          description="An instance gets traffic while this path answers. An instance that stops answering is restarted."
        >
          {oneCheck
            ? [text('Path', allPaths, { wide: true }), text('Port', allPorts, { numeric: true })]
            : healthChecks.map(([name, path, port]) => [
                text(`${name} path`, path, { wide: true }),
                text(`${name} port`, port, { numeric: true }),
              ])}
          {otherPort !== undefined && settings.targetPort && (
            <div className="settings-section__wide">
              <Notice tone="warning">
                The health check uses port {otherPort || 'none'}, and visitors reach port{' '}
                {settings.targetPort}. The application has to listen on both.
              </Notice>
            </div>
          )}
        </SettingsSection>
        <SettingsSection
          title="Ports"
          description="Other resources reach the service on the service port, which leads to the application port."
        >
          {text('Service port', ['servicePort'], { numeric: true })}
          {text('Port name', ['portName'])}
          {otherPorts.length > 0 && (
            <div className="settings-section__wide">
              <p>
                This service has more ports. They stay as they are, and only the API changes them.
              </p>
              <ul>
                {otherPorts.map((port) => (
                  <li key={`${port.protocol}${port.servicePort}`}>
                    {port.name || 'Without a name'}: {port.protocol} {port.servicePort} to{' '}
                    {port.targetPort}
                  </li>
                ))}
              </ul>
            </div>
          )}
        </SettingsSection>
      </details>
    </>
  )

  return (
    <div className="web-service-configuration" ref={form}>
      {/* The notice above the sections already says that Git manages the service. */}
      {!canConfigure && !service.gitOps && (
        <p>
          {service.lifecycle === 'AwaitingFirstArtifact' || service.lifecycle === 'Prepared'
            ? 'These settings can change after the first build.'
            : 'Your access does not allow changing these settings.'}
        </p>
      )}
      {acceptedRevision !== null && (
        <Notice>The changes are saved. This page is loading the new version.</Notice>
      )}
      <div className="panel settings">
        {hasSource && (
          <WebServiceSource
            service={service}
            manager={builds}
            canWrite={canBuild}
            onDirtyChange={setSourceDirty}
          />
        )}
        {canConfigure ? (
          <form
            id={formId}
            className="settings__form"
            noValidate
            onSubmit={(event) => {
              event.preventDefault()
              save()
            }}
          >
            <fieldset className="settings__fields" disabled={locked}>
              {sections}
            </fieldset>
          </form>
        ) : (
          <div className="settings__form">{sections}</div>
        )}
      </div>
      <section className="web-service-configuration__domains" aria-labelledby={domainsId}>
        <h2 id={domainsId}>Domains</h2>
        <p>A hostname saves on its own, with its button below, and not with the settings above.</p>
        <WebServiceDomains
          key={`${origin.identity}:${service.id}`}
          service={service}
          active={active}
          onDirtyChange={setDomainsDirty}
          onChanged={async () => {
            await onChanged()
          }}
        />
      </section>
      {dirty && (
        <SaveBar
          form={formId}
          changes={changes}
          busy={mutation.busy}
          blocked={
            conflicts.length > 0
              ? 'Somebody changed the same settings. Choose a value at each of them.'
              : undefined
          }
          failure={failure}
          saveLabel="Save and roll out"
          onDiscard={() => setDiscarding(true)}
        />
      )}
      {discarding && (
        <ConfirmationDialog
          title="Discard the changes?"
          confirmLabel="Discard changes"
          onCancel={() => setDiscarding(false)}
          onConfirm={() => {
            setDraft(emptyDraft)
            setTried(false)
            mutation.clearError()
            setDiscarding(false)
          }}
        >
          <ul>
            {changes.map((item) => (
              <li key={item}>{item}</li>
            ))}
          </ul>
        </ConfirmationDialog>
      )}
    </div>
  )
}

const isOutdated = (error: unknown) =>
  error instanceof ApiError && error.code === 'web-services.update.concurrent-change'

function ConflictQuestion({
  text,
  server,
  mine,
  onResolve,
}: {
  text: ReactNode
  server: string
  mine: string
  onResolve: (keep: 'mine' | 'server') => void
}) {
  return (
    <div className="setting-conflict" role="alert">
      <p>{text}</p>
      <div className="row-actions">
        <Button onClick={() => onResolve('server')}>{server}</Button>
        <Button onClick={() => onResolve('mine')}>{mine}</Button>
      </div>
    </div>
  )
}
