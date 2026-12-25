// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

const alphabet = 'ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789'
/** The largest multiple of the alphabet that fits a byte. Greater bytes would favor its first letters. */
const limit = 256 - (256 % alphabet.length)

/** A password of letters and digits, which needs no escaping in an address or a shell. */
export function generatePassword(length = 24) {
  let password = ''
  while (password.length < length)
    for (const byte of crypto.getRandomValues(new Uint8Array(length)))
      if (byte < limit && password.length < length) password += alphabet[byte % alphabet.length]
  return password
}
