# Changelog

## 0.5.0 (2026-12-31)

Needs Varlatch CLI and server 0.75.0 or newer to know when a computer can no
longer ask.

- **Ask on phone is there as long as the computer can still ask.** It shows
  from when the session is about to end, also when nothing was asked before
  and however long ago the session ended, such as on a remembered computer
  that was off for weeks. It goes away once the server says that this
  computer has to sign in (Varlatch CLI with `canAsk` in `status --json`).
  Asking by itself still stops 24 hours after the session ended.

## 0.4.0 (2026-12-16)

- Logged-out servers stay in the panel across restarts. Log in again
  from the panel or tray menu, or forget an address from the panel.
  The app now keeps more than ten addresses.

## 0.3.1 (2026-12-07)

Needs Varlatch CLI 0.59.0 or newer for the turned-off state, `--cancel` outcomes and Edge pictures.

- **Remote renewal turned off stays off** (after Varlatch CLI `disabled`
  state in `status --json`). The app now reads `remoteRenewal.disabled`
  instead of keeping an in-memory workaround: the **Remote renewal** toggle
  shows **off** and cannot be turned back on for that session, the row shows
  "Turned off for this session. Sign in again to turn it on." next to
  **Renew** / **Log in**, automatic requests and **Ask on phone** stay off,
  and a `disabled` refusal from `remote-renewal enable` or `session renew`
  uses the same wording (and clears after a fresh sign-in).
- **Settling pending remote renewals and cancel outcomes.** While a pending
  request remains after an unreachable (69) or still-pending (75) wait or on
  a disabled session, the row keeps the **Open request** link and **Cancel**,
  and the app runs bounded `varlatch whoami --server <url> --json` checks
  (60s doubling to 600s, stopping when settled, expired, or removed) so the
  request settles without ever creating a new one. Cancelling when no
  request is waiting (`none`, exit 0) clears the waiting row without error;
  cancelling a request already denied (77) or expired (80) shows that
  outcome; a stale last result no longer hides a newer pending request.
- **Edge profile pictures.** A signed-in Edge profile now shows its account
  picture instead of a letter, with a Varlatch CLI that gives it (Edge names
  the picture `Edge Profile Picture.png`).

## 0.3.0 (2026-12-05)

- **Renew from your phone** (Varlatch ADR-0074), with a Varlatch CLI that
  has `varlatch session renew --remote`. A row's **⋯** has **Remote
  renewal: on/off** (`session remote-renewal enable` and `disable`); turning
  it on shows **Confirm remote renewal on your phone** until it is
  confirmed with a passkey, and says in plain words why the CLI refused.
  Once a session that has it on is expiring, or expired less than 24 hours
  ago, the app asks once for that session with
  `session renew --remote --wait --json`, and picks up a request still
  waiting when it starts. The row shows **Waiting for approval on another
  device** (a click opens the request page in the server's browser choice)
  with **Cancel**, then the outcome; **Ask on phone** asks again by hand,
  waiting for the server's `retryAfter`. A notification says how a request
  ended. When an earlier sign-out is still being ended on the server, the
  row says so and offers **Clean up now** (`session cleanup`). With an
  older CLI nothing changes. Quitting the app ends a request's wait, never
  the request.
- **Open links in a chosen browser profile** (Varlatch ADR-0073), with a
  Varlatch CLI that has `varlatch browser` (0.58.0 or newer). Each
  server's row shows the picture of the browser profile its links open in;
  a click opens a picker with **Inherit default**, **System default**, the
  profiles in use, and **All profiles…** with a filter, **Hide** and
  **Show hidden**, plus **Open in an app window**. The header's picture is
  the default choice, for release notes and servers without their own. The
  choice is stored by the CLI (`browser set` and `unset`); hidden profiles
  are this app's own display preference.
- The dashboard, sign-in links (**Open link**, a second **Log in**, the
  device sign-in's address) and release notes open through
  `varlatch browser open`, with the link on the CLI's standard input. A
  pending browser sign-in also offers **Open in default browser**. A chosen
  browser that cannot be used falls back to the default browser, with a
  notification saying why. With an older CLI, links open as before.
- A browser the CLI starts outlives the app: the app's job object lets the
  CLI start it outside the job.
- `log.txt` no longer records the address of a link that failed to open,
  and the debug state file no longer holds a pending sign-in's link.

## 0.2.1 (2026-12-01)

- **The panel's footer shows the app's version** next to the CLI's, as
  `App 0.2.0 · CLI 0.54.1`. It shows even when the CLI is missing.

## 0.2.0 (2026-11-25)

Ready for Varlatch 0.50.0, whose CLI is `varlatch.exe` instead of a file
that Node.js runs. Works with both, and with servers of both.

- **Install in Terminal** takes `varlatch.exe` for a release that has one,
  and `varlatch.cjs` for one that has not, by what the release's
  `SHA256SUMS` lists. Node.js is asked for only with `varlatch.cjs`. A
  server on a prerelease gets that prerelease.
- **Update in Terminal** from `varlatch.cjs` to a release with
  `varlatch.exe` replaces `varlatch.cjs` and its `varlatch.cmd` shim in
  place: its own `self-update` cannot. The old CLI stays when the new one
  does not run, and your sign-ins carry over.
- When `varlatch.cjs` has no Node.js to run on, the panel also offers
  **Update the CLI** so you can move straight to `varlatch.exe`.
- Finds and prefers `varlatch.exe` over `varlatch.cjs`, recognizes it as a
  release install for `varlatch self-update`, and follows a `CLI path`
  setting pointing at a replaced `varlatch.cjs` or `varlatch.cmd` to the
  `varlatch.exe` beside it.
- A copy installed with winget is recognized and left to
  `winget upgrade varlatch`.

## 0.1.2 (2026-11-20)

- **Fix: a denied or expired sign-in from another device** showed as a
  generic failure with the CLI's error lines. The CLI prints its answer as
  JSON over several lines, and the app read only the last one. It now reads
  the whole answer, so the notification says the sign-in was denied, or
  that its code expired before it was approved.

## 0.1.1 (2026-10-08)

- **Fix:** with cosign installed, `install.ps1` checks the Sigstore
  signature on the release's `SHA256SUMS` as it says it does; 0.1.0's
  reported the release as unsigned. **Install in Terminal** checks the CLI
  release's signature instead of stopping with an error.
- **Install in Terminal** always asks before installing Node.js with
  winget, since that changes the Node.js everything else on the PC uses.
- Settings > Apps > Installed apps shows the version without the commit it
  was built from.

## 0.1.0 (2026-10-08)

First release, installed with
`irm https://github.com/varlatch/windows-tray/releases/latest/download/install.ps1 | iex`.

- **Sessions in the notification area**, read offline from
  `varlatch status --json` every 30 seconds: the Varlatch mark in the
  taskbar's own monochrome, with an amber badge while a credential is
  expiring and a red one when signed out, expired, or the CLI cannot be
  used. The panel lists each server with a live countdown; a tooltip shows
  the same. A right click has the usual menu.
- One notification for each move into *expiring* or *expired*, with
  **Renew now** or **Log in**, and **Another device**.
- **Actions:** sign in, renew, and log out per server; **Verify**
  (`varlatch status --probe`) with the results on the rows; **Open
  dashboard**. A sign-in runs without a terminal window: the app opens the
  sign-in page in your browser, the panel shows it waiting, with **Open
  link** and **Cancel**, and the result arrives as a notification. Quitting
  the app cancels it, and so does the app ending in any other way.
- **Sign in from another device** (CLI 0.14.0 or newer), for when the
  browser here has no passkey: the panel shows an address, a code, and a QR
  code of the address.
- **Session length:** 1 to 24 hours, or the server's default of 12, for
  every sign-in the app starts.
- After a full logout, **Log in** targets the last server used.
- **First run:** without the CLI, **Install in Terminal** installs the
  release CLI at the version your server runs, checked against
  `SHA256SUMS` (and its signature, with cosign), with Node.js from winget
  when it is missing, and offers the first sign-in. With no server known,
  the panel asks for the server's address. **Add server** signs in to one
  more. While Windows keeps the icon in the overflow menu, the panel says
  how to keep it in view.
- **Finds the CLI** where its Windows install puts it, or on the `PATH` as
  the registry has it now, and runs the release CLI with Node.js directly,
  also behind a `varlatch.cmd` shim.
- **CLI updates** (opt-in): an anonymous check for new releases, at most
  once an hour, with **Release notes** and **Update in Terminal**
  (`varlatch self-update`, from an administrator PowerShell when needed),
  and one notification per release.
- **Opens at login** (an installed copy), and respects being turned off in
  Settings > Apps > Startup.
- Settings: session length, check interval, expiry notifications, showing
  the icon while logged out, localhost servers, the CLI path, and release
  checks.
- Installs per user, without administrator rights, from a self-contained
  archive for x64 or Arm64, checked against `SHA256SUMS`; uninstalls from
  Settings > Apps.
