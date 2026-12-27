// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useIntroductionStart } from '../shell/introductionSteps'
import { Button } from '../ui/components'

/** Offers the introduction until this user finishes or refuses it in this browser. */
export function IntroductionOffer() {
  const introduction = useIntroductionStart()
  if (!introduction?.offered) return null
  return (
    <section className="panel introduction-offer" aria-label="Introduction">
      <div>
        <h2 className="panel__title">New to vPole?</h2>
        <p>See how the console works. A few short steps, nothing is created.</p>
      </div>
      <div className="row-actions">
        <Button variant="primary" aria-haspopup="dialog" onClick={introduction.start}>
          Start
        </Button>
        <Button onClick={introduction.refuse}>Not now</Button>
      </div>
    </section>
  )
}
