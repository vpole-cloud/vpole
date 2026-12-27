// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { memo, useState } from 'react'
import { useApiScope } from '../data/useApiScope'
import { inInstanceOrder } from '../modules/operations/instanceOrder'
import { asText, type LogLine } from '../modules/operations/liveLogLines'
import type { ResourcePlacement, RuntimeDiagnosticInstance } from '../modules/operations/types'
import { useLiveLog, type LogSource } from '../modules/operations/useLiveLog'
import { useRuntimeDiagnostics } from '../modules/operations/useRuntimeSnapshot'
import { useAppServices } from '../shell/AppContext'
import { Button, EmptyState, Notice } from './components'
import { downloadText, logFileName } from './downloadText'
import { LogOutput } from './LogOutput'
import { observationProblem } from './workloadReasons'

interface Props {
  placement: ResourcePlacement
  resourceType: string
  resourceId: string
  /** The name of the resource, for the name of a saved file. */
  name: string
}

/** What the instances of one deployment write now. It knows nothing about the page around it. */
export function LiveLog(props: Props) {
  const { api } = useAppServices()
  const scope = useApiScope(api)
  // The output can hold anything, so it leaves the page together with the right to read it.
  if (!scope.isCurrent()) return null
  return <InstanceChoice key={`${scope.identity}:${props.placement.deploymentId}`} {...props} />
}

type Choice = { instance: RuntimeDiagnosticInstance; container: string; previous: boolean }

const firstContainer = ({ containers }: RuntimeDiagnosticInstance) =>
  (containers.find(({ kind }) => kind === 'Application') ?? containers.at(0))?.name ?? ''
const choose = (instance: RuntimeDiagnosticInstance): Choice => ({
  instance,
  container: firstContainer(instance),
  previous: false,
})

function InstanceChoice({ placement, resourceType, resourceId, name }: Props) {
  const details = useRuntimeDiagnostics({ placement, resourceType, resourceId, active: true })
  const diagnostics = details.resource?.diagnostics
  const found = diagnostics?.kind === 'Available' ? diagnostics.instances : null
  const [listed, setListed] = useState(found)
  // A new revision has no list for a moment, and the last one still names the instances.
  if (found && found !== listed) setListed(found)
  const [choice, setChoice] = useState<Choice | null>(null)
  const instances = inInstanceOrder(listed ?? [])
  const number = (uid: string) => instances.findIndex((item) => item.uid === uid) + 1
  const best = (without?: string) => {
    const others = instances.filter(({ uid, containers }) => uid !== without && containers.length)
    return (
      others.find(({ ready, currentGeneration }) => ready && currentGeneration) ??
      others.find(({ currentGeneration }) => currentGeneration) ??
      others.at(0)
    )
  }
  const first = best()
  if (!choice && first) setChoice(choose(first))
  const problem = details.error ? (
    <Notice tone="error">
      {details.error} It is not known which instances run now.{' '}
      <Button onClick={() => void details.refresh()}>Try again</Button>
    </Notice>
  ) : diagnostics?.kind === 'Unavailable' ? (
    <Notice>
      It is not known which instances run now. {observationProblem(diagnostics.reason)}{' '}
      <Button onClick={() => void details.refresh()}>Try again</Button>
    </Notice>
  ) : null
  if (!choice)
    return (
      problem ?? (
        <EmptyState title={listed ? 'No instance runs now.' : 'Looking for the instances…'}>
          {listed && <p>Logs are available only while the instances exist.</p>}
        </EmptyState>
      )
    )
  const { uid } = choice.instance
  const instance = instances.find((item) => item.uid === uid) ?? choice.instance
  const container = instance.containers.find((item) => item.name === choice.container)
  const next = best(uid)
  return (
    <section className="live-log" aria-label="Live log">
      {problem}
      <div className="log-choice">
        <label className="log-choice__field">
          Instance
          <select
            className="field__control"
            value={uid}
            onChange={({ target }) => {
              const chosen = instances.find((item) => item.uid === target.value)
              if (chosen) setChoice(choose(chosen))
            }}
          >
            {!number(uid) && <option value={uid}>{instance.name}, gone</option>}
            {instances.map((item, index) => (
              <option key={item.uid} value={item.uid}>
                {`Instance ${index + 1}, ${item.ready ? 'ready' : 'not ready'}`}
                {!item.currentGeneration && ', earlier release'}
              </option>
            ))}
          </select>
        </label>
        {instance.containers.length > 1 && (
          <label className="log-choice__field">
            Container
            <select
              className="field__control"
              value={choice.container}
              onChange={({ target }) =>
                setChoice({ instance, container: target.value, previous: false })
              }
            >
              {instance.containers.map((item) => (
                <option key={item.name} value={item.name}>
                  {item.name}
                  {item.kind === 'Init' && ', runs before the start'}
                </option>
              ))}
            </select>
          </label>
        )}
        {(container?.previousAvailable || choice.previous) && (
          <label className="log-choice__check">
            <input
              type="checkbox"
              checked={choice.previous}
              onChange={({ target }) => setChoice({ ...choice, previous: target.checked })}
            />
            Before the last restart
          </label>
        )}
      </div>
      <InstanceLog
        key={`${uid}:${choice.container}:${choice.previous}`}
        source={{
          deploymentId: placement.deploymentId,
          revision: placement.deploymentRevision ?? 1,
          instanceUid: uid,
          container: choice.container,
          previous: choice.previous,
          state: [
            placement.deploymentRevision,
            placement.desiredGeneration,
            instance.phase,
            instance.ready,
            instance.restartCount,
          ].join(':'),
        }}
        fileName={[name, instance.name, choice.container]}
        gone={Boolean(found) && !number(uid)}
        next={
          next && {
            label: `Follow instance ${number(next.uid)}`,
            open: () => setChoice(choose(next)),
          }
        }
      />
    </section>
  )
}

const gone = new Set(['InstanceRemoved', 'InstanceReplaced', 'OwnershipChanged'])
const reasons: Record<string, string> = {
  Superseded: 'The service changed. The log continues when the change is known here.',
  StreamEnded: 'The container stopped. The log continues when it starts again.',
  LogsUnavailable: 'The container has not written anything yet, or its output is no longer kept.',
  CapacityBusy: 'Too many logs are open now. Close one or try again in a moment.',
  OutputLimit: 'The instance writes faster than vPole can follow.',
  ContainerUnavailable: 'This container is no longer there.',
  Unsupported: 'Logs are not available for this kind of resource.',
  Forbidden: 'vPole may not read logs in this cluster.',
  TargetUnavailable: 'The cluster could not be reached.',
  Timeout: 'The cluster did not answer in time.',
  Interrupted: 'The connection to vPole was interrupted.',
}

function InstanceLog({
  source,
  fileName,
  gone: missing,
  next,
}: {
  source: LogSource
  fileName: string[]
  /** The instance is not among those that run now. */
  gone: boolean
  next?: { label: string; open: () => void }
}) {
  const { log, phase, connected, pause, open } = useLiveLog(source)
  const [search, setSearch] = useState('')
  const wanted = search.trim().toLowerCase()
  const lines = wanted
    ? log.lines.filter(({ text }) => text.toLowerCase().includes(wanted))
    : log.lines
  const reason = 'reason' in phase ? phase.reason : null
  const over = missing || (reason !== null && gone.has(reason))
  const status = over
    ? 'This instance is gone. Its lines stay here until you leave.'
    : reason
      ? (reasons[reason] ?? 'The log stopped.')
      : phase.kind === 'paused'
        ? 'Paused. New lines appear after Continue.'
        : phase.kind === 'complete'
          ? phase.cut
            ? 'This output is longer than vPole reads at once, so its end is missing here.'
            : 'This is all that is kept from before the last restart.'
          : !connected
            ? 'Connecting…'
            : source.previous
              ? 'Reading…'
              : 'Following live. Logs are available only while the instances exist.'
  return (
    <>
      <div className="log-tools">
        <input
          type="search"
          className="field__control"
          aria-label="Find in these lines"
          placeholder="Find in these lines"
          value={search}
          onChange={({ target }) => setSearch(target.value)}
        />
        <div className="row-actions">
          {!over && !source.previous && phase.kind === 'open' && (
            <Button onClick={pause}>Pause</Button>
          )}
          {!over && phase.kind === 'paused' && <Button onClick={open}>Continue</Button>}
          <Button
            disabled={!log.lines.length}
            onClick={() => downloadText(logFileName(...fileName), asText(log.lines))}
          >
            Download these lines
          </Button>
        </div>
      </div>
      <LogOutput label="Log output">
        {log.trimmed && !wanted && (
          <p className="log__note">Older lines are not kept on this page.</p>
        )}
        {lines.map((line) => (
          <Line key={line.id} line={line} />
        ))}
        {!lines.length && (
          <p className="log__note">
            {wanted && log.lines.length ? 'No line has this text.' : 'No lines yet.'}
          </p>
        )}
      </LogOutput>
      <div className="log-status">
        <p role="status">
          {status}
          {wanted && ` ${lines.length} of ${log.lines.length} lines have this text.`}
        </p>
        {over
          ? next && <Button onClick={next.open}>{next.label}</Button>
          : reason && <Button onClick={open}>Try again</Button>}
      </div>
    </>
  )
}

const clock = new Intl.DateTimeFormat('en-GB', { timeStyle: 'medium' })

const Line = memo(function Line({ line: { time, text, afterGap } }: { line: LogLine }) {
  return (
    <>
      {afterGap && <p className="log__note">Lines may be missing here.</p>}
      <div className="log__line">
        {time && (
          <time dateTime={time} title={new Date(time).toLocaleString()}>
            {clock.format(new Date(time))}
          </time>
        )}{' '}
        <span>{text}</span>
      </div>
    </>
  )
})
