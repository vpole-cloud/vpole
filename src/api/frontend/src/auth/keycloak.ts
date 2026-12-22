// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import Keycloak from 'keycloak-js'
import { consoleConfig } from '../config/consoleConfig'

const config = consoleConfig()

const keycloak = new Keycloak({
  url: config.keycloakUrl,
  realm: config.keycloakRealm,
  clientId: config.keycloakClientId,
})

// keycloak-js rejects a second init. StrictMode mounts the provider twice in development, and that
// rejection would look like a failed sign-in, so both mounts share the first start.
const init = keycloak.init.bind(keycloak)
let started: ReturnType<typeof init> | undefined
keycloak.init = (options) => (started ??= init(options))

export default keycloak
