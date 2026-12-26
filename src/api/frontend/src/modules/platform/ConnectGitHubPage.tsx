// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useEffect, useRef, useState } from 'react'
import { ApiError } from '../../api/transport'
import { useApiScope } from '../../data/useApiScope'
import { useScopedMutation } from '../../hooks/useScopedMutation'
import { useAppServices } from '../../shell/AppContext'
import { Button, EmptyState, Field, Notice, RequiredFieldsNote } from '../../ui/components'
import { Disclosure } from '../../ui/Disclosure'
import { AttentionIcon, CheckIcon } from '../../ui/icons'
import type { ListKind } from '../../ui/listState'
import { ResourceList } from '../../ui/ResourceList'
import { PageHeader } from '../../ui/ResourcePage'
import {
  accountKind,
  choiceError,
  obstacleOf,
  offeredName,
  readableRepositories,
  setupExpired,
  startError,
  type ChoiceError,
} from './connectGitHub'
import './connectGitHub.css'
import {
  authorizeGitHub,
  beginGitHubInstallation,
  connectGitHubInstallation,
  fetchGitHubInstallations,
} from './gitApi'
import { currentGitHubSetup, endGitHubSetup, type GitHubSetup } from './gitHubSetup'
import type { GitHubInstallation, GitHubInstallations } from './gitTypes'
import { gitProviderPermissions } from './permissions'

const accounts = {
  one: 'GitHub account',
  many: 'GitHub accounts',
  purpose:
    'vPole reads repositories through a GitHub App, and the app of this vPole installation is not installed on any account you can see.',
  create: { label: 'Install the app on GitHub', permission: gitProviderPermissions.manage },
} satisfies ListKind

const capitalized = (text: string) => text.charAt(0).toUpperCase() + text.slice(1)

const codeOf = (error: unknown) => (error instanceof ApiError ? error.code : '')

export function ConnectGitHubPage() {
  const { tenant, navigation } = useAppServices()
  const query = new URLSearchParams(navigation.search)
  const choosing = query.get('github') === 'choose'
  const [setup] = useState(currentGitHubSetup)
  return (
    <div className="page">
      <PageHeader
        parent={{ label: 'Integrations', href: navigation.href('integrations') }}
        title="Connect a GitHub account"
      >
        {choosing
          ? 'Choose the account whose repositories this tenant may read.'
          : 'Let this tenant read repositories of your account or organization.'}
      </PageHeader>
      {!tenant.can(gitProviderPermissions.manage) ? (
        <EmptyState
          title={
            tenant.accessUnknown
              ? 'Checking your access…'
              : 'Your tenant access cannot connect GitHub accounts.'
          }
        />
      ) : !choosing ? (
        <Start error={query.get('github') === 'error' ? (query.get('reason') ?? '') : null} />
      ) : setup ? (
        <Choice setup={setup} />
      ) : (
        <Expired />
      )}
    </div>
  )
}

function useSetup() {
  const { api } = useAppServices()
  const origin = useApiScope(api)
  const mutation = useScopedMutation(origin.identity)
  const leaveFor = (open: (signal: AbortSignal) => Promise<string>) =>
    void mutation
      .run(open, (address) => window.location.assign(address))
      .catch(() => {
        /* The caller shows `mutation.error`. */
      })
  return {
    api,
    origin,
    mutation,
    authorize: () =>
      leaveFor(
        async (signal) =>
          (await authorizeGitHub(api.baseUrl, origin.credential(), api.tenantId, signal))
            .authorizeUrl,
      ),
    install: () =>
      leaveFor(
        async (signal) =>
          (await beginGitHubInstallation(api.baseUrl, origin.credential(), api.tenantId, signal))
            .installUrl,
      ),
  }
}

/** `error` is why the previous setup ended before its list. */
function Start({ error }: { error: string | null }) {
  const { navigation } = useAppServices()
  const { mutation, authorize } = useSetup()
  const failure = mutation.error ? codeOf(mutation.error) : error
  return (
    <div className="create-layout">
      <section className="panel" aria-label="What happens next">
        <h2 className="panel__title">What happens next</h2>
        <ol className="github-steps">
          <li>
            <strong>You sign in on GitHub</strong>
            <span>
              GitHub may ask you to authorize the GitHub App of this vPole installation. Use the
              GitHub user that can read the repositories.
            </span>
          </li>
          <li>
            <strong>You choose an account here</strong>
            <span>
              vPole lists the accounts where its app is installed and that you can see. Nothing
              changes on GitHub.
            </span>
          </li>
          <li>
            <strong>This tenant can read the repositories</strong>
            <span>
              Its builds and GitOps sources can then use every repository that the app can read.
            </span>
          </li>
        </ol>
      </section>
      <section className="panel create-layout__summary" aria-label="Continue">
        <h2 className="panel__title">Continue on GitHub</h2>
        <p className="field__hint">
          You have ten minutes to come back and finish. After that you start again; nothing is lost.
        </p>
        <div className="create-layout__actions">
          {failure !== null && <Notice tone="error">{startError(failure)}</Notice>}
          <Button variant="primary" disabled={mutation.busy} onClick={authorize}>
            {mutation.busy ? 'Opening GitHub…' : 'Continue to GitHub'}
          </Button>
          <a className="button" href={navigation.href('integrations')}>
            Cancel
          </a>
        </div>
      </section>
    </div>
  )
}

function Choice({ setup }: { setup: GitHubSetup }) {
  const { token } = setup
  const { api } = useAppServices()
  const origin = useApiScope(api)
  const { baseUrl, tenantId } = api
  const [read, setRead] = useState<{
    list?: GitHubInstallations
    code?: string
    failure?: string
  } | null>(null)
  const [attempt, setAttempt] = useState(0)
  useEffect(() => {
    const controller = new AbortController()
    fetchGitHubInstallations(baseUrl, token, origin.credential(), tenantId, controller.signal).then(
      (list) => !controller.signal.aborted && setRead({ list }),
      (error: unknown) =>
        !controller.signal.aborted &&
        setRead({
          code: codeOf(error),
          failure: 'The server did not return your GitHub accounts.',
        }),
    )
    return () => controller.abort()
  }, [origin, baseUrl, tenantId, token, attempt])
  const { install, mutation } = useSetup()
  if (read?.code === setupExpired) return <Expired />
  const listed = read?.list?.items ?? []
  if (listed.length > 0) return <AccountForm setup={setup} list={read!.list!} />
  return (
    <>
      <ResourceList
        kind={accounts}
        state={!read ? 'loading' : read.list ? 'nothing' : 'failed'}
        read={{
          resource: read?.list,
          isCurrent: Boolean(read?.list),
          isUnconfirmed: false,
          status: !read ? 'loading' : read.list ? 'success' : 'error',
          failure: read?.failure ?? '',
          refresh: () => {
            setRead(null)
            setAttempt((value) => value + 1)
          },
        }}
        create={{ onClick: install }}
        hint="Install it on your account or organization and choose the repositories it may read. GitHub then brings you back here."
      >
        {null}
      </ResourceList>
      <OpeningFailure error={mutation.error} />
      {read?.list && <MissingAccount open />}
    </>
  )
}

/** Beside the buttons that lead to GitHub from the list. */
function OpeningFailure({ error }: { error: unknown }) {
  return error ? <Notice tone="error">{startError(codeOf(error))}</Notice> : null
}

function Expired() {
  const { navigation } = useAppServices()
  const { mutation, authorize } = useSetup()
  useEffect(endGitHubSetup, [])
  return (
    <div className="list-message" role="alert">
      <strong>This setup can no longer be used</strong>
      <p>
        It is older than ten minutes, was already used, or was started by another user or in another
        tenant. An account that you connected with it is on the page{' '}
        <a href={navigation.href('integrations')}>Integrations</a>.
      </p>
      <OpeningFailure error={mutation.error} />
      <Button variant="primary" disabled={mutation.busy} onClick={authorize}>
        {mutation.busy ? 'Opening GitHub…' : 'Start again'}
      </Button>
    </div>
  )
}

function AccountForm({ setup, list }: { setup: GitHubSetup; list: GitHubInstallations }) {
  const { api, navigation } = useAppServices()
  const { mutation: opening, authorize, install } = useSetup()
  const origin = useApiScope(api)
  const mutation = useScopedMutation(origin.identity)
  const busy = opening.busy || mutation.busy
  const available = list.items.filter((item) => item.status === 'Available')
  const connected = available.filter((item) => item.connectedAs)
  const ready = available.filter((item) => !item.connectedAs)
  const blocked = list.items.filter((item) => item.status !== 'Available')
  const [chosenId, setChosenId] = useState(() => {
    // After an installation only that account is meant, also when it cannot be connected yet.
    const meant = setup.installationId
      ? ready.filter((item) => item.installationId === setup.installationId)
      : ready
    return meant.length === 1 ? meant[0].installationId : ''
  })
  // The name follows the chosen account until the user writes one.
  const [writtenName, setWrittenName] = useState<string | null>(null)
  const chosen = ready.find((item) => item.installationId === chosenId)
  const name = chosen ? (writtenName ?? offeredName(chosen.accountLogin)) : ''
  const [expired, setExpired] = useState(false)
  const [error, setError] = useState<ChoiceError | null>(null)
  const accountsRef = useRef<HTMLElement>(null)
  const nameRef = useRef<HTMLInputElement>(null)
  // The message stands where the user can act on it, so the focus goes there.
  useEffect(() => {
    if (error?.at === 'name') nameRef.current?.focus()
    if (error?.at === 'account') {
      const cards = accountsRef.current
      const card =
        cards?.querySelector<HTMLInputElement>('input:checked') ??
        cards?.querySelector<HTMLInputElement>('input')
      card?.focus()
    }
  }, [error])
  if (expired) return <Expired />
  const submit = async () => {
    if (!chosen) {
      setError({ at: 'account', text: 'Choose the account to connect.' })
      return
    }
    setError(null)
    try {
      await mutation.run(
        (signal) =>
          connectGitHubInstallation(
            api.baseUrl,
            { setupToken: setup.token, installationId: chosenId, technicalName: name },
            origin.credential(),
            api.tenantId,
            signal,
          ),
        () => {
          endGitHubSetup()
          void origin.session.client.invalidateQueries({ queryKey: origin.key(['git']) })
          navigation.goTo('integrations')
        },
      )
    } catch (failure) {
      const code = codeOf(failure)
      if (code === setupExpired) setExpired(true)
      else setError(choiceError(code))
    }
  }
  const accounts = (
    <section className="panel" aria-label="GitHub accounts" ref={accountsRef}>
      <h2 className="panel__title">
        {ready.length > 0
          ? 'Which account?'
          : connected.length > 0
            ? 'No other account can be connected now'
            : 'No account can be connected now'}
      </h2>
      {ready.length > 0 && (
        <div
          className="choice-cards"
          role="radiogroup"
          aria-label="GitHub account"
          aria-describedby={error?.at === 'account' ? 'github-account-error' : undefined}
        >
          {ready.map((item) => (
            <AccountCard
              key={item.installationId}
              item={item}
              chosen={item.installationId === chosenId}
              onChoose={() => {
                setChosenId(item.installationId)
                setError(null)
              }}
            />
          ))}
        </div>
      )}
      {error?.at === 'account' && (
        <p className="field-error" id="github-account-error" role="alert">
          {error.text}
        </p>
      )}
      {error?.startAgain && (
        <Button disabled={busy} onClick={authorize}>
          Start again
        </Button>
      )}
      {connected.length > 0 && (
        <ul className="github-connected">
          {connected.map((item) => (
            <li key={item.installationId}>
              <CheckIcon />
              <span>
                <strong>{item.accountLogin}</strong> is connected as{' '}
                <a href={navigation.href('integrations')}>{item.connectedAs}</a>
              </span>
            </li>
          ))}
        </ul>
      )}
      {list.hasMore && (
        <p className="field__hint">
          You can see more accounts than vPole shows here. The first 100 are listed.
        </p>
      )}
      <div className="github-install">
        <Button disabled={busy} onClick={install}>
          Install the app on another account
        </Button>
        <p className="field__hint">
          For an account that is not listed. You choose its repositories on GitHub and come back to
          this list.
        </p>
        <OpeningFailure error={opening.error} />
      </div>
    </section>
  )
  const rest = (
    <div className="github-choice__rest">
      {blocked.length > 0 && (
        <BlockedAccounts
          items={blocked}
          open={
            ready.length === 0 ||
            blocked.some((item) => item.installationId === setup.installationId)
          }
          busy={busy}
          onCheckAgain={authorize}
        />
      )}
      <MissingAccount />
    </div>
  )
  if (ready.length === 0)
    return (
      <>
        {accounts}
        {rest}
      </>
    )
  return (
    <form
      className="create-layout github-choice"
      onSubmit={(event) => {
        event.preventDefault()
        if (!busy) void submit()
      }}
    >
      <div className="create-layout__fields">
        {accounts}
        {chosen && (
          <section className="panel" aria-label="Name">
            <h2 className="panel__title">Name in vPole</h2>
            <RequiredFieldsNote />
            <Field
              label="Connection name"
              hint="Lowercase letters, digits and hyphens. Manifests use this name, and it cannot be changed later."
              note={
                error?.at === 'name' && (
                  <span className="field-error" role="alert">
                    {error.text}
                  </span>
                )
              }
            >
              <input
                ref={nameRef}
                required
                maxLength={63}
                pattern="[a-z]([a-z0-9-]*[a-z0-9])?"
                aria-invalid={error?.at === 'name'}
                value={name}
                onChange={(event) => {
                  setWrittenName(event.target.value)
                  if (error?.at === 'name') setError(null)
                }}
              />
            </Field>
          </section>
        )}
      </div>
      <section className="panel create-layout__summary" aria-label="What will happen">
        <h2 className="panel__title">What will happen</h2>
        <dl className="create-summary">
          <div>
            <dt>GitHub account</dt>
            <dd>{chosen ? chosen.accountLogin : 'Not chosen yet'}</dd>
          </div>
          {chosen && (
            <>
              <div>
                <dt>This tenant can read</dt>
                <dd>
                  {capitalized(readableRepositories(chosen))}. Repositories that are added to the
                  app later are included.
                </dd>
              </div>
              <div>
                <dt>Connection</dt>
                <dd>{name || 'No name yet'}</dd>
              </div>
            </>
          )}
          <div>
            <dt>On GitHub</dt>
            <dd>Nothing changes.</dd>
          </div>
        </dl>
        <div className="create-layout__actions">
          {error?.at === 'form' && <Notice tone="error">{error.text}</Notice>}
          <Button variant="primary" type="submit" disabled={busy}>
            {mutation.busy ? 'Connecting…' : 'Connect account'}
          </Button>
          <a className="button" href={navigation.href('integrations')}>
            Cancel
          </a>
        </div>
      </section>
      {rest}
    </form>
  )
}

function AccountCard({
  item,
  chosen,
  onChoose,
}: {
  item: GitHubInstallation
  chosen: boolean
  onChoose: () => void
}) {
  const id = `github-account-${item.installationId}`
  return (
    <label className={`choice-card${chosen ? ' is-selected' : ''}`}>
      <input
        type="radio"
        name="github-account"
        checked={chosen}
        onChange={onChoose}
        aria-labelledby={id}
        aria-describedby={`${id}-description`}
      />
      <span className="choice-card__text">
        <strong id={id}>{item.accountLogin}</strong>
        <span className="field__hint" id={`${id}-description`}>
          {accountKind(item)}, {readableRepositories(item)}
        </span>
      </span>
    </label>
  )
}

function BlockedAccounts({
  items,
  open: initiallyOpen,
  busy,
  onCheckAgain,
}: {
  items: GitHubInstallation[]
  open: boolean
  busy: boolean
  onCheckAgain: () => void
}) {
  const [open, setOpen] = useState(initiallyOpen)
  return (
    <Disclosure
      title={`${items.length === 1 ? '1 account' : `${items.length} accounts`} cannot be connected now`}
      open={open}
      onToggle={setOpen}
    >
      <ul className="github-blocked">
        {items.map((item) => (
          <BlockedAccount
            key={item.installationId}
            item={item}
            busy={busy}
            onCheckAgain={onCheckAgain}
          />
        ))}
      </ul>
    </Disclosure>
  )
}

function BlockedAccount({
  item,
  busy,
  onCheckAgain,
}: {
  item: GitHubInstallation
  busy: boolean
  onCheckAgain: () => void
}) {
  const obstacle = obstacleOf(item)
  if (!obstacle) return null
  const { title, text, link } = obstacle
  return (
    <li>
      <div className="name-with-status">
        <strong>{item.accountLogin}</strong>
        <span className="status status--warning">
          <AttentionIcon />
          {title}
        </span>
      </div>
      <p className="field__hint">{text}</p>
      {link ? (
        item.gitHubUrl && (
          <a href={item.gitHubUrl} target="_blank" rel="noreferrer">
            {link}
          </a>
        )
      ) : (
        <Button disabled={busy} onClick={onCheckAgain}>
          Check again on GitHub
        </Button>
      )}
    </li>
  )
}

/** What to do about an account that GitHub did not list. */
function MissingAccount({ open: initiallyOpen = false }: { open?: boolean }) {
  const [open, setOpen] = useState(initiallyOpen)
  return (
    <Disclosure title="Is an account missing?" open={open} onToggle={setOpen}>
      <dl className="create-summary">
        <div>
          <dt>You may not install apps in the organization</dt>
          <dd>
            GitHub asks an owner of the organization. After the owner agrees, connect the account
            again.
          </dd>
        </div>
        <div>
          <dt>The organization uses single sign-on (SAML)</dt>
          <dd>
            Sign in to the organization on GitHub first. If it is still missing, revoke the GitHub
            App of this vPole installation in your GitHub settings and connect again.
          </dd>
        </div>
        <div>
          <dt>You use several GitHub users</dt>
          <dd>Sign in on GitHub as the user that belongs to the account, then connect again.</dd>
        </div>
      </dl>
    </Disclosure>
  )
}
