// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { nextPlannedTime } from '../../data/cronSchedule'
import { useNow } from '../../hooks/useNow'
import { CopyButton } from '../../ui/CopyButton'
import { ClockIcon, GlobeIcon } from '../../ui/icons'
import { cronText } from './cronText'
import type { HandlerUsage, usageByHandler } from './model'
import type { FunctionRelease, HttpTrigger, TimerTrigger } from './types'

/** Every handler of a release: what starts it, and what it did in the last day. */
export function Handlers({
  release,
  live,
  functionRoute,
  publicUrl,
  usage,
}: {
  release: FunctionRelease
  live: boolean
  functionRoute: string
  publicUrl: string | null
  /** Undefined until the counts are read. */
  usage?: ReturnType<typeof usageByHandler>
}) {
  const { handlers } = release.spec
  const uses = (exposure: HttpTrigger['exposure']) =>
    handlers.some(({ trigger }) => trigger.type === 'http' && trigger.exposure === exposure)
  return (
    <>
      {!live && (
        <p className="field__hint">
          These are the handlers of release {release.revisionNumber}. It is not live, so nothing
          starts them now.
        </p>
      )}
      <ul className="function-handlers">
        {handlers.map(({ name, trigger }) => {
          const isHttp = trigger.type === 'http'
          return (
            <li key={name}>
              <span className="function-handlers__icon">
                {isHttp ? <GlobeIcon /> : <ClockIcon />}
              </span>
              <div>
                <strong className="function-text">{name}</strong>
                {isHttp ? (
                  <HttpAddress
                    handler={name}
                    trigger={trigger}
                    // A release that is not live answers nowhere, so its address would mislead.
                    publicUrl={live ? publicUrl : null}
                    functionRoute={functionRoute}
                  />
                ) : (
                  <Schedule trigger={trigger} live={live} />
                )}
              </div>
              {usage && <Usage isHttp={isHttp} usage={usage(name, isHttp ? 'Http' : 'Timer')} />}
            </li>
          )
        })}
      </ul>
      {uses('Public') && !publicUrl && (
        <p className="field__hint">
          Only the path of a public handler is shown, because this installation does not say at
          which address functions answer. A platform administrator can set it.
        </p>
      )}
      {uses('Internal') && (
        <p className="field__hint">
          Internal: the handler does not answer on the public address. The installation decides who
          can reach it, and vPole does not check who calls.
        </p>
      )}
    </>
  )
}

function HttpAddress({
  handler,
  trigger: { methods, route, exposure },
  publicUrl,
  functionRoute,
}: {
  handler: string
  trigger: HttpTrigger
  publicUrl: string | null
  functionRoute: string
}) {
  const path = route.replace(/^\/+/, '')
  const address = exposure === 'Public' && publicUrl ? `${publicUrl}/${path}` : undefined
  return (
    <p className="function-handlers__trigger">
      <span className="function-handlers__methods">{[...methods].sort().join(', ')}</span>{' '}
      {/* Not a link: opening it would call the function. */}
      <span className="function-text">{address ?? `/functions/${functionRoute}/${path}`}</span>
      {address && <CopyButton name={`Address of ${handler}`} value={address} />}
      <span className="function-handlers__exposure">{exposure}</span>
    </p>
  )
}

const plannedAt = new Intl.DateTimeFormat(undefined, {
  weekday: 'short',
  day: 'numeric',
  month: 'short',
  hour: '2-digit',
  minute: '2-digit',
})

function Schedule({ trigger: { cron, timeZone }, live }: { trigger: TimerTrigger; live: boolean }) {
  const now = useNow()
  const words = cronText(cron)
  const next = live && timeZone === 'UTC' ? nextPlannedTime(cron, now) : undefined
  return (
    <p className="function-handlers__trigger">
      <code>{cron}</code>
      <span>
        {!words
          ? `The schedule is in ${timeZone}.`
          : words.includes(':')
            ? `${words} ${timeZone}.`
            : `${words}, in ${timeZone}.`}
        {next !== undefined && (
          <>
            {' '}
            Next: <time dateTime={new Date(next).toISOString()}>{plannedAt.format(next)}</time>,
            your time.
          </>
        )}
      </span>
    </p>
  )
}

const count = (value: number, one: string, many = `${one}s`) =>
  `${value.toLocaleString('en')} ${value === 1 ? one : many}`

function Usage({ isHttp, usage }: { isHttp: boolean; usage: HandlerUsage }) {
  const { invocations, failedAttempts, skipped } = usage
  return (
    <div className="function-handlers__usage">
      <strong>{count(invocations, isHttp ? 'call' : 'run')}</strong>
      {failedAttempts > 0 && <span>{count(failedAttempts, 'failed attempt')}</span>}
      {skipped > 0 && <span>{count(skipped, 'skipped', 'skipped')}</span>}
    </div>
  )
}
