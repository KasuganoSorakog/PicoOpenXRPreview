# Changelog

All notable changes to this package will be documented in this file.

## [1.0.0] - 2026-12-26

### Added
- Extracted `PicoOpenXRPreview` as a standalone Unity Package Manager (UPM) package (`com.sora.picoopenxrpreview`).
- Added support for newer PICO Developer Center (PDC) key=value device connection log format (`Device connected/disconnected deviceId=... connectionType=`).
- Added `SafeGetDirectoryName` guard to prevent `ArgumentException: Invalid path` when runtime manifest path is empty or unresolved.
- Included EditMode unit tests covering PDC log parsing and missing manifest path handling.
