// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useAppServices } from '../shell/AppContext'
import { CopyIcon } from './icons'

/** Copies one value. `name` says what it is, such as "Host". */
export function CopyButton({ name, value }: { name: string; value: string }) {
  const { notifications } = useAppServices()
  const label = `Copy ${name.toLowerCase()}`
  const failed = () => notifications.publish(`Unable to copy the ${name.toLowerCase()}.`, 'error')
  return (
    <button
      type="button"
      className="copy-button"
      aria-label={label}
      title={label}
      onClick={() => {
        if (!navigator.clipboard) return failed()
        navigator.clipboard
          .writeText(value)
          .then(() => notifications.publish(`${name} copied.`), failed)
      }}
    >
      <CopyIcon />
    </button>
  )
}

/** A value of a list of facts that the reader takes elsewhere. */
export function CopyFact({
  name,
  value,
  wide = false,
}: {
  name: string
  value: string
  /** Takes the whole row, for a long value. */
  wide?: boolean
}) {
  return (
    <div className={wide ? 'copy-fact--wide' : undefined}>
      <dt>{name}</dt>
      <dd className="copy-fact">
        <code>{value}</code>
        <CopyButton name={name} value={value} />
      </dd>
    </div>
  )
}
