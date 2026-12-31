// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useCallback, useState } from 'react'
import {
  savedValue,
  useClearOnLeave,
  useWriteOnlyValues,
  type ClearReason,
} from '../secrets/useWriteOnlyValues'
import type { ConnectionInput, ConnectionKind } from './types'

const secret = ['secret']

/**
 * An entered connection. The kubeconfig or the token lives only here, and is forgotten by the same rule as the
 * values of a secret. `cancel` stops a write that is being sent when the form is left.
 */
export function useConnectionDraft(initial: ConnectionKind | '', cancel: () => void) {
  const [kind, setKind] = useState(initial)
  const [serverUrl, setServerUrl] = useState('')
  const [certificate, setCertificate] = useState('')
  const { rows, setRows, filled, cleared, clear, restart } = useWriteOnlyValues(secret)
  const forget = useCallback(
    (reason: ClearReason) => {
      clear(reason)
      if (reason === 'left') cancel()
    },
    [clear, cancel],
  )
  const stillEntered = useClearOnLeave(forget, filled)
  const value = rows[0].value
  const input = (): ConnectionInput | null => {
    switch (kind) {
      case '':
        return null
      case 'InCluster':
        return { kind }
      case 'Kubeconfig':
        return value.trim() ? { kind, kubeconfig: savedValue(value) } : null
      case 'ServiceAccount': {
        const connection = {
          serverUrl: serverUrl.trim(),
          certificateAuthorityData: certificate.replace(/\s/g, ''),
          token: value.trim(),
        }
        return Object.values(connection).every(Boolean) ? { kind, ...connection } : null
      }
    }
  }
  return {
    kind,
    /** What was entered for one kind of connection is no value of another one. */
    choose: (next: ConnectionKind) => {
      setKind(next)
      restart(secret)
    },
    serverUrl,
    setServerUrl,
    certificate,
    setCertificate,
    row: rows[0],
    changeRow: (changes: Partial<(typeof rows)[number]>) => setRows([{ ...rows[0], ...changes }]),
    cleared: cleared === 'away',
    dirty: kind !== initial || filled || Boolean(serverUrl || certificate),
    input,
    stillEntered,
  }
}
