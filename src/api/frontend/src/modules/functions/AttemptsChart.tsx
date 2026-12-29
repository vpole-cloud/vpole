// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import { Button, DataTable } from '../../ui/components'
import { axisTop, type HourUse } from './model'

const hourText = new Intl.DateTimeFormat(undefined, { hour: '2-digit', minute: '2-digit' })
const dayAndHour = new Intl.DateTimeFormat(undefined, {
  weekday: 'short',
  hour: '2-digit',
  minute: '2-digit',
})
const number = (value: number) => value.toLocaleString('en')

/** The attempts of the last 24 hours, one column for each hour, or the same numbers as a table. */
export function AttemptsChart({ hours }: { hours: readonly HourUse[] }) {
  const [asTable, setAsTable] = useState(false)
  const total = (field: 'succeeded' | 'failed') => hours.reduce((sum, item) => sum + item[field], 0)
  const succeeded = total('succeeded')
  const failed = total('failed')
  const any = succeeded + failed > 0
  return (
    <>
      <div className="panel__header">
        <h2 className="panel__title">Attempts by hour</h2>
        {any && !asTable && (
          <ul className="attempts-legend" aria-label="Colors">
            <li className="attempts-legend__succeeded">Succeeded</li>
            <li className="attempts-legend__failed">Failed</li>
          </ul>
        )}
      </div>
      {!any && <p className="field__hint">There were no attempts in the last 24 hours.</p>}
      {any &&
        (asTable ? (
          <DataTable
            label="Attempts by hour"
            items={[...hours].reverse()}
            itemKey={({ at }) => String(at)}
            columns={[
              { id: 'hour', label: 'Hour from', render: ({ at }) => dayAndHour.format(at) },
              { id: 'succeeded', label: 'Succeeded', render: (item) => number(item.succeeded) },
              { id: 'failed', label: 'Failed', render: (item) => number(item.failed) },
            ]}
          />
        ) : (
          <Columns
            hours={hours}
            label={`${number(succeeded)} succeeded and ${number(failed)} failed attempts in the last 24 hours. The table has the numbers of each hour.`}
          />
        ))}
      {any && (
        <div className="attempts-footer">
          <p className="field__hint">
            One run of a timer can take several attempts. The counts arrive with a small delay, and
            the hours are in your time.
          </p>
          <Button onClick={() => setAsTable(!asTable)}>
            {asTable ? 'Show as a chart' : 'Show as a table'}
          </Button>
        </div>
      )}
    </>
  )
}

function Columns({ hours, label }: { hours: readonly HourUse[]; label: string }) {
  const [pointed, setPointed] = useState<number>()
  const top = axisTop(Math.max(...hours.map(({ succeeded, failed }) => succeeded + failed)))
  const percent = (value: number) => `${(value / top) * 100}%`
  const shown = pointed === undefined ? undefined : hours[pointed]
  return (
    <div className="attempts-chart" role="img" aria-label={label}>
      {[1, 0.5, 0].map((part) => (
        <span key={part} className="attempts-chart__line" style={{ bottom: `${part * 100}%` }}>
          <span>{number(top * part)}</span>
        </span>
      ))}
      <div className="attempts-chart__columns" onPointerLeave={() => setPointed(undefined)}>
        {hours.map(({ at, succeeded, failed }, index) => (
          <div
            key={at}
            className="attempts-chart__column"
            onPointerEnter={() => setPointed(index)}
            onPointerDown={() => setPointed(index)}
          >
            {failed > 0 && (
              <span className="attempts-chart__failed" style={{ height: percent(failed) }} />
            )}
            {succeeded > 0 && (
              <span className="attempts-chart__succeeded" style={{ height: percent(succeeded) }} />
            )}
            {index % 6 === 0 && <span className="attempts-chart__hour">{hourText.format(at)}</span>}
          </div>
        ))}
      </div>
      {shown && (
        <div
          className="attempts-chart__tip"
          style={
            pointed! < 12
              ? { left: `${((pointed! + 1) / 24) * 100}%` }
              : { right: `${((24 - pointed!) / 24) * 100}%` }
          }
        >
          {dayAndHour.format(shown.at)}
          <span>
            <strong>{number(shown.succeeded)}</strong> succeeded
          </span>
          <span>
            <strong>{number(shown.failed)}</strong> failed
          </span>
        </div>
      )}
    </div>
  )
}
