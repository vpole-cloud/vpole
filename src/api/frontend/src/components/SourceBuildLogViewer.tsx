// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useCallback, useEffect, useRef, useState } from 'react'
import { fetchSourceBuildJob, fetchSourceBuildLogs } from '../api'
import { useApiScope } from '../data/useApiScope'
import { useScopedQuery } from '../data/useScopedQuery'
import { useVisibleRefresh } from '../hooks/useVisibleRefresh'
import { buildTone } from '../modules/web-services/statusTones'
import { useAppServices } from '../shell/AppContext'
import type { SourceBuildJob, SourceBuildLogEntry, SourceBuildLogs } from '../types'
import { Button, EmptyState, Notice, StatusBadge } from '../ui/components'
import { downloadText, logFileName } from '../ui/downloadText'
import { LogOutput } from '../ui/LogOutput'

interface ViewerProps {
  jobId: string
  webServiceId: string
  /** The viewer was opened by a button, on a page about more than this build. */
  onClose?: () => void
}

export function SourceBuildLogViewer(props: ViewerProps) {
  const { api } = useAppServices()
  const { identity } = useApiScope(api)
  return <BuildLogIdentity key={`${identity}:${props.webServiceId}:${props.jobId}`} {...props} />
}

function BuildLogIdentity({ jobId, webServiceId, onClose }: ViewerProps) {
  const { api } = useAppServices()
  const { credential } = useApiScope(api)
  const realtime = [
    { topic: 'source-builds' as const, tenantId: api.tenantId, resourceId: webServiceId },
  ]
  const job = useScopedQuery({
    scope: [api.baseUrl, api.tenantId],
    key: ['source-builds', 'job', webServiceId, jobId],
    load: async (signal) => {
      const job = await fetchSourceBuildJob(api.baseUrl, jobId, credential(), api.tenantId, signal)
      if (job.webServiceId !== webServiceId) throw new Error('This build is of another service.')
      return job
    },
    realtime,
  })
  useVisibleRefresh(!job.resource || !isOver(job.resource), job.refresh, 5000, realtime)
  if (job.resource?.webServiceId === webServiceId)
    return <BuildLog job={job.resource} onClose={onClose} />
  return (
    <section className="panel">
      <div className="panel__header">
        <h2 className="panel__title">Build log</h2>
        {onClose && <Button onClick={onClose}>Close log</Button>}
      </div>
      {job.error || job.resource ? (
        <Notice tone="error">
          This build could not be read.{' '}
          <Button onClick={() => void job.refresh()}>Try again</Button>
        </Notice>
      ) : (
        <EmptyState title="Loading the build…" />
      )}
    </section>
  )
}

const isOver = (job: SourceBuildJob) => ['failed', 'succeeded'].includes(job.state.status)

/** The stored log is not the one that this page began to read, so reading on would show wrong lines. */
class LogChanged extends Error {}

/** One range of the stored log. It has to continue exactly where the last one ended. */
function checkRange(
  page: SourceBuildLogs,
  after: number,
  { id, webServiceId }: Pick<SourceBuildJob, 'id' | 'webServiceId'>,
) {
  let next = after
  const continues = page.entries.every(({ sequence }) => sequence === ++next)
  if (
    page.buildJobId !== id ||
    page.webServiceId !== webServiceId ||
    !continues ||
    page.nextSequence !== next ||
    (page.hasMore && next === after)
  )
    throw new LogChanged('The stored log changed while it was read.')
}

interface ViewState {
  entries: SourceBuildLogEntry[]
  /** The last answer; null before the first one. */
  log: SourceBuildLogs | null
  reading: boolean
  failure: { text: string; restart: boolean } | null
  /** The page dropped lines from the beginning, so that a long log does not slow it down. */
  trimmed: boolean
}
const nothing: ViewState = {
  entries: [],
  log: null,
  reading: true,
  failure: null,
  trimmed: false,
}
const byteLength = (text: string) => new TextEncoder().encode(text).length
const textOf = (entries: readonly SourceBuildLogEntry[]) => entries.map(({ text }) => text).join('')

/**
 * Adds a range. Old lines leave only while the view moves with the new ones: taken away above a reader,
 * they would move what the reader sees. The server bounds a stored log, so keeping all of it is safe.
 */
function withRange(state: ViewState, log: SourceBuildLogs, dropOld: boolean): ViewState {
  const entries = log.captureState === 'Expired' ? [] : [...state.entries, ...log.entries]
  let size = byteLength(textOf(entries))
  let trimmed = state.trimmed
  while (dropOld && (entries.length > 512 || size > 256 * 1024)) {
    size -= byteLength(entries.shift()!.text)
    trimmed = true
  }
  return { entries, log, reading: false, failure: null, trimmed }
}

function useBuildLog(job: SourceBuildJob) {
  const { api } = useAppServices()
  const { baseUrl, tenantId } = api
  const { credential, isCurrent } = useApiScope(api)
  const { id, webServiceId } = job
  const [state, setState] = useState(nothing)
  const [following, setFollowing] = useState(true)
  const lifetime = useRef<AbortController | null>(null)
  const currentRead = useRef<AbortController | null>(null)
  const cursor = useRef(0)
  const viewFollows = useRef(true)

  const readRange = useCallback(
    async (after: number, signal: AbortSignal) => {
      const range = await fetchSourceBuildLogs(
        baseUrl,
        id,
        webServiceId,
        after,
        credential(),
        tenantId,
        signal,
      )
      if (signal.aborted || !isCurrent()) return null
      checkRange(range, after, { id, webServiceId })
      return range
    },
    [baseUrl, tenantId, id, webServiceId, credential, isCurrent],
  )
  const read = useCallback(async () => {
    const owner = lifetime.current
    if (!owner || owner.signal.aborted || currentRead.current) return
    const request = new AbortController()
    currentRead.current = request
    const signal = AbortSignal.any([owner.signal, request.signal])
    setState((value) => ({ ...value, reading: true, failure: null }))
    try {
      const range = await readRange(cursor.current, signal)
      if (!range) return
      cursor.current = range.nextSequence
      const dropOld = viewFollows.current
      setState((value) => withRange(value, range, dropOld))
    } catch (failure) {
      if (!signal.aborted && isCurrent())
        setState((value) => ({
          ...value,
          reading: false,
          failure: {
            text: failure instanceof Error ? failure.message : 'The log could not be read.',
            restart: failure instanceof LogChanged,
          },
        }))
    } finally {
      if (currentRead.current === request) currentRead.current = null
    }
  }, [readRange, isCurrent])
  useEffect(() => {
    const owner = new AbortController()
    lifetime.current = owner
    queueMicrotask(() => void read())
    return () => {
      owner.abort()
      currentRead.current?.abort()
      currentRead.current = null
    }
  }, [read])

  const { log } = state
  const growing =
    !log || log.captureState === 'Open' || (log.captureState === 'Unavailable' && !isOver(job))
  useVisibleRefresh(following && growing && !state.failure, read, 2000)
  useEffect(() => {
    if (following && !state.reading && !state.failure && log?.hasMore)
      queueMicrotask(() => void read())
  }, [following, state.reading, state.failure, log, read])

  return {
    ...state,
    growing,
    following,
    setFollowing,
    onViewFollows: useCallback((follows: boolean) => {
      viewFollows.current = follows
    }, []),
    read,
    /** Reads from the first line again. Without following, only the first range. */
    restart: (follow: boolean) => {
      currentRead.current?.abort()
      currentRead.current = null
      cursor.current = 0
      setFollowing(follow)
      setState(nothing)
      void read()
    },
    /** Every stored line, also those that the page does not hold. Null when the reader left. */
    readAll: async () => {
      const signal = lifetime.current!.signal
      const entries: SourceBuildLogEntry[] = []
      let range: SourceBuildLogs | null
      try {
        do {
          range = await readRange(entries.at(-1)?.sequence ?? 0, signal)
          if (!range) return null
          entries.push(...range.entries)
        } while (range.hasMore)
      } catch (failure) {
        if (signal.aborted) return null
        throw failure
      }
      return textOf(entries)
    },
  }
}

function BuildLog({ job, onClose }: { job: SourceBuildJob; onClose?: () => void }) {
  const { notifications } = useAppServices()
  const build = useBuildLog(job)
  const { entries, log, growing, following, failure } = build
  const [saving, setSaving] = useState(false)
  // Another number makes a new output, which starts at its end or at its beginning.
  const [view, setView] = useState({ number: 0, atEnd: true })
  const heading = useRef<HTMLHeadingElement>(null)
  const opened = useRef(Boolean(onClose))
  useEffect(() => {
    // Only a viewer that a button opened takes the focus; on a page of its own nobody asked for it.
    if (opened.current) heading.current?.focus()
  }, [])
  const show = (atEnd: boolean) => setView(({ number }) => ({ number: number + 1, atEnd }))
  const save = async () => {
    setSaving(true)
    try {
      const text = await build.readAll()
      if (text !== null)
        downloadText(logFileName('build', job.branch, job.commitSha.slice(0, 7)), text)
    } catch {
      notifications.publish('Unable to download the build log.', 'error')
    } finally {
      setSaving(false)
    }
  }
  return (
    <section
      data-testid={`build-log-viewer-${job.id}`}
      className="panel build-log-viewer"
      aria-labelledby={`build-log-${job.id}`}
    >
      <div className="panel__header">
        <h2 className="panel__title" id={`build-log-${job.id}`} ref={heading} tabIndex={-1}>
          Build log
        </h2>
        <div className="row-actions">
          {following && log && growing && (
            <Button onClick={() => build.setFollowing(false)}>Pause</Button>
          )}
          {!following && (growing || log?.hasMore) && (
            <Button
              onClick={() => {
                if (!view.atEnd) show(true)
                build.setFollowing(true)
                void build.read()
              }}
            >
              Continue
            </Button>
          )}
          <Button disabled={saving || !entries.length} onClick={() => void save()}>
            {saving ? 'Reading the whole log…' : 'Download the whole log'}
          </Button>
          {onClose && <Button onClick={onClose}>Close log</Button>}
        </div>
      </div>
      {onClose && (
        // The page of a deployment says this above the log.
        <p className="field__hint">
          Build <code>{job.id}</code>, {job.branch}, commit <code>{job.commitSha.slice(0, 7)}</code>{' '}
          <StatusBadge tone={buildTone(job.state.status)}>{job.state.status}</StatusBadge>
        </p>
      )}
      <LogOutput
        key={view.number}
        label="Build log output"
        startAtEnd={view.atEnd}
        growing={following}
        onFollow={build.onViewFollows}
      >
        {build.trimmed && (
          <p className="log__note">
            Older lines are not kept on this page.{' '}
            <Button
              onClick={() => {
                show(false)
                build.restart(false)
              }}
            >
              Show from the beginning
            </Button>
          </p>
        )}
        {entries.length ? (
          <pre className="log__text">{textOf(entries)}</pre>
        ) : (
          <p className="log__note">No lines yet.</p>
        )}
        {!following && log?.hasMore && (
          <Button disabled={build.reading} onClick={() => void build.read()}>
            Show more lines
          </Button>
        )}
      </LogOutput>
      <div className="log-status">
        <p role="status">{failure ? failure.text : statusOf(log, isOver(job), following)}</p>
        {failure && (
          <Button onClick={() => (failure.restart ? build.restart(true) : void build.read())}>
            {failure.restart ? 'Read it from the beginning' : 'Try again'}
          </Button>
        )}
      </div>
      {log?.truncated && (
        <Notice>
          The build wrote more than vPole stores. Its last lines are missing here and in the
          download.
        </Notice>
      )}
      <p className="field__hint">
        vPole hides the password of its own registry. Other secrets that a build prints stay
        readable.
      </p>
    </section>
  )
}

const day = new Intl.DateTimeFormat('en-GB', { dateStyle: 'long' })

function statusOf(log: SourceBuildLogs | null, over: boolean, following: boolean) {
  if (!log) return 'Reading the log…'
  if (log.captureState === 'Expired') return 'This log is no longer stored.'
  if (!following && log.hasMore) return 'There are more lines.'
  if (!following && log.captureState === 'Open') return 'Paused. New lines appear after Continue.'
  if (log.hasMore) return 'Reading the log…'
  const kept = log.expiresAtUtc
    ? ` It is stored until ${day.format(new Date(log.expiresAtUtc))}.`
    : ''
  switch (log.captureState) {
    case 'Open':
      return 'Following the build.'
    case 'Interrupted':
      return `vPole stopped before the build ended, so the end of this log may be missing.${kept}`
    case 'Unavailable':
      return !over
        ? 'The build has not written anything yet.'
        : log.lastSequence
          ? `vPole could not store the rest of this log.${kept}`
          : 'This build left no log.'
    case 'Completed':
      return log.truncated
        ? `This is what vPole stored of the log.${kept}`
        : `This is the whole log.${kept}`
  }
}
