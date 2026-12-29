// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { expect, it } from 'vitest'
import { connectionOf, problemsOf, settingsOf, withSecret, type Connection } from './connection'

const token = { secretId: 'token', key: 'authorization' }
const complete: Connection = {
  endpoint: 'https://otlp.example.net/otlp',
  protocol: 'HttpProtobuf',
  headers: [{ name: 'Authorization', ...token }],
  authority: null,
}
const problems = (changes: Partial<Connection>) =>
  Object.fromEntries(
    Object.entries(problemsOf({ ...complete, ...changes })).filter(([, text]) => text),
  )

it('keeps every kind of settings the same through the form', () => {
  for (const connection of [
    complete,
    { ...complete, authority: { secretId: 'ca', key: 'ca.crt' } },
    { ...complete, protocol: 'Grpc' as const, endpoint: 'https://otlp.example.net:4317' },
  ])
    expect(connectionOf(settingsOf(connection))).toEqual(connection)
})

it('sends no secret to an address without encryption', () => {
  expect(
    settingsOf({
      ...complete,
      endpoint: ' HTTP://collector.example.net:4318 ',
      authority: { secretId: 'ca', key: 'ca.crt' },
    }),
  ).toEqual({
    kind: 'External',
    endpoint: 'HTTP://collector.example.net:4318',
    protocol: 'HttpProtobuf',
    headers: [],
    tls: { mode: 'Insecure' },
  })
})

it('finds nothing wrong with a complete connection', () => {
  expect(problems({})).toEqual({})
  expect(problems({ protocol: 'Grpc', endpoint: 'https://otlp.example.net:4317' })).toEqual({})
  // The fields are not shown for such an address, so nothing in them can be asked for.
  expect(
    problems({
      endpoint: 'http://otlp.example.net',
      headers: [{ name: '', secretId: '', key: '' }],
    }),
  ).toEqual({})
})

it.each([
  ['', 'Enter the address'],
  ['otlp.example.net', 'Enter a whole address'],
  ['ftp://otlp.example.net', 'Enter a whole address'],
  ['https://ada:secret@otlp.example.net', 'Leave the user name and the password out'],
  ['https://otlp.example.net/?token=1', 'Leave out ? and #'],
  ['https://otlp.example.net/#part', 'Leave out ? and #'],
])('explains what is wrong with the address %s', (endpoint, message) => {
  expect(problems({ endpoint }).endpoint).toContain(message)
})

it('refuses a path for gRPC only', () => {
  expect(problems({ protocol: 'Grpc' }).endpoint).toBe(
    'A gRPC address has no path. Remove /otlp or choose HTTP.',
  )
})

it('asks for complete, valid and distinct headers', () => {
  expect(problems({ headers: [{ name: 'X-Key', secretId: 'token', key: '' }] }).headers).toContain(
    'a name, a secret and a key',
  )
  expect(problems({ headers: [{ name: 'X Key', ...token }] }).headers).toContain('spaces')
  expect(
    problems({
      headers: [
        { name: 'X-Key', ...token },
        { name: 'x-key', ...token },
      ],
    }).headers,
  ).toContain('only once')
  expect(problems({ authority: { secretId: 'ca', key: '' } }).authority).toContain('a key')
})

it('puts a new secret where one is missing, and otherwise into a new header', () => {
  const empty = { name: 'X-Key', secretId: '', key: '' }
  expect(withSecret([], token)).toEqual({
    rows: [{ name: 'Authorization', ...token }],
    index: 0,
  })
  expect(withSecret([...complete.headers, empty], token)).toEqual({
    rows: [...complete.headers, { name: 'X-Key', ...token }],
    index: 1,
  })
  expect(withSecret(complete.headers, token)).toEqual({
    rows: [...complete.headers, { name: '', ...token }],
    index: 1,
  })
})
