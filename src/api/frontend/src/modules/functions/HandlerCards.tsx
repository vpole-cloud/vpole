// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useId, useRef, useState, type ReactNode } from 'react'
import { nextPlannedTime } from '../../data/cronSchedule'
import { useNow } from '../../hooks/useNow'
import { Button, Field } from '../../ui/components'
import { ChevronIcon, ClockIcon, GlobeIcon } from '../../ui/icons'
import {
  changedHandler,
  newTrigger,
  readHandler,
  scheduleWords,
  triggerText,
} from './configurationModel'
import type { HandlerFields, Item } from './configurationModel'
import { scheduleText } from './cronText'
import { plannedAt } from './times'

const allMethods = ['GET', 'POST', 'PUT', 'PATCH', 'DELETE', 'HEAD', 'OPTIONS']
const schedules = [
  ['Every 15 minutes', '*/15 * * * *'],
  ['Every hour', '0 * * * *'],
  ['Every day', '0 3 * * *'],
  ['Every week', '0 3 * * 1'],
] as const

/** The handlers of a function, each in a card that opens for changes. */
export function HandlerCards({
  items,
  address,
  limit,
  open,
  problem,
  creating = false,
  problemOf,
  conflicts = {},
  onToggle,
  onChange,
  onAdd,
}: {
  items: Item[]
  /** What the route of a public handler follows. */
  address: string
  /** The calls that one instance takes at the same time, over all handlers. */
  limit: string
  /** The settings of the open cards. */
  open: ReadonlySet<string>
  /** Why these handlers are not enough. */
  problem?: string
  /** The form of a new function, which marks what is required. */
  creating?: boolean
  /** The problem that the page shows at a field now. */
  problemOf: (setting: string, value: string) => string | undefined
  /** The question about a handler that somebody else changed too. */
  conflicts?: Record<string, ReactNode>
  onToggle: (setting: string) => void
  onChange: (setting: string, text: string) => void
  /** Adds a handler, opens its card and returns its setting. */
  onAdd: () => string
}) {
  const [added, setAdded] = useState<string>()
  const add = useRef<HTMLButtonElement>(null)
  const problemId = useId()
  return (
    <>
      {items.length > 0 && (
        <ul className="function-cards">
          {items.map(({ setting, saved, text, changed }) => {
            if (!text) {
              const { name } = readHandler(saved)
              return (
                <li key={setting} className="function-card is-changed">
                  <div className="function-card__removed">
                    <s className="function-text">{name}</s>
                    <Button aria-label={`Keep ${name}`} onClick={() => onChange(setting, saved)}>
                      Keep it
                    </Button>
                  </div>
                  {conflicts[setting]}
                </li>
              )
            }
            const fields = readHandler(text)
            const isOpen = open.has(setting)
            const title = fields.name.trim() || 'New handler'
            return (
              <li key={setting} className={`function-card${changed ? ' is-changed' : ''}`}>
                <details open={isOpen}>
                  <summary
                    onClick={(event) => {
                      // React alone changes `open`: the browser would do it a second time.
                      event.preventDefault()
                      setAdded(undefined)
                      onToggle(setting)
                    }}
                  >
                    <HandlerTitle fields={fields} title={title} />
                    {saved && changed && (
                      <span className="function-card__was">
                        was {wasText(readHandler(saved), fields)}
                      </span>
                    )}
                    <ChevronIcon />
                  </summary>
                  {isOpen && (
                    <HandlerForm
                      fields={fields}
                      title={title}
                      address={address}
                      limit={limit}
                      focus={setting === added}
                      isNew={!saved}
                      creating={creating}
                      wasTimer={Boolean(saved) && readHandler(saved).trigger === 'timer'}
                      problemOf={(field, value) => problemOf(`${setting}.${field}`, value)}
                      onChange={(change) => onChange(setting, changedHandler(saved, text, change))}
                      onRemove={() => {
                        onChange(setting, '')
                        add.current?.focus()
                      }}
                    />
                  )}
                </details>
                {conflicts[setting]}
              </li>
            )
          })}
        </ul>
      )}
      <Button
        ref={add}
        aria-invalid={problem ? true : undefined}
        aria-describedby={problem ? problemId : undefined}
        onClick={() => setAdded(onAdd())}
      >
        Add handler
      </Button>
      {problem && (
        <p className="field-error" id={problemId}>
          {problem}
        </p>
      )}
    </>
  )
}

/** What the handler was, without what stayed the same. */
function wasText(saved: HandlerFields, fields: HandlerFields) {
  const [before, now] = [triggerText(saved), triggerText(fields)]
  return (
    [saved.name !== fields.name && saved.name, before !== now && before]
      .filter(Boolean)
      .join(': ') || 'with other rules'
  )
}

/** The name of a handler and what starts it. */
export function HandlerTitle({ fields, title }: { fields: HandlerFields; title: string }) {
  const isTimer = fields.trigger === 'timer' && fields.cron.trim()
  return (
    <>
      <span className="function-handlers__icon">
        {fields.trigger === 'http' ? <GlobeIcon /> : <ClockIcon />}
      </span>
      <span className="function-card__title">
        <strong className="function-text">{title}</strong>
        <span className="function-text">
          {isTimer ? (
            <>
              Timer, <code>{fields.cron.trim()}</code> {scheduleWords(fields.cron)}
            </>
          ) : (
            triggerText(fields)
          )}
        </span>
      </span>
    </>
  )
}

function HandlerForm({
  fields,
  title,
  address,
  limit,
  focus,
  isNew,
  wasTimer,
  creating,
  problemOf,
  onChange,
  onRemove,
}: {
  fields: HandlerFields
  title: string
  address: string
  limit: string
  /** The reader just added the handler and wants to type its name. */
  focus: boolean
  isNew: boolean
  /** The server has it as a timer, with a schedule and runs of its own. */
  wasTimer: boolean
  creating: boolean
  problemOf: (field: keyof HandlerFields, value: string) => string | undefined
  onChange: (change: Partial<HandlerFields>) => void
  onRemove: () => void
}) {
  const isHttp = fields.trigger === 'http'
  const input = (field: Exclude<keyof HandlerFields, 'methods'>) => {
    const problem = problemOf(field, fields[field])
    return {
      problem: problem && <span className="field-error">{problem}</span>,
      control: {
        className: 'field__control',
        autoComplete: 'off',
        spellCheck: false,
        'aria-invalid': Boolean(problem),
        value: fields[field],
        onChange: (event: { target: { value: string } }) =>
          onChange({ [field]: event.target.value }),
      },
    }
  }
  const name = input('name')
  const route = input('route')
  const concurrency = input('concurrency')
  const methodsProblem = problemOf('methods', 'chosen')
  return (
    <div className="function-card__fields" role="group" aria-label={title}>
      <Field
        label="Handler name"
        required={creating}
        hint={
          wasTimer
            ? 'The same name as in the code. With another name it is a new timer, and the runs until then stay under the old name.'
            : 'The same name as in the code.'
        }
      >
        <input {...name.control} autoFocus={focus} />
        {name.problem}
      </Field>
      <Choices
        label="Trigger"
        hint="The same kind as in the code. Otherwise the release does not start."
        value={fields.trigger}
        choices={[
          ['http', 'HTTP'],
          ['timer', 'Timer'],
        ]}
        onChange={(trigger) => onChange(isNew ? newTrigger(fields, trigger, limit) : { trigger })}
      />
      {isHttp ? (
        <>
          <fieldset className="function-choices">
            <legend>Methods</legend>
            <div>
              {allMethods.map((method) => (
                <label key={method}>
                  <input
                    type="checkbox"
                    aria-invalid={Boolean(methodsProblem)}
                    checked={fields.methods.includes(method)}
                    onChange={({ target }) =>
                      onChange({
                        methods: [
                          ...fields.methods.filter((other) => other !== method),
                          ...(target.checked ? [method] : []),
                        ].sort(),
                      })
                    }
                  />
                  {method}
                </label>
              ))}
            </div>
            {methodsProblem && <p className="field-error">{methodsProblem}</p>}
          </fieldset>
          <Field
            label="Route"
            required={creating}
            note={
              <span className="function-text">
                {fields.exposure === 'Public' ? address : address.replace(/^https?:\/\/[^/]+/, '')}/
                <strong>{fields.route.trim()}</strong>
              </span>
            }
            hint="A name in braces takes any value, as in orders/{id}."
          >
            <input {...route.control} />
            {route.problem}
          </Field>
          <Choices
            label="Access"
            hint={
              fields.exposure === 'Public'
                ? 'Everyone who knows the address can call it. vPole does not check who calls.'
                : 'It does not answer on the public address. The installation decides who can reach it, and vPole does not check who calls.'
            }
            value={fields.exposure}
            choices={[
              ['Public', 'Public'],
              ['Internal', 'Internal'],
            ]}
            onChange={(exposure) => onChange({ exposure })}
          />
        </>
      ) : (
        <TimerFields fields={fields} input={input} creating={creating} onChange={onChange} />
      )}
      <Field
        label={isHttp ? 'Calls at the same time' : 'Runs at the same time'}
        required={creating}
        hint={`In one instance. At most ${limit.trim() || 'the limit'} for the whole function, see ${creating ? 'More settings' : 'Advanced'}.`}
      >
        <input {...concurrency.control} inputMode="numeric" />
        {concurrency.problem}
      </Field>
      <Button onClick={onRemove}>Remove handler</Button>
    </div>
  )
}

function TimerFields({
  fields,
  input,
  creating,
  onChange,
}: {
  fields: HandlerFields
  input: (field: 'cron' | 'attempts' | 'waits') => {
    problem: ReactNode
    control: Record<string, unknown>
  }
  creating: boolean
  onChange: (change: Partial<HandlerFields>) => void
}) {
  const next = nextPlannedTime(fields.cron, useNow())
  const cron = input('cron')
  const attempts = input('attempts')
  const waits = input('waits')
  const [rulesOpen, setRulesOpen] = useState(false)
  // A field with a problem must not stay hidden. The part stays open when the reader corrects it.
  if (!rulesOpen && (attempts.problem || waits.problem)) setRulesOpen(true)
  return (
    <>
      <Field
        label="Cron, UTC"
        required={creating}
        note={
          next !== undefined &&
          `${scheduleText(fields.cron, 'UTC')} Next: ${plannedAt.format(next)}, your time.`
        }
      >
        <input {...cron.control} className="field__control function-cron" />
        {cron.problem}
      </Field>
      <div className="row-actions" role="group" aria-label="Common schedules">
        {schedules.map(([label, value]) => (
          <Button
            key={value}
            aria-pressed={fields.cron.trim() === value}
            onClick={() => onChange({ cron: value })}
          >
            {label}
          </Button>
        ))}
      </div>
      <details open={rulesOpen} className="function-card__rules">
        <summary
          onClick={(event) => {
            event.preventDefault()
            setRulesOpen(!rulesOpen)
          }}
        >
          Overlap, missed runs and retries
        </summary>
        <div className="function-card__fields">
          <Field label="If the previous run is still going">
            <select
              className="field__control"
              value={fields.overlap}
              onChange={({ target }) =>
                onChange({ overlap: target.value as HandlerFields['overlap'] })
              }
            >
              <option value="Forbid">Skip the new run</option>
              <option value="Allow">Start the new run too</option>
            </select>
          </Field>
          <Field label="If a run was missed">
            <select
              className="field__control"
              value={fields.missed}
              onChange={({ target }) =>
                onChange({ missed: target.value as HandlerFields['missed'] })
              }
            >
              <option value="FireOnce">Run once, later</option>
              <option value="Skip">Skip it</option>
            </select>
          </Field>
          <Field label="Attempts" hint="From 1 to 10. A failed run is repeated until the last one.">
            <input {...attempts.control} inputMode="numeric" />
            {attempts.problem}
          </Field>
          <Field
            label="Wait between attempts, s"
            hint="One number for each attempt after the first, such as 30, 60. The last one repeats."
          >
            <input {...waits.control} />
            {waits.problem}
          </Field>
        </div>
      </details>
    </>
  )
}

function Choices<T extends string>({
  label,
  hint,
  value,
  choices,
  onChange,
}: {
  label: string
  hint: string
  value: T
  choices: readonly (readonly [value: T, label: string])[]
  onChange: (value: T) => void
}) {
  const id = useId()
  return (
    <fieldset className="function-choices" aria-describedby={`${id}-hint`}>
      <legend>{label}</legend>
      <div>
        {choices.map(([choice, text]) => (
          <label key={choice} className={choice === value ? 'is-selected' : undefined}>
            <input
              type="radio"
              name={id}
              value={choice}
              checked={choice === value}
              onChange={() => onChange(choice)}
            />
            {text}
          </label>
        ))}
      </div>
      <p id={`${id}-hint`} className="field__hint">
        {hint}
      </p>
    </fieldset>
  )
}
