// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// Console settings of a deployed console. The vpole-console image replaces this file at start-up
// with values from its VPOLE_* environment variables. In development it stays empty, and the
// build-time VITE_* variables apply.
window.__VPOLE_CONFIG__ = window.__VPOLE_CONFIG__ || {}
