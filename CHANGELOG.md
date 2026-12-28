# Changelog

## [Unreleased]

## [0.4.0-beta.1] - 2026-12-28

### Added

- Bundled runtime preparation for Node.js, uv, Python, Windows-MCP and Playwright MCP.
- Optional daily GitHub release checks and a manual check in Settings.
- Current compact-bar and Settings screenshots.

### Changed

- Packaged builds use the bundled MCP runtimes.
- Release packaging produces installer, portable and source archives with SHA-256 checksums.

### Fixed

- Window-scoped live voice can start without the desktop-only MCP delegate.
- Live startup errors provide guidance for selecting a target window.
