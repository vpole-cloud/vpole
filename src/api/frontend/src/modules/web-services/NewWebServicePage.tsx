// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useRef, useState } from 'react'
import { validationMessage } from '../../api'
import { useResourceChoices } from '../../data/useResourceChoices'
import { fieldRefusal } from '../../data/fieldRefusal'
import { quotaRefusal } from '../../data/quotaRefusal'
import type { Requirement } from '../../data/requirements'
import { useAppServices } from '../../shell/AppContext'
import { accessDenied, inAnyGroup } from '../../shell/permissions'
import { useUnsavedChanges } from '../../shell/useUnsavedChanges'
import { ChoiceCards, type Choice } from '../../ui/ChoiceCards'
import { ClusterPauseNotice } from '../../ui/ClusterPauseNotice'
import { Button, Field, Notice, RequiredFieldsNote } from '../../ui/components'
import { Disclosure } from '../../ui/Disclosure'
import { GroupOptions } from '../../ui/GroupOptions'
import {
  MissingRequirements,
  RequirementNote,
  RequirementPlaceholder,
  type RequirementName,
} from '../../ui/Requirement'
import { CreatePage } from '../../ui/ResourcePage'
import { addressesView } from '../cluster/pages'
import { gitProviderPermissions } from '../platform/permissions'
import { CodeFields } from './CodeFields'
import {
  changeSettings,
  editedSettings,
  emptyDraft,
  healthCheckText,
  probeNames,
  specOf,
  type SettingName,
  type Settings,
} from './configurationDraft'
import {
  blankService,
  creationProblems,
  isTechnicalName,
  longestServiceName,
  technicalNameOf,
  technicalNameRule,
  type CreationMode,
} from './newService'
import { webServicesTitle, webServiceType } from './pages'
import { sourceBuildPermissions, webServicePermissions } from './permissions'
import { settingRefusal } from './settingErrors'
import { useCode } from './useCode'
import { useWebServiceCreation } from './useWebServiceCreation'
import { VariableFields } from './VariableFields'
import { HealthCheckFields, type CheckFields } from './HealthCheckFields'
import { serviceWork } from './serviceWork'
import { StartFields } from './StartFields'
import './webServices.css'

const modes: Choice<CreationMode>[] = [
  {
    value: 'image',
    title: 'Container image',
    description: 'Runs an image that is already in a registry.',
  },
  {
    value: 'git',
    title: 'Git repository',
    description: 'vPole builds the image from your code and runs it.',
  },
]
/** The settings under "More settings". */
const moreSettings: SettingName[] = [
  'instances',
  'computeProfileId',
  'internetAccess',
  'command',
  'args',
  'userId',
  ...probeNames.flatMap((probe) =>
    (['Kind', 'Path', 'Port', 'Command'] as const).map((part) => `${probe}${part}` as const),
  ),
  'servicePort',
  'portName',
]
const optionalSettings: SettingName[] = ['portName', 'command', 'args', 'userId']
const nameRule = `Use up to ${longestServiceName} lowercase letters, digits and hyphens. Start with a letter and end with a letter or a digit.`

export function NewWebServicePage() {
  const { navigation } = useAppServices()
  return (
    <CreatePage
      parent={{ label: webServicesTitle, href: navigation.href('web-services') }}
      title="New web service"
      description="An application that answers requests or works in the background."
      permission={webServicePermissions.write}
    >
      <NewWebServiceForm />
    </CreatePage>
  )
}

function NewWebServiceForm() {
  const { api, auth, navigation, notifications, tenant } = useAppServices()
  const [chosenMode, setMode] = useState<CreationMode>('image')
  // A build needs its own permission, and the repositories belong to the whole tenant.
  const offersGit =
    tenant.can(sourceBuildPermissions.write, inAnyGroup) &&
    !accessDenied(tenant, gitProviderPermissions.read)
  const mode = offersGit ? chosenMode : 'image'
  const [groupId, setGroupId] = useState('')
  const [isolationScopeId, setIsolationScopeId] = useState('')
  const [draft, setDraft] = useState(emptyDraft)
  const service = blankService(mode)
  const settings = editedSettings(service, draft)
  const choices = useResourceChoices(api, webServiceType, webServicePermissions.write, {
    groupId,
    isolationScopeId,
    computeProfileId: settings.computeProfileId,
    withoutStorage: true,
  })
  const {
    requirements,
    groups,
    scopes,
    cluster,
    compute,
    group,
    isolation,
    computeProfile,
    names,
  } = choices
  const mayBuild = tenant.can(sourceBuildPermissions.write, { resourceGroupId: group })
  const code = useCode({ canUse: offersGit, active: mode === 'git' })
  const [ownName, setOwnName] = useState<string | null>(null)
  // The repository suggests the name until the reader gives one.
  const name =
    ownName ??
    (mode === 'git' && code.repository
      ? technicalNameOf(code.repository.fullName.split('/').at(-1)!, longestServiceName)
      : '')
  const [ownBuildName, setOwnBuildName] = useState<string | null>(null)
  const buildName = ownBuildName ?? name.trim()
  const [tried, setTried] = useState(false)
  /** What the last attempt sent: its refusal is about these values and not about later ones. */
  const [sent, setSent] = useState<Settings | null>(null)
  /** The repository that the last attempt had to connect. */
  const [connecting, setConnecting] = useState('')
  const [moreOpen, setMoreOpen] = useState(false)
  const form = useRef<HTMLFormElement>(null)

  const creation = useWebServiceCreation((id, created) => {
    navigation.openResource(
      {
        resourceTypeId: webServiceType,
        resourceId: id,
        section: created === 'git' ? 'deployments' : undefined,
      },
      { replace: true },
    )
    // Opening a page clears the last message.
    notifications.publish(
      created === 'git'
        ? `${name.trim()} is created, and its first build was started.`
        : `${name.trim()} is created and starts now.`,
    )
  })
  const createdId = creation.accepted.serviceId
  // A creation that stopped halfway shows what exists until it ends, also while it goes on.
  const [halfway, setHalfway] = useState(false)
  if (creation.stopped && !halfway) setHalfway(true)
  const dirty = Boolean(
    ownName ||
    groupId ||
    isolationScopeId ||
    ownBuildName ||
    code.dirty ||
    draft.variables.length ||
    Object.keys(draft.settings).length,
  )
  useUnsavedChanges(dirty && !createdId && creation.state.kind !== 'completed', 'New web service')

  const error = creation.error
  const problems = creationProblems(mode, draft)
  const publicBaseDomain = cluster.resource?.publicBaseDomain
  const noPublicAccess =
    settings.exposure === 'Public' && !cluster.paused && cluster.resource?.publicAccess === false
  const nameProblem = !name.trim()
    ? 'Give the service a name.'
    : isTechnicalName(name.trim(), longestServiceName)
      ? ''
      : nameRule
  const connects = mode === 'git' && code.repository !== null && !code.connected
  const buildNameProblem =
    mode === 'git' && name.trim() && !isTechnicalName(buildName) ? technicalNameRule : ''
  const repositoryNameProblem =
    connects && !isTechnicalName(code.technicalName) ? technicalNameRule : ''
  const codeReady =
    mode === 'image' ||
    (mayBuild && code.repository !== null && !code.manager.busy && Boolean(code.dockerfile.trim()))
  const change = (next: Partial<Settings>) =>
    setDraft((current) => changeSettings(service, current, next))

  const errorOf = (names: SettingName[]) =>
    (tried ? names.map((item) => problems.settings[item]).find(Boolean) : undefined) ||
    settingRefusal(error, names, sent, settings)
  const text = (
    label: string,
    names: SettingName[],
    {
      hint,
      placeholder,
      numeric,
      lines,
    }: { hint?: string; placeholder?: string; numeric?: boolean; lines?: boolean } = {},
  ) => {
    const problem = errorOf(names)
    const control = {
      className: 'field__control',
      autoComplete: 'off',
      spellCheck: false,
      placeholder,
      'aria-invalid': Boolean(problem),
      value: String(settings[names[0]]),
      onChange: (event: { target: { value: string } }) =>
        change(Object.fromEntries(names.map((item) => [item, event.target.value]))),
    }
    return (
      <Field label={label} hint={hint} required={!optionalSettings.includes(names[0])}>
        {lines ? (
          <textarea rows={3} {...control} />
        ) : (
          <input inputMode={numeric ? 'numeric' : undefined} {...control} />
        )}
        {problem && <span className="field-error">{problem}</span>}
      </Field>
    )
  }
  const select: CheckFields['select'] = (label, names, options, { hint } = {}) => (
    <Field label={label} hint={hint}>
      <select
        className="field__control"
        aria-invalid={Boolean(errorOf(names))}
        value={String(settings[names[0]])}
        onChange={(event) =>
          change(Object.fromEntries(names.map((item) => [item, event.target.value])))
        }
      >
        {options.map(([value, title]) => (
          <option key={value} value={value}>
            {title}
          </option>
        ))}
      </select>
      {errorOf(names) && <span className="field-error">{errorOf(names)}</span>}
    </Field>
  )
  const note = (field: RequirementName, chosen: string) =>
    requirements[field].kind === 'ready' && !chosen ? (
      <span className="field-missing">There is no default. Select one.</span>
    ) : (
      <RequirementNote
        name={field}
        state={requirements[field]}
        resource="web services"
        groupsWithoutPermission={choices.groupsWithoutPermission}
      />
    )
  const required: [label: string, state: Requirement][] = [
    ['Resource group', requirements.group],
    ['Isolation scope', requirements.isolation],
    ['Compute profile', requirements.compute],
  ]
  // "More settings" opens when something in it needs the reader.
  const undecided = ({ kind }: Requirement, chosen: string) =>
    ['missing', 'failed', 'gone'].includes(kind) || (kind === 'ready' && !chosen)
  const needsMore =
    undecided(requirements.isolation, isolation) || undecided(requirements.compute, computeProfile)
  const [neededMore, setNeededMore] = useState(false)
  if (needsMore !== neededMore) {
    setNeededMore(needsMore)
    if (needsMore) setMoreOpen(true)
  }
  const [shownError, setShownError] = useState<unknown>(null)
  if (error !== shownError) {
    setShownError(error)
    if (
      moreSettings.some((item) => settingRefusal(error, [item], sent, settings)) ||
      fieldRefusal(error, 'placement.isolationScope') ||
      validationMessage(error, 'spec.config') ||
      validationMessage(error, 'spec.probes')
    )
      setMoreOpen(true)
  }

  const submit = () => {
    if (creation.busy || creation.locked || cluster.paused) return
    setTried(true)
    const wrongInMore =
      moreSettings.some((item) => problems.settings[item]) ||
      Object.keys(problems.variables).length > 0 ||
      Boolean(buildNameProblem || repositoryNameProblem)
    if (
      wrongInMore ||
      nameProblem ||
      Object.keys(problems.settings).length > 0 ||
      !codeReady ||
      !choices.allowed ||
      noPublicAccess
    ) {
      if (wrongInMore || needsMore) setMoreOpen(true)
      // The fields of a section that opens now exist only after this render.
      requestAnimationFrame(() =>
        form.current?.querySelector<HTMLElement>('[aria-invalid="true"]')?.focus(),
      )
      return
    }
    setSent(settings)
    setConnecting(connects ? code.repository!.fullName : '')
    void creation
      .submit(
        {
          name: name.trim(),
          resourceGroup: names.resourceGroup,
          placement: {
            isolationScope: names.isolationScope,
            computeProfile: names.computeProfile,
          },
          replicas: Number(settings.instances),
          exposure: settings.exposure,
          spec: specOf(service, draft),
        },
        group,
        mode,
        mode === 'git'
          ? {
              repository: code.repository!,
              technicalName: buildName,
              dockerfile: code.dockerfile,
            }
          : undefined,
      )
      .catch(() => {})
  }

  // The reason stands beside the button too: its field can be far away, most of all on a phone.
  const failure = quotaRefusal(error, ['WorkloadInstances', 'CpuMillis', 'MemoryMi'])
    ? errorOf(['instances']) || errorOf(['computeProfileId'])
    : error instanceof Error
      ? error.message
      : ''
  const connectedNow = connecting &&
    (creation.accepted.sourceRepositoryId || code.connected) &&
    (error || halfway) && (
      <Notice>{connecting} is connected to the tenant now and stays connected.</Notice>
    )
  if (halfway)
    return (
      <section className="panel create-more" aria-label="Creation">
        <h2 className="panel__title">
          {createdId ? `${creation.name} is created` : `Is ${creation.name} created?`}
        </h2>
        <p>
          {createdId
            ? 'It does not run yet: vPole still has to connect the service with its code and start the first build.'
            : 'vPole did not get the answer to its request, so the service may exist or not. The request is not repeated.'}
        </p>
        {creation.busy && (
          <p role="status">
            {createdId ? 'Starting the first build…' : 'Looking for the service…'}
          </p>
        )}
        {failure && <Notice tone="error">{failure}</Notice>}
        {connectedNow}
        {!creation.permitted && (
          <Notice tone="warning">
            Your access changed and does not allow the rest of the creation.
          </Notice>
        )}
        <div className="row-actions">
          {creation.permitted && (
            <Button
              variant="primary"
              disabled={creation.busy}
              onClick={() => void creation.retry().catch(() => {})}
            >
              {createdId ? 'Try again' : 'Look for the service'}
            </Button>
          )}
          <a
            className="button"
            href={
              createdId
                ? navigation.href('web-services', createdId, 'configuration')
                : navigation.href('web-services')
            }
          >
            {createdId ? 'Open the service' : 'Open the list'}
          </a>
        </div>
      </section>
    )

  const profile = compute.resource?.find((item) => item.id === computeProfile)
  const rereadable =
    Boolean(error) || required.some(([, { kind }]) => kind === 'failed' || kind === 'missing')
  const groupName = groups.items.find((item) => item.id === group)?.name
  const shownVariableProblems = tried
    ? problems.variables
    : Object.fromEntries(
        Object.entries(problems.variables).filter(([id]) =>
          draft.variables.find((row) => row.id === id)?.name.trim(),
        ),
      )
  const defaults = `${[
    `${settings.instances} ${settings.instances === '1' ? 'instance' : 'instances'}`,
    profile && `${profile.displayName} profile`,
    healthCheckText(settings),
    settings.internetAccess
      ? 'the application may call the internet'
      : 'no internet access for the application',
  ]
    .filter(Boolean)
    .join(', ')}.`
  return (
    <form
      ref={form}
      className="create-layout"
      noValidate
      onSubmit={(event) => {
        event.preventDefault()
        submit()
      }}
    >
      <ClusterPauseNotice cluster={cluster} onCheck={choices.refresh} />
      <fieldset
        className="create-layout__fields"
        disabled={creation.busy || creation.locked || cluster.paused}
      >
        <section className="panel" aria-label="Code">
          <h2 className="panel__title">Code</h2>
          <RequiredFieldsNote />
          {offersGit && (
            <ChoiceCards
              label="Where the code comes from"
              value={mode}
              choices={modes}
              onChange={setMode}
            />
          )}
          {mode === 'image' ? (
            <div className="field-pair">
              {text('Registry', ['imageServer'], { placeholder: 'docker.io' })}
              {text('Image', ['imageName'], { placeholder: 'nginxinc/nginx-unprivileged' })}
              {text('Tag', ['imageTag'])}
            </div>
          ) : (
            <CodeFields code={code} tried={tried} />
          )}
        </section>
        <section className="panel" aria-label="Service">
          <h2 className="panel__title">Service</h2>
          <div className="field-pair">
            <Field label="Name" required hint="It cannot change later.">
              <input
                className="field__control"
                autoComplete="off"
                spellCheck={false}
                value={name}
                aria-invalid={Boolean((tried && nameProblem) || validationMessage(error, 'name'))}
                onChange={(event) => setOwnName(event.target.value)}
              />
              {((tried && nameProblem) || validationMessage(error, 'name')) && (
                <span className="field-error">
                  {(tried && nameProblem) || validationMessage(error, 'name')}
                </span>
              )}
            </Field>
            <Field label="Resource group" required note={note('group', group)}>
              <select
                className="field__control"
                value={group}
                aria-invalid={
                  (mode === 'git' && Boolean(group) && !mayBuild) ||
                  (tried && undecided(requirements.group, group))
                }
                onChange={(event) => {
                  setGroupId(event.target.value)
                  setIsolationScopeId('')
                }}
              >
                <GroupOptions groups={groups.items} selected={group} state={requirements.group} />
              </select>
              {mode === 'git' && group && !mayBuild && (
                <span className="field-error">
                  Your access does not allow builds in this group. Select another one.
                </span>
              )}
              {validationMessage(error, 'resourceGroup') && (
                <span className="field-error">{validationMessage(error, 'resourceGroup')}</span>
              )}
            </Field>
          </div>
          <ChoiceCards
            label="What the application does"
            value={settings.listens ? 'requests' : 'background'}
            choices={serviceWork}
            onChange={(work) => change({ listens: work === 'requests' })}
          />
          {settings.listens && (
            <div className="field-pair">
              {text('Application port', ['targetPort'], {
                numeric: true,
                hint: 'The port that the application listens on.',
              })}
              <Field label="Who can open it" required>
                <select
                  className="field__control"
                  value={settings.exposure}
                  aria-invalid={noPublicAccess || Boolean(errorOf(['exposure']))}
                  onChange={(event) =>
                    change({ exposure: event.target.value as Settings['exposure'] })
                  }
                >
                  <option value="Private">Only connected resources</option>
                  <option value="Public">Everyone on the internet</option>
                </select>
                {noPublicAccess && (
                  <span className="field-error">
                    The cluster has no public access.{' '}
                    {auth.isPlatformAdmin ? (
                      <a href={navigation.href(addressesView)}>Set up public addresses</a>
                    ) : (
                      'A platform administrator can configure it.'
                    )}
                  </span>
                )}
                {errorOf(['exposure']) && (
                  <span className="field-error">{errorOf(['exposure'])}</span>
                )}
              </Field>
            </div>
          )}
        </section>
        <Disclosure title="More settings" closed={defaults} open={moreOpen} onToggle={setMoreOpen}>
          <div className="create-more">
            <div className="field-pair">
              {text('Instances', ['instances'], { numeric: true })}
              <Field label="Compute profile" required note={note('compute', computeProfile)}>
                <select
                  className="field__control"
                  value={computeProfile}
                  aria-invalid={
                    Boolean(errorOf(['computeProfileId'])) ||
                    (tried && undecided(requirements.compute, computeProfile))
                  }
                  onChange={(event) => change({ computeProfileId: event.target.value })}
                >
                  <RequirementPlaceholder state={requirements.compute} choose="Select a profile" />
                  {compute.resource?.map((item) => (
                    <option key={item.id} value={item.id}>
                      {item.displayName}
                      {item.isDefault ? ' (default)' : ''}: {item.resources.requests.cpuMillis}{' '}
                      mCPU, {item.resources.requests.memoryMi} MiB
                    </option>
                  ))}
                </select>
                {errorOf(['computeProfileId']) && (
                  <span className="field-error">{errorOf(['computeProfileId'])}</span>
                )}
              </Field>
              <Field
                label="Isolation scope"
                required
                note={note('isolation', isolation)}
                hint="Resources in the same scope share a runtime boundary. It cannot change later."
              >
                <select
                  className="field__control"
                  value={isolation}
                  aria-invalid={tried && undecided(requirements.isolation, isolation)}
                  onChange={(event) => setIsolationScopeId(event.target.value)}
                >
                  {!scopes.items.some((item) => item.id === isolation) && (
                    <RequirementPlaceholder
                      state={requirements.isolation}
                      choose="Select a scope"
                      waiting="Select a group first"
                    />
                  )}
                  {scopes.items.map((item) => (
                    <option key={item.id} value={item.id}>
                      {item.name}
                      {item.isDefault ? ' (default)' : ''}
                    </option>
                  ))}
                </select>
                {fieldRefusal(error, 'placement.isolationScope') && (
                  <span className="field-error">
                    {fieldRefusal(error, 'placement.isolationScope')}
                  </span>
                )}
              </Field>
            </div>
            <label className="settings-check">
              <input
                type="checkbox"
                checked={settings.internetAccess}
                onChange={(event) => change({ internetAccess: event.target.checked })}
              />
              The application may call addresses on the internet
            </label>
            <h3>Start</h3>
            <StartFields spec={service.spec} settings={settings} canEdit fields={{ text }} />
            <h3>Health check</h3>
            <p className="field__hint">
              An instance is ready while its check succeeds. An instance whose check keeps failing
              is restarted.
            </p>
            <HealthCheckFields
              spec={service.spec}
              settings={settings}
              canEdit
              onChange={change}
              fields={{ text, select }}
            />
            {settings.listens && (
              <>
                <h3>Ports</h3>
                <div className="field-pair">
                  {text('Service port', ['servicePort'], {
                    numeric: true,
                    hint: 'Other resources reach the service on this port.',
                  })}
                  {text('Port name', ['portName'])}
                </div>
              </>
            )}
            <h3>Variables</h3>
            <VariableFields
              service={service}
              draft={draft}
              problems={shownVariableProblems}
              conflicts={{}}
              onChange={setDraft}
            />
            {(validationMessage(error, 'spec.config.environmentVariables') ||
              validationMessage(error, 'spec.probes')) && (
              <p className="field-error">
                {validationMessage(error, 'spec.config.environmentVariables') ||
                  validationMessage(error, 'spec.probes')}
              </p>
            )}
            {mode === 'git' && (
              <>
                <h3>Names in vPole</h3>
                <div className="field-pair">
                  {connects && (
                    <Field label="Repository technical name" required>
                      <input
                        className="field__control"
                        autoComplete="off"
                        spellCheck={false}
                        value={code.technicalName}
                        aria-invalid={Boolean(repositoryNameProblem)}
                        onChange={(event) => code.setTechnicalName(event.target.value)}
                      />
                      {repositoryNameProblem && (
                        <span className="field-error">{repositoryNameProblem}</span>
                      )}
                    </Field>
                  )}
                  <Field label="Build configuration technical name" required>
                    <input
                      className="field__control"
                      autoComplete="off"
                      spellCheck={false}
                      value={buildName}
                      aria-invalid={Boolean(buildNameProblem)}
                      onChange={(event) => setOwnBuildName(event.target.value)}
                    />
                    {buildNameProblem && <span className="field-error">{buildNameProblem}</span>}
                  </Field>
                </div>
              </>
            )}
          </div>
        </Disclosure>
      </fieldset>
      <section className="panel create-layout__summary" aria-label="What will be created">
        <h2 className="panel__title">What will be created</h2>
        <dl className="create-summary">
          <div>
            <dt>Web service</dt>
            <dd>
              {name.trim() || 'No name yet,'} in {groupName ?? 'no group yet'}
            </dd>
          </div>
          {mode === 'image' ? (
            <div>
              <dt>Image</dt>
              <dd>
                {settings.imageServer.trim() && settings.imageName.trim()
                  ? `${settings.imageServer.trim()}/${settings.imageName.trim()}:${settings.imageTag.trim()}`
                  : 'No image yet'}
              </dd>
            </div>
          ) : (
            <>
              <div>
                <dt>Repository</dt>
                <dd>
                  {code.repository
                    ? `${code.repository.fullName}, branch ${code.repository.branch}`
                    : 'No repository yet'}
                </dd>
              </div>
              <div>
                <dt>First build</dt>
                <dd>Starts at once. The service runs after it succeeds.</dd>
              </div>
            </>
          )}
          <div>
            <dt>Address</dt>
            <dd>
              {!settings.listens
                ? 'None, because the service has no ports'
                : settings.exposure === 'Private'
                  ? 'No public address'
                  : publicBaseDomain
                    ? `vPole generates one under ${publicBaseDomain}`
                    : 'vPole generates a public one'}
            </dd>
          </div>
        </dl>
        {failure && <Notice tone="error">{failure}</Notice>}
        {connectedNow}
        <MissingRequirements fields={required} />
        {connects && (
          <p className="field__hint">
            This also connects {code.repository!.fullName} to the tenant.
          </p>
        )}
        <div className="create-layout__actions">
          <Button
            variant="primary"
            type="submit"
            disabled={creation.busy || cluster.paused || choices.blocked}
          >
            {creation.busy ? 'Creating…' : mode === 'git' ? 'Create and build' : 'Create service'}
          </Button>
          {rereadable && <Button onClick={choices.refresh}>Refresh choices</Button>}
          <a className="button" href={navigation.href('web-services')}>
            Cancel
          </a>
        </div>
      </section>
    </form>
  )
}
