// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { Notice } from '../../ui/components'
import { isOnlyForApi, type Settings } from './configurationDraft'
import type { CheckFields } from './HealthCheckFields'
import type { WebServiceSpec } from './types'

/** What an instance starts, and as which user. */
export function StartFields({
  spec,
  settings,
  canEdit,
  fields: { text },
}: {
  spec: WebServiceSpec
  settings: Settings
  canEdit: boolean
  fields: Pick<CheckFields, 'text'>
}) {
  const lines = (label: string, name: 'command' | 'args', hint: string) =>
    canEdit && isOnlyForApi(spec[name], settings[name]) ? (
      <p>{label}: a value is empty or has several lines. Only the API changes it.</p>
    ) : (
      text(label, [name], { lines: true, hint })
    )
  return (
    <div className="health-checks">
      <div className="health-check">
        {text('User ID', ['userId'], {
          numeric: true,
          hint: 'A number above 0. Needed when the image names its user. Empty: the user of the image.',
        })}
      </div>
      <div className="field-pair">
        {lines(
          'Command',
          'command',
          'The program, then one argument in each line. There is no shell. Empty: what the image starts.',
        )}
        {lines(
          'Arguments',
          'args',
          'One argument in each line. Empty: the arguments of the image, or none when you set a command.',
        )}
      </div>
      {canEdit && (settings.command.trim() || settings.args.trim()) && (
        <Notice tone="warning" announce={false}>
          Everyone who can see this service can read the command and the arguments. Do not put a
          password in them.
        </Notice>
      )}
    </div>
  )
}
