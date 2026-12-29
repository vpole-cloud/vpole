// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { isTechnicalName, technicalNameOf } from '../web-services/newService'

/** vPole makes zones with such labels itself. */
const generatedPrefix = 'pole-generated-'

export const labelRule = 'Use letters, digits and hyphens, with a letter or a digit at both ends.'

/** The draft of a zone with what vPole suggests: a technical name made of the label. */
export function editedZone(draft: { label: string; technicalName: string | null }) {
  const label = draft.label.trim().toLowerCase()
  const technicalName = draft.technicalName ?? technicalNameOf(label)
  return {
    label,
    technicalName,
    labelProblem: !/^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$/.test(label)
      ? `${labelRule} Dots are not allowed.`
      : label.startsWith(generatedPrefix)
        ? `vPole keeps names that start with “${generatedPrefix}” for itself.`
        : '',
    validTechnicalName: isTechnicalName(technicalName),
  }
}
