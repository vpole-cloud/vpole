// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import { ApiError, createDomainZone } from '../../api'
import { hasHealthyCurrentQueryData } from '../../data/hasHealthyCurrentQueryData'
import { useCluster } from '../../data/useCluster'
import { useScopedMutation } from '../../hooks/useScopedMutation'
import { useAppServices } from '../../shell/AppContext'
import { useUnsavedChanges } from '../../shell/useUnsavedChanges'
import { ClusterPauseNotice } from '../../ui/ClusterPauseNotice'
import { Button, Field, Notice, RequiredFieldsNote } from '../../ui/components'
import { Disclosure } from '../../ui/Disclosure'
import { CreatePage } from '../../ui/ResourcePage'
import { technicalNameRule } from '../web-services/newService'
import { editedZone, labelRule } from './newZone'
import { zoneList } from './pages'
import { domainPermissions } from './permissions'
import { useDomainScope } from './queries'

const labelCodes = ['domains.zone.already-reserved']
const technicalNameCodes = ['domains.zone.name-conflict']

export function NewZonePage() {
  const { navigation } = useAppServices()
  return (
    <CreatePage
      parent={{ label: zoneList, href: navigation.href('domains') }}
      title="Reserve a domain zone"
      description="A name under the domain of the cluster. Only this tenant can give addresses in it."
      permission={domainPermissions.write}
    >
      <NewZoneForm />
    </CreatePage>
  )
}

function NewZoneForm() {
  const { api, tenant, navigation } = useAppServices()
  const origin = useDomainScope()
  const cluster = useCluster()
  const [label, setLabel] = useState('')
  const [technicalName, setTechnicalName] = useState<string | null>(null)
  const [tried, setTried] = useState(false)
  const [submitted, setSubmitted] = useState(false)
  const [moreOpen, setMoreOpen] = useState(false)
  const mutation = useScopedMutation(`${origin.writeIdentity}:create-zone`)
  useUnsavedChanges(!submitted && Boolean(label || technicalName), 'Reserve a domain zone')

  const zone = editedZone({ label, technicalName })
  const settings = hasHealthyCurrentQueryData(cluster) ? cluster.resource : null
  const noPublicAccess = !cluster.paused && settings?.publicAccess === false
  const base = noPublicAccess ? null : settings?.publicBaseDomain
  const domain = zone.label && !zone.labelProblem && base ? `${zone.label}.${base}` : null
  const refusal = (codes: readonly string[]) =>
    mutation.error instanceof ApiError &&
    codes.includes(mutation.error.code) &&
    mutation.error.message
  const labelError = ((tried || label) && zone.labelProblem) || refusal(labelCodes)
  // A label such as "2026" gives no technical name, so the user has to choose one.
  const needsName = !zone.validTechnicalName && (technicalName !== null || !zone.labelProblem)
  const nameError =
    (needsName &&
      `${technicalName === null ? 'vPole cannot make one from this name, so choose it. ' : ''}${technicalNameRule}`) ||
    refusal(technicalNameCodes)
  const [neededName, setNeededName] = useState(false)
  if (Boolean(nameError) !== neededName) {
    setNeededName(Boolean(nameError))
    if (nameError) setMoreOpen(true)
  }
  const blocked = cluster.paused || noPublicAccess
  const change = (set: () => void) => {
    mutation.clearError()
    set()
  }

  return (
    <form
      className="create-layout"
      noValidate
      onSubmit={(event) => {
        event.preventDefault()
        if (mutation.busy || blocked || !tenant.can(domainPermissions.write)) return
        setTried(true)
        if (zone.labelProblem || !zone.validTechnicalName) {
          const form = event.currentTarget
          requestAnimationFrame(() =>
            form.querySelector<HTMLElement>('[aria-invalid="true"]')?.focus(),
          )
          return
        }
        void mutation
          .run(
            async (signal) => {
              const created = await createDomainZone(
                api.baseUrl,
                { label: zone.label, technicalName: zone.technicalName },
                origin.credential(),
                api.tenantId,
                signal,
              )
              await Promise.all(
                [['domains'], ['audit-records']].map((key) =>
                  origin.session.client.invalidateQueries({
                    queryKey: origin.key(key),
                    refetchType: 'active',
                  }),
                ),
              )
              return created
            },
            ({ id }) => {
              if (!origin.isCurrent()) return
              setSubmitted(true)
              navigation.goTo('domains', id, { replace: true })
            },
          )
          .catch(() => {})
      }}
    >
      <ClusterPauseNotice cluster={cluster} onCheck={() => void cluster.refresh()} />
      <fieldset className="create-layout__fields" disabled={mutation.busy || blocked}>
        <section className="panel" aria-label="Domain zone">
          <h2 className="panel__title">Domain zone</h2>
          <RequiredFieldsNote />
          <Field
            label="Name"
            hint={`For example shop. ${labelRule}`}
            suffix={base ? `.${base}` : undefined}
            required
          >
            <input
              className="field__control"
              autoComplete="off"
              autoCapitalize="none"
              spellCheck={false}
              maxLength={63}
              aria-invalid={Boolean(labelError)}
              value={label}
              onChange={(event) => change(() => setLabel(event.target.value))}
            />
            {labelError && <span className="field-error">{labelError}</span>}
          </Field>
        </section>
        <Disclosure
          title="More settings"
          closed={
            zone.technicalName
              ? `Technical name ${zone.technicalName}.`
              : 'The technical name is made of the name.'
          }
          open={moreOpen}
          onToggle={setMoreOpen}
        >
          <Field
            label="Technical name"
            hint="Git declarations use it. It cannot change later."
            required
          >
            <input
              className="field__control"
              autoComplete="off"
              autoCapitalize="none"
              spellCheck={false}
              maxLength={63}
              aria-invalid={Boolean(nameError)}
              value={zone.technicalName}
              onChange={(event) => change(() => setTechnicalName(event.target.value))}
            />
            {nameError && <span className="field-error">{nameError}</span>}
          </Field>
        </Disclosure>
      </fieldset>
      <section className="panel create-layout__summary" aria-label="What will be reserved">
        <h2 className="panel__title">What will be reserved</h2>
        <dl className="create-summary">
          <div>
            <dt>Domain</dt>
            <dd>{domain ?? 'No name yet'}</dd>
          </div>
          <div>
            <dt>Addresses it allows</dt>
            <dd>
              {domain ? (
                <>
                  {domain}, api.{domain} and any other name before it
                </>
              ) : (
                'The domain itself and any name before it'
              )}
            </dd>
          </div>
        </dl>
        <p className="field__hint">
          The domain cannot change later. Give an address to a web service in its section
          Configuration.
        </p>
        {noPublicAccess && (
          <Notice>
            The cluster has no public access, so no zone can be reserved. Ask a platform
            administrator to configure it.
          </Notice>
        )}
        {cluster.error && (
          <Notice tone="error">
            {cluster.error} <Button onClick={() => void cluster.refresh()}>Try again</Button>
          </Notice>
        )}
        {mutation.error instanceof Error && !refusal([...labelCodes, ...technicalNameCodes]) && (
          <Notice tone="error">{mutation.error.message}</Notice>
        )}
        <div className="create-layout__actions">
          <Button variant="primary" type="submit" disabled={mutation.busy || blocked}>
            {mutation.busy ? 'Reserving…' : 'Reserve zone'}
          </Button>
          <a className="button" href={navigation.href('domains')}>
            Cancel
          </a>
        </div>
      </section>
    </form>
  )
}
