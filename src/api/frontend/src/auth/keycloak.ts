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

export default keycloak
