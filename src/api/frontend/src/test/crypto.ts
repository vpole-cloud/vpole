// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { vi } from 'vitest'

const { createHash, webcrypto } = await vi.importActual<{
  createHash: (algorithm: string) => {
    update: (data: Uint8Array) => { digest: () => Uint8Array }
  }
  webcrypto: Crypto
}>('node:crypto')

function bytes(data: BufferSource) {
  return ArrayBuffer.isView(data)
    ? new Uint8Array(data.buffer, data.byteOffset, data.byteLength)
    : new Uint8Array(data)
}

/**
 * WebCrypto whose SHA-256 digest settles on the microtask queue. Node computes
 * `crypto.subtle.digest` on its thread pool, which fake timers do not advance, so a
 * fake-timer test that waits for a credential fingerprint would depend on host load.
 * Digests are real, so distinct credentials keep distinct fingerprints.
 */
export const immediateWebCrypto = {
  getRandomValues: webcrypto.getRandomValues.bind(webcrypto),
  randomUUID: webcrypto.randomUUID.bind(webcrypto),
  subtle: {
    digest: async (algorithm: AlgorithmIdentifier, data: BufferSource) => {
      const name = typeof algorithm === 'string' ? algorithm : algorithm.name
      if (name.toUpperCase() !== 'SHA-256') throw new Error(`Unsupported test digest ${name}.`)
      const digest = createHash('sha256').update(bytes(data)).digest()
      return digest.buffer.slice(digest.byteOffset, digest.byteOffset + digest.byteLength)
    },
  },
} as unknown as Crypto
