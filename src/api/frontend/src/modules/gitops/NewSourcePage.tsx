// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import { gitOpsSourceResourceType } from '../../data/gitOps'
import { useAppServices } from '../../shell/AppContext'
import { useUnsavedChanges } from '../../shell/useUnsavedChanges'
import { Button, Notice, RequiredFieldsNote } from '../../ui/components'
import { CreatePage } from '../../ui/ResourcePage'
import { createSource, safeGitOpsError } from './api'
import './gitops.css'
import { emptyLocation, settingsEqual } from './model'
import { sourceList } from './pages'
import { gitOpsPermissions } from './permissions'
import { RepositoryFields } from './RepositoryFields'
import { SyncFields } from './SyncFields'
import { directoryName, intervalText, pruneWords } from './texts'
import type { SourceInput, SourceSettings } from './types'
import { useGitOpsMutation } from './useGitOpsQuery'

const defaults: SourceSettings = { pollIntervalSeconds: 300, prune: 'Retain' }

export function NewSourcePage() {
  const { navigation } = useAppServices()
  return (
    <CreatePage
      parent={{ label: sourceList, href: navigation.href('gitops') }}
      title="New source"
      description="vPole reads a branch and keeps the resources equal to its files."
      permission={gitOpsPermissions.manage}
    >
      <NewSourceForm />
    </CreatePage>
  )
}

function NewSourceForm() {
  const { navigation } = useAppServices()
  const mutation = useGitOpsMutation('create', true)
  const [location, setLocation] = useState(emptyLocation)
  const [repository, setRepository] = useState('')
  const [settings, setSettings] = useState(defaults)
  // The request with its key. After a lost answer only this one may be sent again.
  const [submitted, setSubmitted] = useState<SourceInput | null>(null)
  const [error, setError] = useState('')
  const [scope, setScope] = useState(mutation.origin.identity)
  if (scope !== mutation.origin.identity) {
    setScope(mutation.origin.identity)
    setLocation(emptyLocation)
    setRepository('')
    setSettings(defaults)
    setSubmitted(null)
    setError('')
  }
  useUnsavedChanges(
    Boolean(
      submitted ||
      location.connectionId ||
      location.manifestDirectory ||
      !settingsEqual(settings, defaults),
    ),
    'New GitOps source',
  )
  const submit = async () => {
    const command = submitted ?? {
      ...location,
      ...settings,
      idempotencyKey: crypto.randomUUID(),
    }
    const first = submitted === null
    setSubmitted(command)
    setError('')
    try {
      await mutation.run(
        (api, signal) => createSource(api, command, signal),
        (source) =>
          navigation.openResource(
            { resourceTypeId: gitOpsSourceResourceType, resourceId: source.id },
            { replace: true },
          ),
      )
    } catch (failure) {
      const safe = safeGitOpsError(failure)
      setError(safe.message)
      if (first && safe.status > 0 && safe.status < 500) setSubmitted(null)
    }
  }
  const unanswered = submitted !== null && !mutation.busy
  return (
    <form
      className="create-layout"
      onSubmit={(event) => {
        event.preventDefault()
        if (!mutation.busy) void submit()
      }}
    >
      <fieldset className="create-layout__fields" disabled={submitted !== null}>
        <section className="panel" aria-label="Repository">
          <h2 className="panel__title">Repository</h2>
          <RequiredFieldsNote />
          <RepositoryFields
            value={location}
            onChange={(value, name) => {
              setLocation(value)
              if (name || !value.externalRepositoryId) setRepository(name ?? '')
            }}
          />
        </section>
        <section className="panel" aria-label="Syncing">
          <h2 className="panel__title">Syncing</h2>
          <SyncFields value={settings} onChange={setSettings} />
        </section>
      </fieldset>
      <section className="panel create-layout__summary" aria-label="What will happen">
        <h2 className="panel__title">What will happen</h2>
        <dl className="create-summary">
          <div>
            <dt>vPole reads</dt>
            <dd>
              {repository
                ? `${repository} · ${location.branch || 'no branch yet'} · ${directoryName(location)}`
                : 'No repository yet'}
            </dd>
          </div>
          <div>
            <dt>First run</dt>
            <dd>
              Starts right after the creation. It creates the resources of the branch without
              another question.
            </dd>
          </div>
          <div>
            <dt>Resources that already exist</dt>
            <dd>Are never overwritten. The run stops, and you can adopt them.</dd>
          </div>
          <div>
            <dt>Later</dt>
            <dd>
              After each push and {intervalText(settings.pollIntervalSeconds)}. Removed manifests:{' '}
              {pruneWords[settings.prune].title.toLowerCase()}.
            </dd>
          </div>
        </dl>
        {error && <Notice tone="error">{error}</Notice>}
        {unanswered && (
          <Notice tone="warning">
            It is not known whether vPole created the source. Repeating the same request is safe: it
            never creates a second one. Look at the list of sources before you start over.
          </Notice>
        )}
        <div className="create-layout__actions">
          <Button variant="primary" type="submit" disabled={mutation.busy}>
            {mutation.busy ? 'Creating…' : unanswered ? 'Repeat the same request' : 'Create source'}
          </Button>
          {unanswered && (
            <Button
              onClick={() => {
                setSubmitted(null)
                setError('')
              }}
            >
              Start over
            </Button>
          )}
          <a className="button" href={navigation.href('gitops')}>
            Cancel
          </a>
        </div>
      </section>
    </form>
  )
}
