// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { Choice } from '../../ui/ChoiceCards'

/** What the application does; it decides whether the service has ports. */
export const serviceWork: Choice<'requests' | 'background'>[] = [
  {
    value: 'requests',
    title: 'Answers requests',
    description: 'It listens on a port, so visitors or other resources can reach it.',
  },
  {
    value: 'background',
    title: 'Works in the background',
    description: 'It has no port and no address, for example a queue worker.',
  },
]
