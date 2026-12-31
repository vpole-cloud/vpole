// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState, type ReactNode } from 'react'
import { Notice } from '../../ui/components'
import {
  fitsLines,
  hasOneHealthCheck,
  isOnlyForApi,
  oneCheckForAll,
  probeNames,
  type ProbeKind,
  type ProbeName,
  type SettingName,
  type Settings,
} from './configurationDraft'
import type { WebServiceSpec } from './types'

/** How a page draws one field. Several names are one field for several checks. */
export interface CheckFields {
  text: (
    label: string,
    names: SettingName[],
    options?: { hint?: string; numeric?: boolean; lines?: boolean },
  ) => ReactNode
  select: (
    label: string,
    names: SettingName[],
    options: readonly (readonly [value: string, text: string])[],
    more?: { hint?: string },
  ) => ReactNode
}

const kinds: readonly (readonly [ProbeKind, string])[] = [
  ['http', 'HTTP request'],
  ['tcp', 'TCP connection'],
  ['command', 'Command'],
  ['none', 'No check'],
]
const checks: Record<ProbeName, { label: string; hint: string }> = {
  startup: { label: 'Startup check', hint: 'The other checks wait until it succeeds.' },
  liveness: { label: 'Liveness check', hint: 'An instance that fails it is restarted.' },
  readiness: { label: 'Readiness check', hint: 'An instance is ready while it succeeds.' },
}

/** The checks of an instance: one set of fields, or one for each check when they differ. */
export function HealthCheckFields({
  spec,
  settings,
  canEdit,
  onChange,
  fields: { text, select },
}: {
  spec: WebServiceSpec
  settings: Settings
  canEdit: boolean
  onChange: (change: Partial<Settings>) => void
  fields: CheckFields
}) {
  const [apart, setApart] = useState(false)
  const differ = !hasOneHealthCheck(settings)
  const separate = apart || differ
  // As lines of a field, such a command would become another one in the other checks.
  const cannotCopy =
    differ && settings.readinessKind === 'command' && !fitsLines(spec.probes.readiness?.command)
  const shown = probeNames.filter((probe) => settings[`${probe}Kind`] !== 'none')
  const otherPort = shown
    .filter((probe) => settings[`${probe}Kind`] !== 'command')
    .map((probe) => settings[`${probe}Port`])
    .find((port) => port.trim() !== settings.targetPort.trim())

  const check = (label: string, probes: readonly ProbeName[], hint?: string) => {
    const [probe] = probes
    const kind = settings[`${probe}Kind`]
    const named = (part: 'Kind' | 'Path' | 'Port' | 'Command') =>
      probes.map((item) => `${item}${part}` as const)
    const onlyApi = probes.some((item) =>
      isOnlyForApi(spec.probes[item]?.command, settings[`${item}Command`]),
    )
    return (
      <div className="health-check" key={label}>
        {select(label, named('Kind'), kinds, { hint })}
        {kind === 'http' && text(separate ? `${label} path` : 'Path', named('Path'))}
        {(kind === 'http' || kind === 'tcp') &&
          text(separate ? `${label} port` : 'Port', named('Port'), { numeric: true })}
        {kind === 'command' &&
          (onlyApi ? (
            <p className="health-check__wide">
              An argument of this command is empty or has several lines. Only the API changes it.
            </p>
          ) : (
            text(separate ? `${label} command` : 'Command', named('Command'), {
              lines: true,
              hint: 'The program, then one argument in each line. There is no shell.',
            })
          ))}
      </div>
    )
  }

  return (
    <div className="health-checks">
      {canEdit && (
        <label className="settings-check">
          <input
            type="checkbox"
            checked={separate}
            disabled={cannotCopy}
            onChange={(event) => {
              setApart(event.target.checked)
              if (!event.target.checked) onChange(oneCheckForAll(settings, spec))
            }}
          />
          Different checks for startup, liveness and readiness
        </label>
      )}
      {canEdit && cannotCopy && (
        <p className="health-check__wide">
          The readiness command cannot be used for all checks here, because an argument is empty or
          has several lines. Only the API can do that.
        </p>
      )}
      {separate
        ? probeNames.map((probe) => check(checks[probe].label, [probe], checks[probe].hint))
        : check('Check', ['readiness', 'liveness', 'startup'])}
      {settings.readinessKind === 'none' && (
        <Notice announce={false}>
          Without a {separate ? 'readiness ' : ''}check, an instance counts as ready after it has
          run for 10 seconds. vPole cannot know whether the application works.
        </Notice>
      )}
      {canEdit && shown.some((probe) => settings[`${probe}Kind`] === 'command') && (
        <Notice tone="warning" announce={false}>
          Everyone who can see this service can read the command. Do not put a password in it.
        </Notice>
      )}
      {settings.listens && otherPort !== undefined && settings.targetPort && (
        <Notice tone="warning">
          The health check uses port {otherPort || 'none'}, and visitors reach port{' '}
          {settings.targetPort}. The application has to listen on both.
        </Notice>
      )}
    </div>
  )
}
