// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { ReactNode } from 'react'

// Line icons on a 24-unit grid. They repeat a visible label, so assistive technology skips them.
const icon = (shape: ReactNode) =>
  function Icon() {
    return (
      <svg
        className="ui-icon"
        viewBox="0 0 24 24"
        fill="none"
        stroke="currentColor"
        strokeWidth="1.75"
        strokeLinecap="round"
        strokeLinejoin="round"
        aria-hidden="true"
        focusable="false"
      >
        {shape}
      </svg>
    )
  }

export const OverviewIcon = icon(
  <>
    <rect x="3.5" y="3.5" width="7" height="9" rx="1.5" />
    <rect x="13.5" y="3.5" width="7" height="5" rx="1.5" />
    <rect x="13.5" y="11.5" width="7" height="9" rx="1.5" />
    <rect x="3.5" y="15.5" width="7" height="5" rx="1.5" />
  </>,
)
export const FolderIcon = icon(
  <path d="M3.5 7a2 2 0 0 1 2-2h4l2 2.5h7a2 2 0 0 1 2 2V17a2 2 0 0 1-2 2h-13a2 2 0 0 1-2-2z" />,
)
export const GlobeIcon = icon(
  <>
    <circle cx="12" cy="12" r="8.5" />
    <path d="M3.5 12h17M12 3.5c2.6 2.4 3.8 5.2 3.8 8.5s-1.2 6.1-3.8 8.5c-2.6-2.4-3.8-5.2-3.8-8.5s1.2-6.1 3.8-8.5z" />
  </>,
)
export const ApplicationIcon = icon(
  <>
    <rect x="3.5" y="4.5" width="17" height="15" rx="2" />
    <path d="M3.5 9h17M7 6.8h.01M9.5 6.8h.01" />
  </>,
)
export const FunctionIcon = icon(<path d="M13 3.5 5.5 13.5h6L11 20.5l7.5-10h-6z" />)
export const ClockIcon = icon(
  <>
    <circle cx="12" cy="12" r="8.5" />
    <path d="M12 7.5V12l3 2" />
  </>,
)
export const KeyIcon = icon(
  <>
    <circle cx="8" cy="15.5" r="4" />
    <path d="m11 12.7 8-8M16 7.5l2.5 2.5M13.5 10l1.8 1.8" />
  </>,
)
export const DatabaseIcon = icon(
  <>
    <ellipse cx="12" cy="6" rx="7.5" ry="2.8" />
    <path d="M4.5 6v12c0 1.5 3.4 2.8 7.5 2.8s7.5-1.3 7.5-2.8V6M4.5 12c0 1.5 3.4 2.8 7.5 2.8s7.5-1.3 7.5-2.8" />
  </>,
)
export const LayersIcon = icon(
  <path d="m12 3.5 8.5 4.6L12 12.7 3.5 8.1zM3.5 12l8.5 4.7 8.5-4.7M3.5 16l8.5 4.7 8.5-4.7" />,
)
export const BucketIcon = icon(
  <>
    <ellipse cx="12" cy="6" rx="8" ry="2.5" />
    <path d="m4 6 2 12.5c.2 1.2 2.8 2 6 2s5.8-.8 6-2L20 6" />
  </>,
)
export const ArchiveIcon = icon(
  <>
    <path d="M4 12a8 8 0 1 1 2.5 5.8M4 12l-1.5-2M4 12l2.3-1.6" />
    <path d="M12 8v4.3l3 1.8" />
  </>,
)
export const PlugIcon = icon(
  <path d="M9 3.5v4.5M15 3.5v4.5M6.5 8h11v3.5a5.5 5.5 0 0 1-11 0zM12 17v3.5" />,
)
export const BranchIcon = icon(
  <>
    <circle cx="6.5" cy="5.5" r="2" />
    <circle cx="6.5" cy="18.5" r="2" />
    <circle cx="17.5" cy="8" r="2" />
    <path d="M6.5 7.5v9M17.5 10c0 4-5 3.5-9.5 5.5" />
  </>,
)
export const PeopleIcon = icon(
  <>
    <circle cx="9" cy="8.5" r="3.5" />
    <path d="M2.5 19.5c.5-3.5 3-5.5 6.5-5.5s6 2 6.5 5.5M15.5 5.3a3.5 3.5 0 0 1 0 6.4M18 14.5c2 .8 3.2 2.5 3.5 5" />
  </>,
)
export const ActivityIcon = icon(<path d="M3 12.5h4l2.5-7 5 13 2.5-6h4" />)
export const DiskIcon = icon(
  <>
    <rect x="3.5" y="13" width="17" height="6.5" rx="1.5" />
    <path d="m4 13.5 2.5-8a1.5 1.5 0 0 1 1.4-1h8.2a1.5 1.5 0 0 1 1.4 1l2.5 8M16.5 16.3h.01M13.5 16.3h.01" />
  </>,
)
export const RecoveryIcon = icon(
  <>
    <path d="M12 3.5 19 6v5.5c0 4.3-2.8 7.5-7 9-4.2-1.5-7-4.7-7-9V6z" />
    <path d="m9 12 2.2 2.2L15.2 10" />
  </>,
)
export const SettingsIcon = icon(
  <>
    <path d="M4 7h9M17 7h3M4 17h3M11 17h9" />
    <circle cx="15" cy="7" r="2" />
    <circle cx="9" cy="17" r="2" />
  </>,
)
export const BookIcon = icon(
  <path d="M12 6.5c-2-1.5-5-2-8.5-2v13c3.5 0 6.5.5 8.5 2 2-1.5 5-2 8.5-2v-13c-3.5 0-6.5.5-8.5 2zM12 6.5v13" />,
)
export const MenuIcon = icon(<path d="M4 7h16M4 12h16M4 17h16" />)
export const CloseIcon = icon(<path d="m6 6 12 12M18 6 6 18" />)
export const SearchIcon = icon(
  <>
    <circle cx="11" cy="11" r="6.5" />
    <path d="m16 16 4.5 4.5" />
  </>,
)
export const ChevronIcon = icon(<path d="m8 10 4 4 4-4" />)
export const CheckIcon = icon(<path d="m5 12.5 4.5 4.5L19 7.5" />)
export const CopyIcon = icon(
  <>
    <rect x="8.5" y="8.5" width="11" height="11" rx="2" />
    <path d="M15.5 8.5v-2a2 2 0 0 0-2-2h-7a2 2 0 0 0-2 2v7a2 2 0 0 0 2 2h2" />
  </>,
)
export const UpdatingIcon = icon(
  <path d="M19.5 12a7.5 7.5 0 0 1-13.4 4.6M4.5 12a7.5 7.5 0 0 1 13.4-4.6M18.2 3.5v4.2H14M5.8 20.5v-4.2H10" />,
)
export const AttentionIcon = icon(
  <>
    <circle cx="12" cy="12" r="8.5" />
    <path d="M12 7.5v5.5M12 16.4h.01" />
  </>,
)
export const TelemetryIcon = icon(<path d="M4.5 19.5v-4M9.5 19.5v-7M14.5 19.5v-10M19.5 19.5v-15" />)
