// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

export const signedOutPath = '/signed-out'

/**
 * Loads the current URL again, which starts sign-in and returns here. A new document also checks that
 * the identity provider answers, so an outage ends in the console's own error page.
 */
export const restartSignIn = () => window.location.reload()
