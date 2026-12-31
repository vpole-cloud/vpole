// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import { useAppServices } from '../../shell/AppContext'
import { guideViewId } from '../../shell/articles'
import { useUnsavedChanges } from '../../shell/useUnsavedChanges'
import { ChoiceCards } from '../../ui/ChoiceCards'
import { Button, Notice } from '../../ui/components'
import { ClusterGate } from './ClusterGate'
import { isolationInput, restartsApplications, storedAnswer, type IsolationAnswer } from './model'
import { networkIsolationArticle } from './article'
import { clusterView } from './pages'
import { refusalText } from './refusals'
import type { Cluster } from './types'
import { useClusterWrites } from './useClusters'

const title = 'Network isolation'

export function IsolationPage() {
  return (
    <ClusterGate title={title}>
      {(cluster) => <IsolationForm key={cluster.id} cluster={cluster} />}
    </ClusterGate>
  )
}

function IsolationForm({ cluster }: { cluster: Cluster }) {
  const { navigation } = useAppServices()
  const writes = useClusterWrites()
  // Only what the reader chose: a change that somebody else saves meanwhile appears in the other answer.
  const [edited, setEdited] = useState<{ answer?: IsolationAnswer; fromPodStart?: boolean }>({})
  const stored = storedAnswer(cluster)
  const answer = edited.answer ?? stored
  const fromPodStart = edited.fromPodStart ?? cluster.networkPolicy.enforcedFromPodStart
  const dirty =
    answer !== stored ||
    (answer === 'yes' && fromPodStart !== cluster.networkPolicy.enforcedFromPodStart)
  useUnsavedChanges(dirty, title)
  const change = (values: typeof edited) => {
    setEdited((current) => ({ ...current, ...values }))
    writes.clearError()
  }
  const refusal = refusalText(writes.error)
  return (
    <form
      className="page-form"
      onSubmit={(event) => {
        event.preventDefault()
        if (!answer || !dirty) return
        void writes.confirmIsolation(
          cluster.id,
          isolationInput(answer, fromPodStart, cluster.revision),
          () => navigation.goTo(clusterView, undefined, { replace: true }),
        )
      }}
    >
      <fieldset className="plain-fieldset" disabled={writes.busy}>
        <section className="panel cluster-form">
          <p>
            vPole gives every application its own network rules. They work only when the network
            plugin of the cluster applies them, and Kubernetes does not report this.
          </p>
          <h2>Does this cluster apply network policies?</h2>
          <ChoiceCards<IsolationAnswer>
            label="Does this cluster apply network policies?"
            value={answer}
            onChange={(answer) => change({ answer })}
            choices={[
              {
                value: 'yes',
                title: 'Yes, I checked it',
                description: 'Tenants are separated from each other.',
              },
              {
                value: 'no',
                title: 'No',
                description: 'Applications cannot start on this cluster.',
              },
              {
                value: 'allow',
                title: 'No, but allow applications',
                description:
                  'Applications of different tenants can reach each other. Only for a cluster with one trusted tenant.',
              },
            ]}
          />
          <p className="field__hint">
            Not sure?{' '}
            <a href={navigation.href(guideViewId, networkIsolationArticle.id)}>
              Check it with two test pods
            </a>
            , it takes a few minutes.
          </p>
          {answer === 'yes' && (
            <>
              <h2>Do the rules apply before a new pod starts?</h2>
              <ChoiceCards<'wait' | 'start'>
                label="Do the rules apply before a new pod starts?"
                value={fromPodStart ? 'start' : 'wait'}
                onChange={(value) => change({ fromPodStart: value === 'start' })}
                choices={[
                  {
                    value: 'wait',
                    title: 'No, or not sure',
                    description:
                      'New pods wait until their rules apply. This takes some seconds at each start.',
                  },
                  {
                    value: 'start',
                    title: 'Yes, I checked it',
                    description:
                      'New pods start without this wait. Answer No on K3s with its built-in network policies.',
                  },
                ]}
              />
            </>
          )}
          {restartsApplications(cluster, answer, fromPodStart) && (
            <Notice tone="warning">
              <strong>Saving restarts applications</strong>
              <p>
                Web services, functions and Redis restart within minutes, and a function does not
                answer for some seconds.
              </p>
            </Notice>
          )}
        </section>
      </fieldset>
      {refusal && <Notice tone="error">{refusal}</Notice>}
      <div className="row-actions">
        <Button type="submit" variant="primary" disabled={!answer || !dirty || writes.busy}>
          {writes.busy ? 'Saving…' : 'Save'}
        </Button>
        <a className="button" href={navigation.href(clusterView)}>
          Cancel
        </a>
      </div>
    </form>
  )
}
