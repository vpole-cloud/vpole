// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { Button, Notice } from '../../ui/components'
import { CopyFact } from '../../ui/CopyButton'
import type { RevealedKey } from './useRevealedKey'

/** Shows and hides the key. It stays one button, so the focus stays on it. */
export function KeyButton({ revealed: { values, busy, show, hide } }: { revealed: RevealedKey }) {
  return (
    <Button
      variant={values ? 'default' : 'primary'}
      disabled={!values && busy}
      onClick={values ? hide : show}
    >
      {busy ? 'Loading…' : values ? 'Hide credentials' : 'Show credentials'}
    </Button>
  )
}

/** The shown values as items of a list of facts. */
export function KeyFacts({ revealed: { values } }: { revealed: RevealedKey }) {
  return (
    values && (
      <>
        <CopyFact name="Access key" value={values.accessKey} />
        <CopyFact name="Secret key" value={values.secretKey} />
      </>
    )
  )
}

export function KeyNote({ revealed: { values, failed } }: { revealed: RevealedKey }) {
  return (
    <>
      {failed && <Notice tone="error">Unable to retrieve credentials.</Notice>}
      {values && (
        <p className="field__hint">
          The credentials disappear when you leave this page or the browser window. The activity
          records that you saw them.
        </p>
      )}
    </>
  )
}
