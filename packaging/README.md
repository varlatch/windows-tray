# SPIKE: Microsoft Store (MSIX) packaging

Not for merge. This branch checks whether Varlatch for Windows can ship as an
MSIX through the Microsoft Store and still work. The full report went to the
owner; this file keeps what a follow-up needs.

## What is here

- `AppxManifest.xml`: full-trust desktop app (`runFullTrust`), a
  `windows.startupTask` for open-at-login, and the toast activator CLSID the
  app already uses, declared as a packaged COM server.
- `Images/`: the tile and Store logos, made from `src/Varlatch/Assets/VarlatchLogo.png`.
- `scripts/build-msix.ps1`: packs a published folder (what `build.ps1`
  publishes) with `makeappx` from the `Microsoft.Windows.SDK.BuildTools`
  package the app already restores. `-Pfx` signs it for a local test; the
  Store signs what you upload.
- `scripts/build.ps1 -Msix`: also packs each runtime into `dist-msix/`.

## What the test on Windows 11 (build 26300) showed

The v0.4.0 release binaries were packed unchanged, signed with a throwaway
certificate and installed.

| Area | Result |
| --- | --- |
| App starts packaged (self-contained .NET and Windows App SDK) | works |
| Finds the CLI in `%LOCALAPPDATA%\Programs\Varlatch`, reads the real user `PATH` | works |
| CLI processes the app starts | run **outside** the package: their writes to `~\.config`, a new `AppData` folder and `HKCU` landed in the real places |
| Install in Terminal (temp script and `wt.exe`) | works: the terminal found and ran the script |
| Installer calling the app back by path (`--refresh`) | works: it ran with the package identity and reached the running app |
| The app's own files (`settings.json`, `log.txt`, …) | redirected to `%LOCALAPPDATA%\Packages\<family>\LocalCache\Local\Varlatch for Windows` and removed on uninstall |
| Open at login via the `Run` key | **broken**: the value goes into the package's private registry, which Windows ignores, yet the app shows "On" |
| `StartupTask` from the manifest | registered and enabled after the first launch (`State = 2`) |
| Notifications | posted, but under a separate identity `<family>!Robotsson.Varlatch` instead of the package's own app; a click was not tried |
| Uninstall | package, private data and startup entry gone |

## Code changes a Store build needs

1. **Open at login:** when packaged, use `Windows.ApplicationModel.StartupTask`
   (`VarlatchStartup`) instead of the `Run` key, and treat a `StartupTask`
   activation like `--login-start` (no panel).
2. **Notifications:** when packaged, skip the `HKCU` AUMID/CLSID registration and
   `SetCurrentProcessExplicitAppUserModelID`, and call
   `CreateToastNotifier()` with no argument so notifications belong to the
   Store app; keep the manifest's COM activator. Then click-test a button.
3. **Uninstall:** drop `uninstall.ps1` from the package (`build-msix.ps1`
   already does) and any "uninstall" text in the Store build.
4. **Install in Terminal:** declare the CLI dependency at the top of the Store
   description (policy 10.2.4). Prefer `winget install` of the CLI once it
   is in winget; drop the Node.js offer (pre-0.50 CLIs only).
5. **Side by side:** a Store copy and a zip copy can both run (two tray icons,
   two login entries). Have the Store build detect `%LOCALAPPDATA%\Programs\Varlatch for Windows`
   and offer to remove it, and have `install.ps1` refuse when the Store app is installed.
