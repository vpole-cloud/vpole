// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// The mockup of issue #494, at /deletion-mockup. The screens are the shared components of `src/ui/deletion`; the
// answers of the server are played here. It goes away when the pages of the resources use the real plan.
import { useEffect, useState } from 'react'
import type { DeletionPlan, DeletionStep } from '../src/data/deletionPlan'
import { useAppServices } from '../src/shell/AppContext'
import { ChoiceCards } from '../src/ui/ChoiceCards'
import { Button, StatusBadge, type StatusTone } from '../src/ui/components'
import { DeletionDialog } from '../src/ui/deletion/DeletionDialog'
import { DeletionPage } from '../src/ui/deletion/DeletionPage'
import { DeletionProgress } from '../src/ui/deletion/DeletionProgress'
import type { DeletionPlanRead } from '../src/ui/deletion/DeletionQuestion'
import { dayText } from '../src/ui/deletion/deletionTexts'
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

const useOptions = () => {
  const { navigation } = useAppServices()
  const options = new URLSearchParams(navigation.search)
  return { page: options.get('as') === 'page', erase: options.get('erase') === 'plan' }
}

export function MockupList() {
  const { navigation } = useAppServices()
  const { page, erase } = useOptions()
  const [layout, setLayout] = useState<'dialog' | 'page'>(page ? 'page' : 'dialog')
  const [place, setPlace] = useState<'later' | 'plan'>(erase ? 'plan' : 'later')
  const query = new URLSearchParams({
    ...(layout === 'page' && { as: 'page' }),
    ...(place === 'plan' && { erase: 'plan' }),
  }).toString()
  return (
    <div className="page">
      <PageHeader title="Mockup: deletion plan">
        The same component for every kind. Choose the options, then open a state.
      </PageHeader>
      <div className="page-columns page-columns--even">
        <section className="panel" aria-label="Where the question stands">
          <h2 className="panel__title">Where the question stands</h2>
          <ChoiceCards
            label="Where the question stands"
            value={layout}
            onChange={setLayout}
            choices={[
              {
                value: 'dialog',
                title: 'A1. Dialog over the page',
                description: 'As today, but wider, and its buttons always stay visible.',
              },
              {
                value: 'page',
                title: 'A2. Page of its own',
                description: 'Has an address, and more room for a long plan.',
              },
            ]}
          />
        </section>
        <section className="panel" aria-label="Where to erase at once">
          <h2 className="panel__title">Where “Erase now” stands</h2>
          <ChoiceCards
            label="Where “Erase now” stands"
            value={place}
            onChange={setPlace}
            choices={[
              {
                value: 'later',
                title: 'B1. Only on the page of the deleted resource',
                description: 'A deletion can always be undone. Erasing is a second step.',
              },
              {
                value: 'plan',
                title: 'B2. Also as a choice in the plan',
                description: 'One step for somebody who needs the name or the storage at once.',
              },
            ]}
          />
        </section>
      </div>
      <section className="panel" aria-label="States">
        <h2 className="panel__title">States</h2>
        <ul className="used-resources">
          {deletionExamples.map(({ id, title }) => (
            <li key={id}>
              <a href={`${navigation.href(mockupViewId, id)}${query && `?${query}`}`}>{title}</a>
            </li>
          ))}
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
  const options = useOptions()
  const { resource, kind } = example
  const [stage, setStage] = useState<Stage>(example.start)
  const [read, setRead] = useState<DeletionPlanRead>(
    example.read === 'failed'
      ? { status: 'failed', error: 'The server did not answer in time.' }
      : { status: 'ready', plan: example.plan },
  )
  const [eraseNow, setEraseNow] = useState(false)
  const [steps, setSteps] = useState<DeletionStep[]>(example.steps ?? [])
  const [dates] = useState(keptDates)
  const kept = example.plan.deletions.some(({ data }) => data === 'Kept')

  // Plays the deletion: each step runs for a moment, and a failed one waits for its button.
  useEffect(() => {
    if (stage !== 'progress' || steps.some(({ state }) => state === 'Failed')) return
    const timer = setTimeout(() => {
      const current = steps.findIndex(({ state }) => state !== 'Done')
      if (current < 0) return setStage(kept && !eraseNow ? 'kept' : 'gone')
      const next = steps[current].state === 'Running' ? 'Done' : 'Running'
      setSteps(steps.map((step, index) => (index === current ? { ...step, state: next } : step)))
    }, 900)
    return () => clearTimeout(timer)
  }, [stage, steps, kept, eraseNow])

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
  const erased = ({ deletions, ...plan }: DeletionPlan): DeletionPlan => ({
    ...plan,
    deletions: deletions.map((item) => ({
      ...item,
      data: item.data === 'Kept' ? 'Erased' : item.data,
    })),
  })
  const question = {
    name: resource.name,
    kind,
    read: eraseNow && read.status === 'ready' ? { ...read, plan: erased(read.plan) } : read,
    onConfirm: confirm,
    onRefresh: refresh,
    onClose: () => setStage('active'),
    children: options.erase && kept && read.status === 'ready' && (
      <ChoiceCards
        label="What happens to the data"
        value={eraseNow ? 'erase' : 'keep'}
        onChange={(value) => setEraseNow(value === 'erase')}
        choices={[
          {
            value: 'keep',
            title: 'Keep the data for 7 days',
            description: `You can restore everything until ${dayText(dates.keptUntilUtc)}.`,
          },
          {
            value: 'erase',
            title: 'Erase now',
            description: 'Nobody can undo this. The name and the storage become free.',
          },
        ]}
      />
    ),
  }
  if (stage === 'gone') return <ResourceNotFound kind={kind} parent={parent} deleted />
  if (stage === 'question' && options.page)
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
                example.plan.deletions[0].lastBackup === 'None'
                  ? 'It has no backup, so its data is lost.'
                  : 'Copies in the backup storage stay.'
              }
              stillRunning={example.stillRunning}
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
