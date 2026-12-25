// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

const center = 720
/** The top and bottom of each row of the field. */
const rows = [
  [318, 364],
  [374, 432],
  [444, 518],
  [532, 626],
  [642, 760],
]
const columnsPerSide = 8

/** Where the edge of a column lies at a height; all edges meet above the horizon. */
const edge = (column: number, y: number) => (center + column * (y + 112) * 0.2508).toFixed(1)
const gap = 0.054
const field = rows
  .flatMap(([top, bottom]) =>
    Array.from({ length: columnsPerSide * 2 }, (_, index) => {
      const left = index - columnsPerSide + gap
      const right = index - columnsPerSide + 1 - gap
      return `M${edge(left, top)} ${top}H${edge(right, top)}L${edge(right, bottom)} ${bottom}H${edge(left, bottom)}Z`
    }),
  )
  .join('')

export type Sun = 'up' | 'low' | 'none'

/**
 * The field and the sun of the logo as the background of its positioned parent. The sun stands over a
 * teal field when it is up and over a dark one otherwise. It is only decoration, so the text beside it
 * must say everything that it shows.
 */
export function FieldScene({ sun }: { sun: Sun }) {
  return (
    <svg
      className={`field-scene field-scene--${sun}`}
      viewBox="0 0 1440 760"
      preserveAspectRatio="xMidYMax slice"
      aria-hidden="true"
      focusable="false"
    >
      {sun !== 'none' && (
        <circle className="field-scene__sun" cx={center} cy={sun === 'up' ? 230 : 320} r="92" />
      )}
      <rect className="field-scene__ground" y="300" width="1440" height="460" />
      <path className="field-scene__horizon" d="M40 304C420 286 1020 286 1400 304Z" />
      <path className="field-scene__field" d={field} />
    </svg>
  )
}
