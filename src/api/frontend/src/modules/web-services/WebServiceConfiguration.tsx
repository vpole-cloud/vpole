// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useEffect, useId, useRef, useState } from 'react'
import { ApiError } from '../../api'
import { useProviderInvalidation } from '../../data/useProviderInvalidation'
import { useScopedMutation } from '../../hooks/useScopedMutation'
import { useAppServices } from '../../shell/AppContext'
import { accessDenied } from '../../shell/permissions'
import { ChoiceCards } from '../../ui/ChoiceCards'
import { Button, ConfirmationDialog, Field, Notice } from '../../ui/components'
import {
  ConflictQuestion,
  EditedSetting,
  ReadOnlySetting,
  SaveBar,
  SettingsSection,
} from '../../ui/Settings'
import { gitProviderPermissions } from '../platform/permissions'
import { updateWebService } from './api'
import {
  changeSettings,
  conflictsOf,
  describeChanges,
  editedSettings,
  emptyDraft,
  probeNames,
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
import { HealthCheckFields, type CheckFields } from './HealthCheckFields'
import { serviceWork } from './serviceWork'
import { StartFields } from './StartFields'
import { isConnectedPortRefusal, isVariablesRefusal, settingRefusal } from './settingErrors'
import type { PortMapping, WebService } from './types'
import { useSourceBuildsManager } from './useSourceBuilds'
import { useWebServiceEligibility } from './useWebServiceEligibility'
import { VariableFields } from './VariableFields'
import { VariablesRefusal } from './VariablesRefusal'
import { WebServiceDomains } from './WebServiceDomains'
import { WebServiceSource } from './WebServiceSource'

const advancedSettings: SettingName[] = [
  'servicePort',
  'portName',
  'command',
  'args',
  'userId',
  ...probeNames.flatMap((probe) =>
    (['Kind', 'Path', 'Port', 'Command'] as const).map((part) => `${probe}${part}` as const),
  ),
]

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
  const newProfile = 'computeProfileId' in draft.settings
  const wantedProfile = newProfile
    ? profiles.items.find(({ id }) => id === settings.computeProfileId)
    : undefined
  const problems = problemsOf(service, draft)
  // The save names the profile, so one that is no longer offered must be chosen again.
  if (newProfile && !wantedProfile && acceptedRevision === null)
    problems.settings.computeProfileId =
      profiles.status === 'error'
        ? 'Load the profiles again before you save.'
        : 'This profile is not available any more. Select another one.'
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
  const errorOf = (names: readonly SettingName[]) =>
    names.map((name) => problems.settings[name]).find(Boolean) ||
    settingRefusal(mutation.error, names, sent, settings, 'change')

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
    {
      hint,
      numeric,
      wide,
      lines,
    }: { hint?: string; numeric?: boolean; wide?: boolean; lines?: boolean } = {},
  ) => {
    const [name] = names
    const value = String(settings[name])
    if (!canConfigure)
      return (
        <ReadOnlySetting key={label} label={label}>
          {lines && value ? (
            <code className="command-lines">{value}</code>
          ) : (
            value || (/^(command|args|userId)$/.test(name) ? 'From the image' : 'None')
          )}
        </ReadOnlySetting>
      )
    const error = errorOf(names)
    const control = {
      className: 'field__control',
      autoComplete: 'off',
      spellCheck: false,
      'aria-invalid': Boolean(error),
      value,
      onChange: (event: { target: { value: string } }) =>
        change(Object.fromEntries(names.map((item) => [item, event.target.value]))),
    }
    return (
      <EditedSetting key={label} changed={name in draft.settings} wide={wide || lines}>
        <Field
          label={label}
          hint={hint}
          // The lines of a command are too long for a note.
          note={!lines ? was(name) : name in draft.settings && saved[name] ? 'changed' : undefined}
        >
          {lines ? (
            <textarea rows={3} {...control} />
          ) : (
            <input inputMode={numeric ? 'numeric' : undefined} {...control} />
          )}
          {error && <span className="field-error">{error}</span>}
        </Field>
        {settingConflict(names)}
      </EditedSetting>
    )
  }
  const select: CheckFields['select'] = (label, names, options, { hint } = {}) => {
    const [name] = names
    const value = String(settings[name])
    if (!canConfigure)
      return (
        <ReadOnlySetting key={label} label={label}>
          {options.find(([option]) => option === value)?.[1]}
        </ReadOnlySetting>
      )
    const error = errorOf(names)
    return (
      <EditedSetting key={label} changed={name in draft.settings}>
        <Field label={label} hint={hint} note={was(name)}>
          <select
            className="field__control"
            aria-invalid={Boolean(error)}
            value={value}
            onChange={(event) =>
              change(Object.fromEntries(names.map((item) => [item, event.target.value])))
            }
          >
            {options.map(([option, title]) => (
              <option key={option} value={option}>
                {title}
              </option>
            ))}
          </select>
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
        // A new address is not part of this save.
        [
          ...(form.current?.querySelectorAll<HTMLElement>(
            '[aria-invalid="true"], .setting-conflict button',
          ) ?? []),
        ]
          .find((field) => !field.closest('.service-domains'))
          ?.focus(),
      )
      return
    }
    const submitted = draft
    setSent(settings)
    void mutation
      .run(
        (signal) =>
          updateWebService(
            api.baseUrl,
            service,
            {
              spec: specOf(service, submitted),
              exposure: settings.exposure,
              replicas: Number(settings.instances),
              // Without a profile the service keeps the values that the current one had when it was chosen.
              ...('computeProfileId' in submitted.settings && {
                computeProfile: wantedProfile?.technicalName,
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
  const failure = isOutdated(mutation.error) ? (
    'Somebody else changed the service, so nothing was saved. Your changes are kept. Look at the page and save again.'
  ) : isVariablesRefusal(mutation.error) ? (
    <VariablesRefusal service={service} error={mutation.error} />
  ) : isConnectedPortRefusal(mutation.error) ? (
    'Other resources are connected to a port that this change removes or renames, so nothing was saved. Disconnect them first, then save again.'
  ) : mutation.error instanceof Error ? (
    mutation.error.message
  ) : undefined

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
            {autoscaling.minReplicas === autoscaling.maxReplicas
              ? autoscaling.minReplicas
              : `${autoscaling.minReplicas} to ${autoscaling.maxReplicas}`}
            . Autoscaling sets the number, so it cannot change here.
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
        {canConfigure ? (
          <div className="settings-section__wide">
            <EditedSetting changed={'listens' in draft.settings}>
              <ChoiceCards
                label="What the application does"
                value={settings.listens ? 'requests' : 'background'}
                choices={serviceWork}
                onChange={(work) => change({ listens: work === 'requests' })}
              />
              {'listens' in draft.settings && <span className="field__note">{was('listens')}</span>}
              {settingConflict(['listens'])}
              {!settings.listens && errorOf(['listens', 'exposure']) && (
                <span className="field-error">{errorOf(['listens', 'exposure'])}</span>
              )}
            </EditedSetting>
            {!settings.listens && saved.listens && (
              <Notice tone="warning">
                The service loses its ports, and nothing can connect to it any more
                {saved.exposure === 'Public' ? ', also not from the internet' : ''}.
                {otherPorts.length > 0 &&
                  ` This also removes: ${otherPorts.map(portText).join(', ')}.`}
              </Notice>
            )}
          </div>
        ) : (
          <ReadOnlySetting label="What the application does">
            {serviceWork[saved.listens ? 0 : 1].title}
          </ReadOnlySetting>
        )}
        {settings.listens && text('Application port', ['targetPort'], { numeric: true })}
        {canConfigure ? (
          <>
            {settings.listens && (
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
            )}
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
            {saved.listens && (
              <ReadOnlySetting label="Who can open it">
                {saved.exposure === 'Public'
                  ? 'Everyone on the internet'
                  : 'Only connected resources'}
              </ReadOnlySetting>
            )}
            <ReadOnlySetting label="Calls to the internet">
              {saved.internetAccess ? 'Allowed' : 'Not allowed'}
            </ReadOnlySetting>
          </>
        )}
      </SettingsSection>
      <WebServiceDomains
        key={`${origin.identity}:${service.id}`}
        service={service}
        listens={settings.listens}
        active={active}
        onDirtyChange={setDomainsDirty}
        onChanged={onChanged}
      />
      <SettingsSection
        title="Metrics"
        description="Where vPole reads metrics in the Prometheus format. Leave the port empty if there are none."
      >
        {text('Metrics port', ['metricsPort'], { numeric: true })}
        {text('Metrics path', ['metricsPath'], { wide: true })}
        {settings.exposure === 'Public' &&
          settings.metricsPort.trim() !== '' &&
          settings.metricsPort.trim() === settings.targetPort.trim() && (
            <div className="settings-section__wide">
              <Notice tone="warning">
                <strong>Anyone on the internet can read these metrics.</strong> Port{' '}
                {settings.metricsPort} is public. Use another port to keep them private.
              </Notice>
            </div>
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
          <h2>Advanced: start, health check{settings.listens && ', ports'}</h2>
        </summary>
        <SettingsSection
          title="Start"
          description="What an instance runs, and as which user. The image decides about what is empty."
        >
          <StartFields
            spec={service.spec}
            settings={settings}
            canEdit={canConfigure}
            fields={{ text }}
          />
        </SettingsSection>
        <SettingsSection
          title="Health check"
          description="An instance is ready while its check succeeds. An instance whose check keeps failing is restarted."
        >
          <HealthCheckFields
            spec={service.spec}
            settings={settings}
            canEdit={canConfigure}
            onChange={change}
            fields={{ text, select }}
          />
        </SettingsSection>
        {settings.listens && (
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
                    <li key={`${port.protocol}${port.servicePort}`}>{portText(port)}</li>
                  ))}
                </ul>
              </div>
            )}
          </SettingsSection>
        )}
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
        {/* One element for every reader, so an address that somebody types survives the first build. */}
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
      </div>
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

const portText = ({ name, protocol, servicePort, targetPort }: PortMapping) =>
  `${name || 'Without a name'}: ${protocol} ${servicePort} to ${targetPort}`

const isOutdated = (error: unknown) =>
  error instanceof ApiError &&
  (error.status === 412 || error.code === 'web-services.update.concurrent-change')
