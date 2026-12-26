// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useCallback, useEffect, useRef, useState } from 'react'
import { readResourceRuntimeLogs, RuntimeLogUnavailableError } from '../../api'
import { useApiScope } from '../../data/useApiScope'
import { isPageVisible, usePageVisible } from '../../realtime/usePageVisible'
import { useAppServices } from '../../shell/AppContext'
import { completed, noLines, reconnected, withOutput, type LiveLogLines } from './liveLogLines'

/** How many of the last lines each connection asks for; the most that the server allows. */
const tailLines = 500
/** A connection that filled the limit of the server faster than this is not followed any further. */
const shortestRenewal = 10000

export interface LogSource {
  deploymentId: string
  revision: number
  instanceUid: string
  container: string
  /** The output before the last restart. It has an end, so there is nothing to follow. */
  previous: boolean
  /** Changes when the deployment or the container changes, so a stream that ended can have more to say. */
  state: string
}

type Phase =
  | { kind: 'open' }
  | { kind: 'paused' }
  /** The server closed the stream after its time while nobody looked. */
  | { kind: 'resting' }
  /** Opens again when `state` of the source changes. */
  | { kind: 'waiting'; reason: string; state: string }
  | { kind: 'stopped'; reason: string }
  /** `cut` when the server ended a finished output before its end; another read would end there too. */
  | { kind: 'complete'; cut: boolean }

/** These end a stream although the same container can write again. */
const temporary = new Set(['Superseded', 'StreamEnded', 'LogsUnavailable'])

/**
 * Follows the output of one container. The server allows only a few streams at once and closes each after
 * two minutes, so a pause closes it, and an open one is renewed while somebody looks at the page.
 * Render with another `key` for another container.
 */
export function useLiveLog(source: LogSource) {
  const { api } = useAppServices()
  const { baseUrl, tenantId } = api
  const { credential, isCurrent } = useApiScope(api)
  const visible = usePageVisible()
  const [log, setLog] = useState<LiveLogLines>(noLines)
  const [phase, setPhase] = useState<Phase>({ kind: 'open' })
  const [attempt, setAttempt] = useState(0)
  const [openedAttempt, setOpenedAttempt] = useState<string>()
  const { deploymentId, revision, instanceUid, container, previous, state } = source
  const connection = `${attempt}:${revision}`
  const latestState = useRef(state)
  useEffect(() => {
    latestState.current = state
  }, [state])

  const open = useCallback(() => {
    setAttempt((value) => value + 1)
    setPhase({ kind: 'open' })
  }, [])
  if (
    (phase.kind === 'resting' && visible) ||
    (phase.kind === 'waiting' && phase.state !== state)
  ) {
    setAttempt(attempt + 1)
    setPhase({ kind: 'open' })
  }

  const wanted = phase.kind === 'open'
  useEffect(() => {
    if (!wanted) return
    const owner = new AbortController()
    const started = Date.now()
    let waiting = ''
    let timer: number | undefined
    // Many small parts arrive at once, and the page is drawn for them together.
    const show = () => {
      window.clearTimeout(timer)
      timer = undefined
      const output = waiting
      waiting = ''
      if (output && isCurrent()) setLog((value) => withOutput(value, output))
    }
    const ended = (reason: string) => {
      show()
      if (previous && ['EndOfWindow', 'OutputLimit', 'LifetimeLimit'].includes(reason)) {
        setLog(completed)
        setPhase({ kind: 'complete', cut: reason !== 'EndOfWindow' })
      } else if (
        reason === 'LifetimeLimit' ||
        (reason === 'OutputLimit' && Date.now() - started > shortestRenewal)
      ) {
        if (isPageVisible()) setAttempt((value) => value + 1)
        else setPhase({ kind: 'resting' })
      } else if (temporary.has(reason)) {
        if (reason === 'StreamEnded') setLog(completed)
        setPhase({ kind: 'waiting', reason, state: latestState.current })
      } else setPhase({ kind: 'stopped', reason })
    }
    const read = async () => {
      try {
        await readResourceRuntimeLogs(
          baseUrl,
          deploymentId,
          {
            instanceUid,
            container,
            expectedRevision: revision,
            follow: !previous,
            previous,
            tailLines,
          },
          (frame) => {
            if (owner.signal.aborted || !isCurrent()) return
            if (frame.kind === 'Opened') {
              setLog(reconnected)
              setOpenedAttempt(connection)
            } else if (frame.kind === 'Output') {
              waiting += frame.text
              timer ??= window.setTimeout(show, 100)
            } else ended(frame.reason!)
          },
          credential(),
          tenantId,
          owner.signal,
        )
      } catch (failure) {
        if (owner.signal.aborted || !isCurrent()) return
        ended(failure instanceof RuntimeLogUnavailableError ? failure.reason : 'Interrupted')
      }
    }
    void read()
    return () => {
      owner.abort()
      show()
    }
  }, [
    wanted,
    connection,
    baseUrl,
    tenantId,
    credential,
    isCurrent,
    deploymentId,
    revision,
    instanceUid,
    container,
    previous,
  ])

  return {
    log,
    phase,
    /** The server answered this connection, so new lines appear by themselves. */
    connected: wanted && openedAttempt === connection,
    pause: useCallback(() => setPhase({ kind: 'paused' }), []),
    open,
  }
}
