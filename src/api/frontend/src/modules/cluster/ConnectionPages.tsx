// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState, type ReactNode } from 'react'
import { useAppServices } from '../../shell/AppContext'
import { guideViewId } from '../../shell/articles'
import { useUnsavedChanges } from '../../shell/useUnsavedChanges'
import type { Choice } from '../../ui/ChoiceCards'
import { Button, EmptyState, Notice } from '../../ui/components'
import { PageHeader } from '../../ui/ResourcePage'
import { ConflictQuestion } from '../../ui/Settings'
import { networkIsolationArticle } from './article'
import { ClusterGate } from './ClusterGate'
import { ConnectionFields } from './ConnectionFields'
import { newCluster } from './model'
import { clusterView } from './pages'
import { refusalText } from './refusals'
import type { Cluster, ConnectionInput, ConnectionKind } from './types'
import { useClusters, useClusterWrites } from './useClusters'
import { useConnectionDraft } from './useConnectionDraft'

const details = {
  InCluster: 'Uses the service account of vPole. Nothing to enter.',
  Kubeconfig: 'One context with a token or a certificate.',
  ServiceAccount: 'The address of the API server, its certificate and the token.',
}
const choices = (titles: Record<ConnectionKind, string>): Choice<ConnectionKind>[] =>
  (['InCluster', 'Kubeconfig', 'ServiceAccount'] as const).map((value) => ({
    value,
    title: titles[value],
    description: details[value],
  }))
const connectChoices = choices({
  InCluster: 'vPole runs in it',
  Kubeconfig: 'Somewhere else, I have a kubeconfig',
  ServiceAccount: 'Somewhere else, I have a service account token',
})
const replaceChoices = choices({
  InCluster: 'vPole runs in the cluster',
  Kubeconfig: 'With a kubeconfig',
  ServiceAccount: 'With a service account token',
})

/** The first connection. A second one is not offered, and the server refuses it too. */
export function ConnectPage() {
  const { navigation } = useAppServices()
  const { resource: clusters, failure, refresh } = useClusters()
  const href = navigation.href(clusterView)
  return (
    <div className="page">
      <PageHeader parent={{ label: 'Cluster', href }} title="Connect the cluster" />
      {!clusters ? (
        failure ? (
          <EmptyState title="Unable to load the cluster." error>
            <p>{failure}</p>
            <Button onClick={() => void refresh()}>Try again</Button>
          </EmptyState>
        ) : (
          <EmptyState title="Loading the cluster…" />
        )
      ) : clusters.length ? (
        <EmptyState title="A cluster is already connected">
          <p>vPole manages one cluster. For a second one, install vPole again.</p>
          <a className="button" href={href}>
            Open the cluster
          </a>
        </EmptyState>
      ) : (
        <ConnectForm />
      )}
    </div>
  )
}

function ConnectForm() {
  const writes = useClusterWrites()
  return (
    <ConnectionForm
      name="Connect the cluster"
      intro="vPole manages one Kubernetes cluster. You cannot replace it with another one later; for a second cluster, install vPole again."
      question="Where is the cluster?"
      choices={connectChoices}
      initial=""
      submit="Check and connect"
      writes={writes}
      onSubmit={(connection, accepted) => void writes.connect(newCluster(connection), accepted)}
    />
  )
}

export function CredentialsPage() {
  return (
    <ClusterGate title="Replace credentials">
      {(cluster) => <CredentialsForm key={cluster.id} cluster={cluster} />}
    </ClusterGate>
  )
}

function CredentialsForm({ cluster }: { cluster: Cluster }) {
  const { navigation } = useAppServices()
  const writes = useClusterWrites()
  /** The credentials that the reader wants to replace. */
  const [version, setVersion] = useState(cluster.connection.version)
  return (
    <ConnectionForm
      name="Replace credentials"
      intro="New credentials or a new address must lead to the same cluster. vPole checks this before it saves, and refuses another cluster."
      question="How does vPole connect?"
      choices={replaceChoices}
      initial={cluster.connection.kind}
      submit="Check and replace"
      writes={writes}
      onSubmit={(connection, accepted) =>
        void writes.replaceCredentials(cluster, connection, accepted)
      }
      conflict={
        cluster.connection.version !== version && (
          <ConflictQuestion
            text="Somebody replaced the credentials while this page was open."
            server="Keep the new ones"
            mine="Replace them with mine"
            onResolve={(keep) => {
              writes.clearError()
              if (keep === 'mine') setVersion(cluster.connection.version)
              else navigation.goTo(clusterView, undefined, { replace: true })
            }}
          />
        )
      }
    >
      <Notice tone="warning" announce={false}>
        <div className="cluster-pause">
          <div>
            <strong>Confirm network isolation again afterwards</strong>
            <p>
              Until you confirm again, new applications cannot start, and changes to existing ones
              wait. What already runs keeps running.
            </p>
          </div>
          <a className="button" href={navigation.href(guideViewId, networkIsolationArticle.id)}>
            What to check
          </a>
        </div>
      </Notice>
    </ConnectionForm>
  )
}

function ConnectionForm({
  name,
  intro,
  question,
  choices,
  initial,
  submit,
  writes,
  onSubmit,
  conflict,
  children,
}: {
  name: string
  intro: string
  question: string
  choices: readonly Choice<ConnectionKind>[]
  initial: ConnectionKind | ''
  submit: string
  writes: ReturnType<typeof useClusterWrites>
  onSubmit: (connection: ConnectionInput, accepted: () => void) => void
  /** A question to answer before the form can be sent. */
  conflict?: ReactNode
  children?: ReactNode
}) {
  const { navigation } = useAppServices()
  const draft = useConnectionDraft(initial, writes.cancel)
  useUnsavedChanges(draft.dirty, name)
  const refusal = refusalText(writes.error)
  return (
    <form
      className="page-form"
      autoComplete="off"
      onSubmit={(event) => {
        event.preventDefault()
        if (conflict)
          return event.currentTarget.querySelector<HTMLElement>('.setting-conflict button')?.focus()
        const connection = draft.input()
        // The check forgets a value that is too old, so it stands right before the use.
        if (!connection || writes.busy || !draft.stillEntered()) return
        onSubmit(connection, () => navigation.goTo(clusterView, undefined, { replace: true }))
      }}
    >
      <fieldset className="plain-fieldset" disabled={writes.busy}>
        <section className="panel cluster-form">
          <p>{intro}</p>
          <ConnectionFields question={question} choices={choices} draft={draft} />
          {conflict}
          {children}
        </section>
      </fieldset>
      {refusal && (
        <Notice tone="error">
          <strong>Nothing was saved</strong>
          <p>{refusal}</p>
        </Notice>
      )}
      <div className="row-actions">
        <Button type="submit" variant="primary" disabled={!draft.input() || writes.busy}>
          {writes.busy ? 'Checking…' : submit}
        </Button>
        <a className="button" href={navigation.href(clusterView)}>
          Cancel
        </a>
      </div>
    </form>
  )
}
