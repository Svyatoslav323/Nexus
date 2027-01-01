# NEXUS automatic updates

## What changed

- Startup update checks still use the latest stable GitHub Release.
- Manual update checks in Settings use the same install flow.
- The installer is downloaded to a temporary file and checked for a Windows executable signature (`MZ`).
- A detached Windows PowerShell helper waits for the running NEXUS process to exit.
- The helper backs up the installed application folder, runs the Inno Setup installer silently, and starts NEXUS again.
- If installation fails or the new process exits during its first six seconds, the helper attempts to restore the previous application files.
- User data, repositories, settings, plugins, and themes are stored under `%LOCALAPPDATA%\NEXUS`, outside the install directory, and are not replaced by the installer.

## Publishing updates

The GitHub Actions workflow now publishes a GitHub Release only when a push is made to `production`, and only after the Windows build and test job succeed.

The release must contain an `.exe` asset whose name includes `setup` or `installer`; the current Inno Setup output `NEXUS-Setup-<version>.exe` matches this rule.

For release `v2.0.3`, the app is built with version `2.0.3`. Users running an older version will see the update at startup or when they manually check in Settings.

## Important

- The updater is a detached PowerShell helper rather than a separate `Updater.exe`; this avoids shipping another executable.
- This project archive was updated, but a .NET build could not be run in this environment because the .NET SDK is unavailable here. Run the GitHub Actions workflow to perform the actual Windows build and tests.
