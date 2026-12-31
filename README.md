<p align="center">
  <img src="assets/app-icon-256.png" width="96" alt="">
</p>

<h1 align="center">Varlatch for Windows</h1>

<p align="center">
  Your <a href="https://github.com/varlatch/varlatch">Varlatch</a> sessions in the Windows notification area:
  which servers you are signed in to, when each credential expires,
  and one-click sign-in, renewal, and sign-out.
</p>

<p align="center">
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-Apache--2.0-blue" alt="License: Apache-2.0"></a>
  <a href="https://github.com/varlatch/windows-tray/releases/latest"><img src="https://img.shields.io/github/v/release/varlatch/windows-tray?label=release" alt="Latest release"></a>
</p>

<p align="center">
  <img src="assets/screenshot.png" width="376" alt="The Varlatch panel above the notification area: two servers, one with 5h 41m left and one expiring with 1h 11m left, both verified, with Renew buttons, Verify and Dashboard at the top, and the CLI version at the bottom">
</p>

In PowerShell:

```powershell
irm https://github.com/varlatch/windows-tray/releases/latest/download/install.ps1 | iex
```

Everything it shows comes from `varlatch status --json`, which reads local
files only; see [Install](#install).

## What it shows

The Varlatch mark in the notification area, in the taskbar's own
monochrome (white on a dark taskbar, near-black on a light one), with a
small badge when something needs attention:

- **no badge:** every session is live
- **amber:** less than 20% of a credential's lifetime remains
- **red:** signed out, a credential has expired, or the CLI cannot be used
  (the mark is dimmed then)

A click opens a panel above the icon with one row per server and a live
countdown ("Logged in, 3h 12m left"), or what stands in the way: no CLI,
no Node.js for it to run on, a CLI too old for `varlatch status`, or its
error. Hovering the icon shows the same in a tooltip; a right click has
**Open Varlatch**, **Verify sessions**, **Settings**, and **Quit Varlatch**.

Each session has **Renew** (or **Log in** once expired) and **⋯** with **Open
dashboard**, **Copy address**, and **Log out**; a right click on the row
opens the same menu. Above them, **Verify** checks every stored credential
with its server (`varlatch status --probe`) and puts the result on its row,
and **Dashboard** opens your server in the browser. The panel closes when
you click elsewhere or press Esc.

After logout, including from the terminal, the panel keeps a dimmed row
for each server it has seen. Choose **Log in**, **Other device** when
supported, or **Forget** to remove the address. Right-clicking the row
offers the same actions. Right-clicking the tray icon also offers **Log in**
for each logged-out server. These rows survive restarts, follow the
localhost setting and do not affect the icon or trigger expiry alerts.

Windows 11 keeps a new app's icon in the overflow menu (**^** by the
clock), and an app cannot pin itself there. While Varlatch's icon is in
that menu, the panel says how to keep it in view: drag it onto the
taskbar, or turn it on under **Settings > Personalization > Taskbar >
Other system tray icons** (**Taskbar settings** opens that page).

Signing in needs no terminal window. The app runs `varlatch login`, opens
the sign-in page in your default browser for the passkey prompt, and while
it waits the panel shows "Signing in to …" with **Open link**, for when the
page opened in the wrong browser, and **Cancel**. The result arrives as a
notification. Renewing is signing in again: the CLI revokes the credential
it replaces only after the new one is verified and saved, so a cancelled or
failed sign-in never signs you out. Quitting the app cancels a sign-in it
started, and so does the app ending in any other way: every CLI process it
starts runs in a job object that Windows closes with it. A browser that
`varlatch browser open` starts is started outside that job, so it stays
open when the app quits.

## Open links in a browser profile

If you keep work and personal browser profiles apart, the passkey you need
may be in another profile than the one Windows opens. With a Varlatch CLI
that has `varlatch browser` (Chrome, Chromium, Edge and Brave), you choose
which browser and profile opens each server's links. The choice lives in
the CLI, so `varlatch login` in a terminal uses it too.

Each server's row shows the picture of the profile its links open in (the
account picture, or a coloured circle with the profile's first letter; a
globe for the system's default browser). Click it to choose: **Inherit
default**, **System default**, the profiles already in use, or **All
profiles…**, which lists every profile with its browser, name, account and
directory, with a filter. **Open in an app window** opens the server's own
pages (the dashboard and the sign-in page) in a window without tabs; a
small window mark on the picture shows it is on. The picture in the
panel's header is the default choice: for release notes and for servers
without a choice of their own.

**Hide** leaves a profile out of the full list (**Show hidden** brings it
back). Hiding only tidies this app's list: it never changes where links
open, and a profile in use always shows. The app keeps the hidden profiles
as browser and directory pairs in `hidden-profiles.json` in its state
directory, and forgets one once the CLI lists that browser without it.

The dashboard, sign-in links and release notes open through
`varlatch browser open`, which gets the link on its standard input, never
on a command line. If the chosen browser or profile cannot be used, the
link opens in the default browser and a notification says why. While a
browser sign-in waits, **Open in default browser** opens its page in the
system's default browser once. With a CLI that has no `browser` command,
none of this shows and links open in the default browser as before.

## First run

Without the `varlatch` CLI, the panel explains what it is for and offers
**Install in Terminal**. That opens a terminal that asks for your server's
address, so it can install the CLI version that server runs (press Enter
for the latest release). Releases from 0.50 ship `varlatch.exe`, a
standalone program that needs no Node.js; releases before 0.50 ship
`varlatch.cjs`, which runs on Node.js 22 or newer (when that is missing,
the terminal offers to install it with winget, `OpenJS.NodeJS.LTS`). The
script downloads over HTTPS from GitHub, checks the file's SHA-256 against
`SHA256SUMS`, verifies the Sigstore signature independently when
[cosign](https://docs.sigstore.dev/cosign/) is installed (and without
cosign, `varlatch.exe` runs its own `verify-release` bootstrap check, not
an independent check), checks the version it reports, shows what it
checked, installs only once you confirm, and offers the first sign-in,
which the panel then shows:

```text
%LOCALAPPDATA%\Programs\Varlatch\varlatch.exe   the CLI (0.50 and later)
%LOCALAPPDATA%\Programs\Varlatch\varlatch.cjs   the CLI (before 0.50)
%LOCALAPPDATA%\Programs\Varlatch\varlatch.cmd   runs varlatch.cjs with Node.js
```

It also puts that directory on your user `PATH`, so `varlatch` works in new
terminals, as the Varlatch docs install it on Windows.

With a release `varlatch.cjs` CLI and no Node.js 22 or newer, the panel
offers to install Node.js with winget in a terminal (or links to
nodejs.org without winget), and once a 0.50 or newer release is known,
also offers **Update the CLI** to move to `varlatch.exe` without Node.js.

With the CLI but no server known yet, the panel asks for the server's
address (`varlatch.example.com`; `https://` is added when no scheme is
given), and **Connect** starts the browser sign-in. **Add server** below
the server list opens the same form, even when logged out.

## Sign in from another device

<p align="center">
  <img src="assets/screenshot-device.png" width="376" alt="Signing in from another device: the panel shows the address vl.example.com/device, the code BCDF-GHJK, how long the code lasts, and a QR code of the address, with Copy code, Open link, and Cancel">
</p>

When the browser on this PC has no passkey for your server, sign in from
another device instead: **Other device** on the panel while a sign-in waits,
**Sign in from another device** in a row's **⋯**, **Other device** next to
**Log in** when logged out, or **Use another device** on a failed sign-in's
notification (the expiry notifications have an **Another device** button
too). The panel shows an address, a code, and a QR code of the address for
a phone's camera. Open the address on any device, sign in with your
passkey, enter the code, and approve. The app collects the new credential,
and as with a browser sign-in, the CLI revokes the credential it replaces
only once the new one is saved. The code lasts 10 minutes. This needs
Varlatch CLI 0.14.0 or newer; with an older CLI these buttons do not show.

Moving into *expiring* or *expired* triggers one notification each, with
**Renew now** or **Log in**. Windows' own notification settings (**Settings
> System > Notifications > Varlatch**) decide whether they show; without
them the app works the same, just silently.

Servers on `localhost` or `127.*` are left out unless **Show localhost
servers** is on.

## Renew from your phone

With a Varlatch CLI that has `varlatch session renew --remote` (Varlatch
ADR-0074), a session can ask you for more time from another device, such
as your phone, while you are away from this PC. Nothing here talks to the
server itself: the app runs the CLI, which signs each request with this
machine's own key.

- **Turn it on per server:** **Remote renewal: off** in a row's **⋯** runs
  `varlatch session remote-renewal enable`. The row then shows **Confirm
  remote renewal on your phone** until you confirm it with a passkey on
  the page the CLI gives (a click opens it here, in the server's browser
  choice); **Stop** stops waiting, and turning it on again picks up the
  same confirmation. If the CLI refuses (a session stored from a token or
  an OIDC sign-in, a session an older CLI stored, an administrator who
  blocked it, a server too old for it, an agent-safe run), the row says
  why. **Remote renewal: on** turns it off again with `remote-renewal
  disable`.
- **Automatic request:** once a session that has it on is expiring, or
  expired less than 24 hours ago, the app runs
  `varlatch session renew --remote --wait --json` once for that session.
  While it waits, the row shows **Waiting for approval on another
  device** (a click opens the request page in the server's browser
  choice) and **Cancel**, which runs `session renew --remote --cancel`.
  Approve it on your phone and the renewed session is stored. A request
  still waiting when the app starts is picked up again.
- **After an outcome:** the row says how it ended (denied, expired,
  cancelled, refused and why, or that this machine has to sign in again).
  The app does not ask again on its own for that session: the CLI records
  the outcome, and the app keeps nothing of it.
- **Ask on phone** asks by hand, next to **Renew** (signing in here). It
  is there once the session is about to end or has ended, for as long as
  the server lets this computer ask; when the server says
  when you may ask again, the button waits until then and says so.
- **Finishing sign-out:** after a sign-out or a new sign-in while the
  server could not be reached, the row shows "Finishing sign-out when the
  server is reachable" and **Clean up now**, which runs
  `varlatch session cleanup`.

Turning it off records `disabled` for that session in `varlatch status --json`
(keeping the machine's key so the CLI can still finish or end what is under
way): the switch stays **off**, the row notes "Turned off for this session.
Sign in again to turn it on." next to **Renew** / **Log in**, and signing in
again lets you turn it on for the new session. While a request remains pending
after an unreachable or still-pending wait (or on a disabled session), the row
keeps the request link and **Cancel**, and the app runs bounded `varlatch whoami`
checks to settle it without starting a new request. With a CLI without these
commands none of this shows, and quitting the app ends a request's wait but
never the request: the next CLI command that reaches the server finishes it.

## Updates

With **Check for new CLI releases** on, the panel's footer shows when a
newer CLI release is out, with **Release notes** and, for the release CLI,
**Update in Terminal**: `varlatch self-update` for `varlatch.exe`, or the
install script for a `varlatch.cjs` (which hands off to `self-update` for
pre-0.50 releases and installs `varlatch.exe` in its place from 0.50,
keeping your sign-ins). Both check the download and ask before replacing
anything (Varlatch 0.11.0 and newer). When this user cannot write the CLI's
folder (an install under Program Files), the update runs in an
administrator PowerShell, after Windows asks. A CLI installed with winget
is left to `winget upgrade varlatch`; one built from a source checkout, or
installed some other way, gets the release notes. A new release also
triggers one notification.

The app updates the way it installs: run the install command again. It
asks the running app to quit (a sign-in under way is cancelled), replaces
it, and starts the new version.

## Privacy

The app runs `varlatch status --json` on a timer. That command reads
`%USERPROFILE%\.config\varlatch\credentials.json` and repository-local
state; it makes no network requests and never uses a stored credential.
The app never reads the credentials file itself. The only network requests
are the ones you start with a click (sign in, renew, verify, log out,
install), the remote renewal requests it runs through the CLI for sessions
you turned that on for, and, with **Check for new CLI releases** on, an anonymous request
for the latest release to GitHub's API, cached in `update.json`. That check
runs twice a day in the background, again when you open the panel and the
last one is over an hour old, and when the cache names an older release
than the CLI you have; never more than once an hour.

The app keeps its own files in `%LOCALAPPDATA%\Varlatch for Windows`:
`settings.json`, `servers.json` (the servers you used, so **Log in** has a
target after a full logout), `update.json`, `hidden-profiles.json` (the
browser profiles you hid, as browser and directory pairs), and `log.txt`
(what went wrong, for a bug report; never a credential, which the app never
sees, and never a link it opens). The browsers and profiles come from
`varlatch browser list --json`, which reads only the browsers' profile
lists; their names, accounts and pictures stay in the panel and are never
logged or written anywhere by the app. A profile's picture is read into
memory only, after checking that it is a plain file of at most 1 MiB.

## Settings

**Settings** (the gear in the panel), stored in `settings.json`; the app
reads it again when it changes, so it can be edited by hand too:

- **Open at login** (on): starts the app in the notification area when you
  sign in to Windows.
- **Session length** (the server's default, 12 hours): how long a new
  sign-in lasts, from 1 to 24 hours. Applies to every sign-in the app
  starts, renewals included.
- **Check sessions every** (30 seconds, at least 15).
- **Notify before a session expires** (on).
- **Show in the notification area when logged out** (on). With it off, the
  icon goes away while no credentials are stored; open Varlatch again from
  Start to get to Settings.
- **Show localhost servers** (off).
- **CLI path** (automatic): the CLI to run, for one installed somewhere
  else or a development build. **Browse…** picks the file. A `.cjs` or
  `.js` file runs with Node.js; a `.cmd`, `.exe`, or `.ps1` runs as it is.
  If the installer migrates a configured `varlatch.cjs` or `varlatch.cmd`
  to `varlatch.exe` in the same folder and records that migration in
  `settings.json`, the app follows it to `varlatch.exe`.
- **Check for new CLI releases** (off).

## Finding the CLI

The app looks for the CLI in this order: the path set in Settings, then
`%LOCALAPPDATA%\Programs\Varlatch\varlatch.exe`, then `varlatch.cjs` in
the same folder, then `varlatch.exe`, `varlatch.cmd`, or `varlatch.bat` on
the `PATH`. An app started at login keeps the `PATH` it got then, so the
app reads your user and system `PATH` from the registry each time it looks:
a CLI or Node.js installed since is found without restarting anything.

From 0.50, the release CLI is `varlatch.exe` and runs directly. Before
0.50, it is a script that Node.js runs: the app finds `node.exe` on the
`PATH` or where its installers put it (the Node.js installer and winget,
nvm-windows, Volta, Scoop), and runs the script with it directly, also when
your `PATH` has a `varlatch.cmd` that runs it, so cancelling a sign-in ends
the CLI itself, not a `cmd.exe` in front of it.

The app opens the sign-in page itself and sets `VARLATCH_NO_BROWSER=1` for
the CLI, so a CLI that opens the browser on Windows too does not open a
second tab. Older CLIs ignore the variable.

## Opening at login

An installed copy (under `%LOCALAPPDATA%\Programs` or Program Files) opens
at login through a value named `Varlatch` in your user's `Run` key, which
starts it with `--login-start` (no panel). It shows as "Varlatch" in
**Settings > Apps > Startup** and Task Manager's **Startup apps**; turned
off there, it stays off, and Settings says so. **Open at login** removes
the value. A build run from a checkout never registers itself.

## Install

Needs Windows 10 version 2004 or newer (Windows 11 for the look it was made
for), on x64 or Arm64. No administrator rights.

```powershell
irm https://github.com/varlatch/windows-tray/releases/latest/download/install.ps1 | iex
```

This downloads the release for your PC, checks it against the release's
`SHA256SUMS` (and, with cosign installed, the Sigstore signature on
`SHA256SUMS`, which the release workflow makes), and installs it in
`%LOCALAPPDATA%\Programs\Varlatch for Windows` with a Start menu shortcut
and an entry in **Settings > Apps > Installed apps**. The app is
self-contained, with its own .NET and Windows App SDK; nothing else is
installed. It starts at once, opens its panel the first time, and offers to
install the CLI when it is not there.

To install a release you downloaded, give the archive to the script:
`.\install.ps1 -Zip .\Varlatch-for-Windows-0.1.0-win-x64.zip` (with
`SHA256SUMS` next to it, it checks it). The app is not signed with a code
signing certificate yet; downloaded by `install.ps1`, it opens without a
SmartScreen prompt, while an archive downloaded in a browser carries the
mark of the web, so Windows may ask once.

**Uninstall** from **Settings > Apps > Installed apps**, or run
`uninstall.ps1` in the app's folder. It quits the app, stops it opening at
login, removes its notifications, its shortcut, and its files. Its settings
stay in `%LOCALAPPDATA%\Varlatch for Windows` unless you add `-Purge`. The
CLI and your sign-ins stay until you remove them: delete
`%LOCALAPPDATA%\Programs\Varlatch` and take it off your `PATH`.

## Building from source

For working on the app. Needs the [.NET 10 SDK](https://dotnet.microsoft.com/download)
and, for the tests (which also exercise the pre-0.50 CLI), Node.js 22 or
newer; Visual Studio is not required.

```powershell
dotnet test tests/VarlatchKit.Tests
dotnet build src/Varlatch
src\Varlatch\bin\Debug\net10.0-windows10.0.19041.0\win-x64\Varlatch.exe
```

`scripts/build.ps1 -Version 1.2.3` builds the release archives in `dist/`
for x64 and Arm64, with `install.ps1` and `SHA256SUMS`, as a release has
them (default: the latest `v*` tag).

## Development

- `src/VarlatchKit`: the logic (finding and running the CLI, reading its
  status, the expiry rules, the sign-in state machines, release checks,
  launch at login, where the panel goes), testable without a window. It
  follows the macOS app's `VarlatchKit` closely, so the two behave alike.
- `src/Varlatch`: the WinUI 3 app: the notification-area icon (straight on
  `Shell_NotifyIcon`), the panel, Settings, and notifications.
- `tests/VarlatchKit.Tests`: the tests (xUnit), including the macOS app's,
  ported. `tests/fake-varlatch.cjs` stands in for the CLI there and for
  trying the app without a server: set **CLI path** to it and give it a
  directory with a `status.json` (and, for the browser choice, a
  `browser-list.json`) in `FAKE_VARLATCH_DIR`. Each server in `status.json`
  can carry a `remoteRenewal` object; `FAKE_RENEW`, `FAKE_ENABLE` and the
  other variables in the script choose how remote renewal ends.
- `scripts/make-icons.ps1` makes the icons in `src/Varlatch/Assets` from
  the marks in `assets/`.

To try a build without touching an installed copy's settings, point it at
another state directory: `$env:VARLATCH_WINDOWS_STATE_DIR = "$env:TEMP\vl"`.
Only one Varlatch runs per user; quit the installed one first.

To check the running app without clicking through it, set `"debugHooks":
true` in `settings.json`. It then keeps its state in `debug-state.json` next
to it, and `Varlatch.exe --debug <name>` runs `dump-state`, `open-panel`,
`close-panel`, `settings`, `refresh`, `sign-in`, `device`, `cancel`,
`verify`, `logout`, `browser-refresh`, `ask-on-phone`, `cancel-renewal`,
`remote-renewal-on`, `remote-renewal-off`, `cleanup`, `quit`, `check-releases`, `check-releases-now`,
`install-cli`, or `tray-icons` (every state of the tray icon, in
`tray-icons.png`); the actions use the first server shown.

Without debug hooks, `Varlatch.exe` takes `--open`, `--settings`,
`--refresh`, `--sign-in <server>`, and `--quit`, which the install scripts
use; a second launch hands them to the running app.

See [`CHANGELOG.md`](CHANGELOG.md) for what changed in each release.

## License

Copyright © 2026 Robotsson. Licensed under the Apache License 2.0; see
[`LICENSE`](LICENSE).
