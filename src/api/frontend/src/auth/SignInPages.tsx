// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { ReactNode } from 'react'
import { Button } from '../ui/components'
import { restartSignIn } from './signInNavigation'

/** A page shown instead of the console while there is no session. */
function SignInPage({
  title,
  error = false,
  children,
}: {
  title: string
  error?: boolean
  children?: ReactNode
}) {
  return (
    <main className="sign-in-page" aria-label="Sign-in">
      <section className="panel sign-in-page__panel" role={error ? 'alert' : undefined}>
        <h1 className="panel__title">{title}</h1>
        {children}
      </section>
    </main>
  )
}

export const StartingPage = () => (
  <SignInPage title="Starting the console…">
    <p role="status">Checking your session.</p>
  </SignInPage>
)

/** Stays visible only when the browser returns here with its Back button or blocks the redirect. */
export const RedirectingPage = () => (
  <SignInPage title="Opening sign-in…">
    <p>If the sign-in page does not open, select Sign in.</p>
    <Button variant="primary" onClick={restartSignIn}>
      Sign in
    </Button>
  </SignInPage>
)

export const SignInFailedPage = () => (
  <SignInPage title="Sign-in is unavailable" error>
    <p>
      The identity provider did not answer or did not complete the sign-in. Try again. If the
      problem continues, contact your platform administrator.
    </p>
    <Button variant="primary" onClick={restartSignIn}>
      Try again
    </Button>
  </SignInPage>
)

export const SessionEndedPage = () => (
  <SignInPage title="Your session ended">
    <p>Sign in to return to this page. Changes that you did not save are lost.</p>
    <Button variant="primary" onClick={restartSignIn}>
      Sign in
    </Button>
  </SignInPage>
)

/** Does not start the identity client: a session that still exists would sign the user in again. */
export const SignedOutPage = () => (
  <SignInPage title="You are signed out">
    <a className="button button--primary" href="/">
      Sign in
    </a>
  </SignInPage>
)
