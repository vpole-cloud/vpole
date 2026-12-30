// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// The mockup of issue #494, at /deletion-mockup. The screens are the shared components of `src/ui/deletion`; the
// answers of the server are played here. It goes away when the pages of the resources use the real plan.
import { useEffect, useState } from 'react'
import type { DeletionPlan, DeletionStep } from '../src/data/deletionPlan'
import { useAppServices } from '../src/shell/AppContext'
import { Button, StatusBadge, type StatusTone } from '../src/ui/components'
import { DeletionDialog } from '../src/ui/deletion/DeletionDialog'
import { DeletionPage } from '../src/ui/deletion/DeletionPage'
import { DeletionProgress } from '../src/ui/deletion/DeletionProgress'
import type { DeletionPlanRead } from '../src/ui/deletion/DeletionQuestion'
import { KeptResource } from '../src/ui/deletion/KeptResource'
import { PageHeader, ResourceNotFound, ResourcePage } from '../src/ui/ResourcePage'
import {
  deletionExamples,
  keptDates,
  mockupSections,
  mockupViewId,
  stepsOf,
  type DeletionExample,
} from './deletionExamples'

export function MockupList() {
  const { navigation } = useAppServices()
  const href = (id: string) => navigation.href(mockupViewId, id)
  return (
    <div className="page">
      <PageHeader title="Mockup: deletion plan">The same component for every kind.</PageHeader>
      <section className="panel" aria-label="States">
        <h2 className="panel__title">States</h2>
        <ul className="used-resources">
          {deletionExamples.map(({ id, title }) => (
            <li key={id}>
              <a href={href(id)}>{title}</a>
            </li>
          ))}
          <li>
            <a href={`${href('group')}?as=page`}>The same group on a page of its own</a>
          </li>
        </ul>
      </section>
    </div>
  )
}

export function MockupResource({ id }: { id: string }) {
  const { navigation } = useAppServices()
  const example = deletionExamples.find((item) => item.id === id)
  const parent = { label: 'Mockup: deletion plan', href: navigation.href(mockupViewId) }
  return example ? (
    <Example key={id} example={example} parent={parent} />
  ) : (
    <ResourceNotFound kind="state" parent={parent} />
  )
}

type Stage = 'active' | 'question' | 'progress' | 'kept' | 'gone'

function Example({
  example,
  parent,
}: {
  example: DeletionExample
  parent: { label: string; href: string }
}) {
  const { navigation, notifications } = useAppServices()
  // How the plan of a group looks is open until #495.
  const asPage =
    example.id === 'group' && new URLSearchParams(navigation.search).get('as') === 'page'
  const { resource, kind } = example
  const [stage, setStage] = useState<Stage>(example.start)
  const [read, setRead] = useState<DeletionPlanRead>(
    example.read === 'failed'
      ? { status: 'failed', error: 'The server did not answer in time.' }
      : { status: 'ready', plan: example.plan },
  )
  const [steps, setSteps] = useState<DeletionStep[]>(example.steps ?? [])
  const [dates] = useState(keptDates)
  const kept = example.plan.deletions.some(({ data }) => data === 'Kept')

  // Plays the deletion: each step runs for a moment, and a failed one waits for its button.
  useEffect(() => {
    if (stage !== 'progress' || steps.some(({ state }) => state === 'Failed')) return
    const timer = setTimeout(() => {
      const current = steps.findIndex(({ state }) => state !== 'Done')
      if (current < 0) return setStage(kept ? 'kept' : 'gone')
      const next = steps[current].state === 'Running' ? 'Done' : 'Running'
      setSteps(steps.map((step, index) => (index === current ? { ...step, state: next } : step)))
    }, 900)
    return () => clearTimeout(timer)
  }, [stage, steps, kept])

  const confirm = (plan: DeletionPlan) => {
    if (example.changed && read.status === 'ready' && !read.previous)
      return setRead({ status: 'ready', plan: example.changed, previous: example.plan })
    setSteps(stepsOf(plan))
    setStage('progress')
  }
  const refresh = () => {
    setRead({ status: 'loading' })
    setTimeout(() => setRead({ status: 'ready', plan: example.plan }), 700)
  }
  const question = {
    name: resource.name,
    kind,
    read,
    onConfirm: confirm,
    onRefresh: refresh,
    onClose: () => setStage('active'),
  }
  if (stage === 'gone') return <ResourceNotFound kind={kind} parent={parent} deleted />
  if (stage === 'question' && asPage)
    return (
      <DeletionPage
        {...question}
        parent={{ label: resource.name, href: navigation.href(mockupViewId, example.id) }}
      />
    )
  const status: [StatusTone, string] | null =
    stage === 'kept'
      ? ['neutral', 'Deleted']
      : stage === 'progress'
        ? steps.some(({ state }) => state === 'Failed')
          ? ['warning', 'Deleting']
          : ['info', 'Deleting']
        : kind === 'secret' || kind === 'group'
          ? null
          : ['success', 'Running']
  return (
    <ResourcePage
      id={example.id}
      parent={parent}
      title={resource.name}
      description={resource.group ? `In ${resource.group}` : undefined}
      status={status && <StatusBadge tone={status[0]}>{status[1]}</StatusBadge>}
      actions={
        (stage === 'active' || stage === 'question') && (
          <Button variant="danger" onClick={() => setStage('question')}>
            Delete {kind}
          </Button>
        )
      }
      notices={
        <>
          {stage === 'progress' && (
            <DeletionProgress
              name={resource.name}
              steps={steps}
              onRetry={(failed) =>
                setSteps(
                  steps.map((step) =>
                    step === failed ? { ...step, state: 'Running', failure: undefined } : step,
                  ),
                )
              }
            />
          )}
          {stage === 'kept' && (
            <KeptResource
              name={resource.name}
              kind={kind}
              {...dates}
              comesBack={example.comesBack ?? 'the same data, passwords, address and connections'}
              lastBackup={
                example.plan.deletions[0].lastBackup === null
                  ? null
                  : example.plan.deletions[0].lastBackup === 'None'
                    ? 'It has no backup, so its data is lost.'
                    : `Copies of ${resource.name} in the backup storage stay.`
              }
              stillRunning={example.stillRunning}
              restoreFirst={
                example.restoreFirst && {
                  name: example.restoreFirst.name,
                  href: navigation.href(mockupViewId, example.restoreFirst.example),
                }
              }
              erasedToo={example.erasedToo?.map((other) => ({
                name: other.name,
                href: navigation.href(mockupViewId, other.example),
              }))}
              onRestore={() => {
                setStage('active')
                notifications.publish(`${resource.name} is being restored.`)
              }}
              onErase={() => setStage('gone')}
            />
          )}
        </>
      }
      sections={mockupSections}
      section="overview"
    >
      <section className="panel" aria-label="Page of the resource">
        <h2 className="panel__title">Page of the resource</h2>
        <p className="field__hint">The usual content of the page stands here.</p>
      </section>
      {stage === 'question' && <DeletionDialog {...question} />}
    </ResourcePage>
  )
}
