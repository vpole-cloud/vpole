// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

/** The sun over a field, simplified for small sizes and for a navy background. The name stands beside it. */
export function LogoMark() {
  return (
    <svg className="ui-mark" viewBox="3 4 26 24" aria-hidden="true" focusable="false">
      <g className="ui-mark__sun">
        <circle cx="16" cy="10" r="5" />
        <rect x="4" y="17" width="24" height="2.2" rx="1.1" />
      </g>
      <path
        className="ui-mark__field"
        d="M8 21.4h4.6L11 27H4.6zM14 21.4h4l.9 5.6h-5.8zM19.4 21.4H24l3.4 5.6H21z"
      />
    </svg>
  )
}
