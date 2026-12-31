// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useSettingsDraft } from '../../hooks/useSettingsDraft'
import { useAppServices } from '../../shell/AppContext'
import { guideViewId } from '../../shell/articles'
import { ChoiceCards, type Choice } from '../../ui/ChoiceCards'
import { Button, Notice } from '../../ui/components'
import { ConflictQuestion } from '../../ui/Settings'
import { ClusterGate } from './ClusterGate'
import {
  answerOf,
  decisionOf,
  isolationInput,
  restartsApplications,
  storedAnswer,
  type IsolationAnswer,
  type IsolationDecision,
} from './model'
import { networkIsolationArticle } from './article'
import { clusterView } from './pages'
import { refusalText } from './refusals'
import type { Cluster } from './types'
import { useClusterWrites } from './useClusters'

const title = 'Network isolation'

const answers: Choice<IsolationAnswer>[] = [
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
]
const starts: Choice<'yes-wait' | 'yes-start'>[] = [
  {
    value: 'yes-wait',
    title: 'No, or not sure',
    description: 'New pods wait until their rules apply. This takes some seconds at each start.',
  },
  {
    value: 'yes-start',
    title: 'Yes, I checked it',
    description:
      'New pods start without this wait. Answer No on K3s with its built-in network policies.',
  },
]

/** What somebody else saved while the reader was deciding. */
function savedMeanwhile(decision: IsolationDecision) {
  if (!decision)
    return 'Somebody replaced the credentials while you were deciding, so the saved answer is gone.'
  const start = starts.find(({ value }) => value === decision)
  const answer = answers.find(({ value }) => value === answerOf(decision))!
  return `Somebody saved “${answer.title}” while you were deciding${start ? `, and “${start.title}” for the start of a pod` : ''}.`
}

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
  const stored = decisionOf(storedAnswer(cluster), cluster.networkPolicy.enforcedFromPodStart)
  const draft = useSettingsDraft<'decision'>({
    resource: { name: title, revision: cluster.revision },
    saved: { decision: stored },
    editable: true,
  })
  const decision = draft.valueOf('decision') as IsolationDecision
  const answer = answerOf(decision)
  const fromPodStart = decision === 'yes-start'
  const conflict = draft.conflicts.length > 0
  const change = (next: IsolationDecision) => {
    draft.change('decision', next)
    writes.clearError()
  }
  const restarts = restartsApplications(cluster, answer, fromPodStart)
  const refusal = refusalText(writes.error)
  return (
    <form
      className="page-form"
      onSubmit={(event) => {
        event.preventDefault()
        if (!answer || !draft.dirty) return
        if (conflict)
          return event.currentTarget.querySelector<HTMLElement>('.setting-conflict button')?.focus()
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
            onChange={(next) =>
              // The stored second answer stays until the reader gives another one.
              change(decisionOf(next, cluster.networkPolicy.enforcedFromPodStart))
            }
            choices={answers}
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
              <ChoiceCards
                label="Do the rules apply before a new pod starts?"
                value={fromPodStart ? 'yes-start' : 'yes-wait'}
                onChange={change}
                choices={starts}
              />
            </>
          )}
          {conflict && (
            <ConflictQuestion
              text={savedMeanwhile(stored)}
              server={stored ? 'Use the saved answer' : 'Start again'}
              mine="Keep mine"
              onResolve={(keep) => {
                draft.resolve('decision', keep)
                writes.clearError()
              }}
            />
          )}
          {restarts && !conflict && (
            <Notice tone="warning">
              <strong>
                {restarts === 'maybe'
                  ? 'Another answer than before restarts applications'
                  : 'Saving restarts applications'}
              </strong>
              <p>
                {restarts === 'maybe' &&
                  'This is about the last answer before the new credentials. '}
                Web services, functions and Redis restart within minutes. Functions and Redis do not
                answer for some seconds.
              </p>
            </Notice>
          )}
        </section>
      </fieldset>
      {refusal && <Notice tone="error">{refusal}</Notice>}
      <div className="row-actions">
        <Button type="submit" variant="primary" disabled={!answer || !draft.dirty || writes.busy}>
          {writes.busy ? 'Saving…' : 'Save'}
        </Button>
        <a className="button" href={navigation.href(clusterView)}>
          Cancel
        </a>
      </div>
    </form>
  )
}
