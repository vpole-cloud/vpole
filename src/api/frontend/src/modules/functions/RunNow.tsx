// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useEffect, useId, useLayoutEffect, useRef, useState } from 'react'
import { useApiScope } from '../../data/useApiScope'
import { useScopedMutation } from '../../hooks/useScopedMutation'
import { useAppServices } from '../../shell/AppContext'
import { Button, ConfirmationDialog } from '../../ui/components'
import { runFunctionTimer } from './api'
import { attemptsText, isAnswerLost, startRefusal } from './startModel'
import type { FunctionApp, TimerTrigger } from './types'

/** Starts one timer of the live release after a question. */
export function RunNow({
  app,
  handler,
  trigger,
  release,
  blocked,
  onAccepted,
  onRefused,
  onClose,
}: {
  app: FunctionApp
  handler: string
  trigger: TimerTrigger
  /** The number of the live release; undefined when none is live. */
  release?: number
  /** Why it cannot be started now. */
  blocked?: string
  onAccepted: (runId: string) => Promise<void>
  /** Nothing was accepted. After a lost answer the run can have started. */
  onRefused: (answerLost: boolean) => Promise<unknown>
  /** The reader closed the question, so they have read the answer. */
  onClose: () => void
}) {
  const { api } = useAppServices()
  const { credential, identity } = useApiScope(api)
  const mutation = useScopedMutation(`${identity}:${app.id}:${handler}`)
  const [asked, setAsked] = useState(false)
  // One key means one run, so a press after a lost answer repeats it, also when the question was closed in between.
  const key = useRef<string>(undefined)
  const place = useRef<HTMLDivElement>(null)
  const button = useRef<HTMLButtonElement>(null)
  const wasAsked = useRef(false)
  const off = release === undefined || Boolean(blocked)
  useEffect(() => {
    // A closed question gives the focus back to its button, which can be off by then.
    if (wasAsked.current && !asked && document.activeElement === document.body)
      place.current?.focus()
    wasAsked.current = asked
  }, [asked])
  useLayoutEffect(() => {
    // A button that goes off loses the focus, and the next Tab would start at the top of the page.
    if (off && document.activeElement === button.current) place.current?.focus()
  }, [off])
  const reason = useId()
  const refusal = startRefusal(mutation.error)
  const close = () => {
    setAsked(false)
    onClose()
    if (!isAnswerLost(mutation.error)) mutation.cancel()
  }
  const start = async () => {
    key.current ??= crypto.randomUUID()
    try {
      await mutation.run(
        (signal) =>
          runFunctionTimer(
            api.baseUrl,
            app,
            handler,
            key.current!,
            credential(),
            api.tenantId,
            signal,
          ),
        async ({ invocationId }) => {
          key.current = undefined
          setAsked(false)
          await onAccepted(invocationId)
        },
      )
    } catch (error) {
      if (!isAnswerLost(error)) key.current = undefined
      await onRefused(isAnswerLost(error))
    }
  }
  return (
    <div className="function-handlers__run" ref={place} tabIndex={-1}>
      <Button
        ref={button}
        aria-label={`Run now: ${handler}`}
        aria-describedby={blocked ? reason : undefined}
        disabled={off}
        onClick={() => setAsked(true)}
      >
        Run now
      </Button>
      {blocked && (
        <p className="field__hint function-note" id={reason}>
          {blocked}
        </p>
      )}
      {asked && (
        <ConfirmationDialog
          title={`Run ${handler} now?`}
          confirmLabel="Run now"
          confirmVariant="primary"
          busy={mutation.busy}
          confirmDisabled={refusal?.final}
          failure={refusal?.text}
          onCancel={close}
          onConfirm={() => void start()}
        >
          <p>
            {release === undefined ? 'The live release' : `Release ${release}`} runs this handler
            once. Whatever its code does, such as sending mail or changing data, happens now.
          </p>
          <ul className="function-facts">
            <li>
              The schedule does not change.{' '}
              {trigger.concurrencyPolicy === 'Forbid'
                ? 'Planned runs are skipped until this run has ended.'
                : 'Planned runs still start, also beside this one.'}
            </li>
            <li>{attemptsText(trigger.retry)}</li>
            <li>If the function cannot start, the run waits and starts when it can.</li>
          </ul>
        </ConfirmationDialog>
      )}
    </div>
  )
}
