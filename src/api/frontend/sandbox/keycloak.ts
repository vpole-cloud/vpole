// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import keycloak from '../src/test/uiTestKeycloak'

// The sandbox has no identity provider to visit: signing in reloads the page, which starts signed in,
// and signing out goes straight to the page that the provider would return to.
keycloak.login = () => {
  window.location.reload()
  return Promise.resolve()
}
keycloak.logout = (options) => {
  window.location.assign(options?.redirectUri ?? '/')
  return Promise.resolve()
}

export default keycloak
