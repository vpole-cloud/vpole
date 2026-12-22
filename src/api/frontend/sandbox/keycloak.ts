// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import keycloak from '../src/test/uiTestKeycloak'

// The fake identity only records a sign-in. Here it has to work, so that "Log out" is not a dead end:
// a reload starts signed in again.
keycloak.login = () => {
  window.location.reload()
  return Promise.resolve()
}

export default keycloak
