// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useId, useState } from 'react'
import type { useScopedQuery } from '../../data/useScopedQuery'
import { Button, StatusBadge } from '../../ui/components'
import { Facts } from '../../ui/Facts'
import { listState, type ListKind } from '../../ui/listState'
import { RelativeTime } from '../../ui/RelativeTime'
import { ResourceList } from '../../ui/ResourceList'
import { scheduleText } from './cronText'
import { failureText } from './model'
import { ReleaseFacts } from './ReleaseFacts'
import { releaseChanges, releaseState, releaseTitle } from './releaseModel'
import { FailureMessage } from './ReleaseProblem'
import type { FunctionRelease } from './types'
import './functions.css'

const deployments: ListKind = {
  one: 'release',
  many: 'releases',
  purpose: 'Every change of the image or the configuration makes a release, which appears here.',
}

/** Every release, newest first, with what it changed and why it failed. */
export function FunctionDeployments({
  releases,
  serving,
}: {
  releases: ReturnType<typeof useScopedQuery<FunctionRelease[]>>
  /** Whether the active release works now. It does not while the function is being deleted. */
  serving: boolean
}) {
  const items = releases.resource ?? []
  return (
    <section aria-label="Deployments">
      <ResourceList
        kind={deployments}
        state={listState(releases, items.length)}
        read={releases}
        plain
      >
        <ol className="panel function-releases">
          {items.map((release, index) => (
            <li key={release.id} data-testid={`release-${release.revisionNumber}`}>
              <Release release={release} previous={items[index + 1]} serving={serving} />
            </li>
          ))}
        </ol>
      </ResourceList>
    </section>
  )
}

function Release({
  release,
  previous,
  serving,
}: {
  release: FunctionRelease
  previous?: FunctionRelease
  serving: boolean
}) {
  const id = useId()
  const [open, setOpen] = useState(false)
  const { status, revisionNumber } = release
  const { label, tone, detail } = releaseState(status, serving)
  const failure =
    status.type === 'failed'
      ? status.failure
      : status.type === 'provisioning'
        ? status.startFailures?.lastFailure
        : undefined
  return (
    <>
      <div className="function-releases__header">
        <div>
          <h2 id={`${id}-title`} className="panel__title function-text">
            {releaseTitle(release, previous)}
          </h2>
          <p className="field__hint function-note">
            Release {revisionNumber}, <RelativeTime at={release.createdAtUtc} />
          </p>
        </div>
        <div className="function-releases__state">
          <StatusBadge tone={tone}>{label}</StatusBadge>
          <Button
            id={`${id}-button`}
            aria-labelledby={`${id}-button ${id}-title`}
            aria-expanded={open}
            aria-controls={open ? `${id}-details` : undefined}
            onClick={() => setOpen(!open)}
          >
            {open ? 'Hide details' : 'Details'}
          </Button>
        </div>
      </div>
      {(detail || failure) && (
        <div className="function-releases__reason">
          {detail} {failure && failureText(failure)}
          {failure && <FailureMessage>{failure.message}</FailureMessage>}
        </div>
      )}
      {open && (
        <div id={`${id}-details`}>
          <Details release={release} previous={previous} />
        </div>
      )}
    </>
  )
}

function Details({ release, previous }: { release: FunctionRelease; previous?: FunctionRelease }) {
  const { spec } = release
  const { environmentVariables, secretReferences } = spec.configuration
  const names = (values: object) => Object.keys(values).sort().join(', ')
  return (
    <>
      <ReleaseFacts release={release} />
      <Facts
        facts={[
          [
            'Handlers',
            <ul className="function-releases__list">
              {spec.handlers.map(({ name, trigger }) => (
                <li key={name}>
                  {name}:{' '}
                  {trigger.type === 'http'
                    ? `${[...trigger.methods].sort().join(', ')} ${trigger.route}, ${trigger.exposure.toLowerCase()}`
                    : `${trigger.cron}. ${scheduleText(trigger.cron, trigger.timeZone)}`}
                </li>
              ))}
            </ul>,
          ],
          [
            // The one before it by number, also when that one failed and was never live.
            `Changes since release ${previous?.revisionNumber}`,
            previous && (
              <ul className="function-releases__list">
                {releaseChanges(release, previous).map((change) => (
                  <li key={change}>{change}</li>
                ))}
              </ul>
            ),
          ],
          ['Variables', names(environmentVariables) || 'None'],
          ['Variables from secrets', names(secretReferences) || 'None'],
          ['Access to the internet', spec.internetAccess ? 'Yes' : 'No'],
        ]}
      />
    </>
  )
}
