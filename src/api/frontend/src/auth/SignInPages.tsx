// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { Button } from '../ui/components'
import { EntryPage } from '../ui/EntryPage'
import { restartSignIn } from './signInNavigation'

/**
 * Shown until there is a session. The client never reports that it opened sign-in, so this page always
 * offers the button: the browser can come back here with its Back button or block the redirect.
 */
export const StartingPage = () => (
  <EntryPage title="Opening the console…" sun="up" delayed>
    <p role="status">Checking your session. If nothing happens, select Sign in.</p>
    <Button variant="primary" onClick={restartSignIn}>
      Sign in
    </Button>
  </EntryPage>
)

export const SignInFailedPage = () => (
  <EntryPage title="Sign-in is unavailable" sun="none" error>
    <p>
      The identity provider did not answer or did not complete the sign-in. Try again. If this
      continues, contact your platform administrator.
    </p>
    <Button variant="primary" onClick={restartSignIn}>
      Try again
    </Button>
  </EntryPage>
)

export const SessionEndedPage = () => (
  <EntryPage title="Your session ended" sun="low">
    <p>Sign in to return to the same page. Changes that you did not save are lost.</p>
    <Button variant="primary" onClick={restartSignIn}>
      Sign in
    </Button>
  </EntryPage>
)

/** Does not start the identity client: a session that still exists would sign the user in again. */
export const SignedOutPage = () => (
  <EntryPage title="You are signed out" sun="low">
    <p>Your services keep running.</p>
    <a className="button button--primary" href="/">
      Sign in
    </a>
  </EntryPage>
)
