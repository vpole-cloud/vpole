// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useAppServices } from '../../shell/AppContext'
import { secretType } from '../secrets/pages'
import type { SecretChoices } from './useSecretChoices'

/** A link to a secret, or what is known about one that the reader may not see. */
export function SecretName({ id, secrets }: { id: string; secrets: SecretChoices }) {
  const { navigation } = useAppServices()
  const name = secrets.nameOf(id)
  if (name)
    return (
      <a href={navigation.resourceHref({ resourceTypeId: secretType, resourceId: id })}>{name}</a>
    )
  return secrets.loading ? 'a secret' : 'a secret that you cannot see'
}
