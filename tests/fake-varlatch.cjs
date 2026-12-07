#!/usr/bin/env node
// A stand-in for the varlatch CLI, for the tests and for trying the app
// without a server. It works in %FAKE_VARLATCH_DIR% (default: the home
// directory):
//
//   calls.log    every call, one line each
//   env.log      VARLATCH_NO_BROWSER as each browser sign-in saw it
//   status.json  what `status --json` prints (no sessions when missing)
//   probe.json   what `status --probe --json` prints (status.json when missing)
//   fake.json    variables read on every call, so a running app's fake can
//                change behavior without a restart: {"FAKE_LOGIN_RC": "1"}
//   browser-list.json  what `browser list --json` prints (none when missing)
//   browser/     the browser choices `browser set` stores, one file each
//   opened-stdin what the last `browser open --url-stdin` read
//   open.json    what `browser open --json` prints (default: chosen)
//
// and these variables, from fake.json or the environment, choose how things
// end:
//
//   FAKE_VERSION      what --version reports (default 0.15.1)
//   FAKE_NO_STATUS    set: act like a CLI from before `status`
//   FAKE_STATUS_SLEEP seconds offline `status` waits before printing (default 0)
//   FAKE_STATUS_GATE  filename in FAKE_VARLATCH_DIR; offline `status` waits until it exists
//   FAKE_PROBE_SLEEP  seconds `status --probe` waits before printing (default 0)
//   FAKE_PROBE_GATE   filename in FAKE_VARLATCH_DIR; `status --probe` waits until it exists
//   FAKE_LOGIN_SLEEP  seconds a browser sign-in waits (default 0)
//   FAKE_LOGIN_GATE   filename in FAKE_VARLATCH_DIR; browser sign-in waits until it exists
//   FAKE_LOGIN_RC     its exit status (default 0)
//   FAKE_REVOKE_FAIL  set: a sign-in reports that the old credential stayed
//   FAKE_START_FAIL   set: `login --start` is refused
//   FAKE_WAIT         approve | pending-once | deny | expire | hang
//   FAKE_WAIT_GATE    filename in FAKE_VARLATCH_DIR; `login --wait` waits until it exists
//   FAKE_LOGOUT_FAIL  set: logout fails
//   FAKE_NO_BROWSER   set: act like a CLI from before `browser`
//   FAKE_LIST_RC      `browser list`'s exit status (default 0)
//   FAKE_SET_FAIL     set: `browser set` and `unset` are refused
//   FAKE_NO_SESSION   set: act like a CLI from before `session` (remote renewal)
//   FAKE_RENEW        how `session renew --remote` ends: approve (default) |
//                     deny | expire | refuse | disabled | pending |
//                     unreachable | unreachable-no-url | lapsed | chain-ended |
//                     sign-in-again | not-enrolled | crash | hang
//   FAKE_RENEW_SLEEP  seconds it waits first (default 0)
//   FAKE_REQUEST_ID   request id in renew JSON (default rr_test)
//   FAKE_RULE         the refusal's rule; FAKE_RETRY_AFTER its retryAfter
//   FAKE_CANCEL       how `--cancel` ends: cancelled (default) | approved |
//                     denied | expired | none | unreachable | disabled
//   FAKE_ENABLE       how `remote-renewal enable` ends: confirm (default) |
//                     expire | hang | token-entry | oidc-entry |
//                     no-sign-in-method | chain-end-pending | blocked |
//                     disabled | too-old | agent-run | already-enrolled
//   FAKE_DISABLE_RC   `remote-renewal disable`'s exit status (default 0)
//   FAKE_DISABLE_SLEEP seconds `remote-renewal disable` waits first (default 0)
//   FAKE_DISABLE_GATE filename in FAKE_VARLATCH_DIR; `remote-renewal disable` waits until it exists
//   FAKE_WHOAMI_RC    `whoami`'s exit status (default 0)
//   FAKE_WHOAMI_SLEEP seconds `whoami` waits first (default 0)
//   FAKE_WHOAMI_SETTLE_ON  call number on which `whoami` replaces status.json
//                          with whoami-settle-status.json (default 1)
//   FAKE_CLEANUP_RC   `session cleanup`'s exit status (default 0)
//   FAKE_CLEANUP_ANSWER  its chain end answer for https://vl.example.com
"use strict";
const fs = require("node:fs");
const os = require("node:os");
const path = require("node:path");

const dir = process.env.FAKE_VARLATCH_DIR || os.homedir();
const vars = { ...process.env };
try {
  Object.assign(vars, JSON.parse(fs.readFileSync(path.join(dir, "fake.json"), "utf8")));
} catch {
  // No fake.json: the environment alone.
}
const set = (name) => Boolean(vars[name]);
const args = process.argv.slice(2);
fs.appendFileSync(path.join(dir, "calls.log"), `cli ${args.join(" ")}\n`);
fs.appendFileSync(path.join(dir, "events.log"), `start ${args.join(" ")}\n`);

const out = (text) => process.stdout.write(text + "\n");
const err = (text) => process.stderr.write(text + "\n");
// A `--json` document as the CLI prints it: indented by two spaces, version first.
const json = (fields) => JSON.stringify({ version: 1, ...fields }, null, 2);
const sleep = (seconds) => new Promise((resolve) => setTimeout(resolve, seconds * 1000));
const waitForGate = async (name) => {
  if (!name) return;
  const target = path.join(dir, name);
  const deadline = Date.now() + 60_000;
  while (!fs.existsSync(target)) {
    if (Date.now() >= deadline) {
      err(`fake-varlatch: gate ${name} was not released in time`);
      process.exit(124);
    }
    await new Promise((resolve) => setTimeout(resolve, 10));
  }
};
const read = (file) => {
  try {
    return fs.readFileSync(path.join(dir, file), "utf8");
  } catch {
    return null;
  }
};

const at = args.indexOf("--server");
const server = at >= 0 ? args[at + 1] || "" : "";

async function main() {
  switch (args[0]) {
    case "--version":
      out(`varlatch ${vars.FAKE_VERSION || "0.15.1"} (migration 26)`);
      return 0;
    case "--help":
      out("Usage: varlatch <command>");
      return 0;
    case "help":
      if (args[1] === "session" && !set("FAKE_NO_SESSION")) {
        out("Usage:");
        out("  varlatch session renew --remote [--server <url>] [--wait] [--cancel] [--json]");
        out("  varlatch session remote-renewal enable [--server <url>] [--no-wait] [--json]");
        out("  varlatch session remote-renewal disable [--server <url>]");
        out("  varlatch session cleanup [--json]");
      } else if (args[1] === "browser" && !set("FAKE_NO_BROWSER")) {
        out("Usage:");
        out("  varlatch browser list [--json]");
        out("  varlatch browser open (--server <url> | --default | --system) (<url> | --url-stdin) [--json]");
      } else {
        out("Usage: varlatch <command> [options]");
      }
      return 0;
    case "browser":
      return browser();
    case "session":
      return session();
    case "whoami":
      return whoami();
    case "status": {
      if (set("FAKE_NO_STATUS")) {
        err("Usage: varlatch <command> [options]");
        return 64;
      }
      const isProbe = args[1] === "--probe";
      const output = (isProbe ? read("probe.json") : null) ?? read("status.json") ?? '{"version":1,"servers":[],"repo":null}\n';
      if (!isProbe && Number(vars.FAKE_STATUS_SLEEP || 0) > 0) {
        await sleep(Number(vars.FAKE_STATUS_SLEEP));
      }
      if (!isProbe && vars.FAKE_STATUS_GATE) {
        await waitForGate(vars.FAKE_STATUS_GATE);
      }
      if (isProbe && Number(vars.FAKE_PROBE_SLEEP || 0) > 0) {
        await sleep(Number(vars.FAKE_PROBE_SLEEP));
      }
      if (isProbe && vars.FAKE_PROBE_GATE) {
        await waitForGate(vars.FAKE_PROBE_GATE);
      }
      process.stdout.write(output);
      return 0;
    }
    case "logout":
      if (set("FAKE_LOGOUT_FAIL")) {
        err(`varlatch: No stored credential for ${server}`);
        return 1;
      }
      out(`${server}: credential revoked and removed.`);
      return 0;
    case "login":
      break;
    default:
      err(`varlatch: unknown command ${args[0] || ""}`);
      return 64;
  }

  const mode = args.includes("--start") ? "start" : args.includes("--wait") ? "wait" : "browser";
  if (mode === "start") {
    if (set("FAKE_START_FAIL")) {
      err("varlatch login: the server refused to start a sign-in (NOT_FOUND)");
      return 1;
    }
    const expires = new Date(Date.now() + 10 * 60 * 1000).toISOString();
    out(json({ verificationUri: `${server || "https://vl.example.com"}/device`, userCode: "BCDF-GHJK", expiresAt: expires }));
    return 0;
  }
  if (mode === "wait") {
    await waitForGate(vars.FAKE_WAIT_GATE);
    const n = Number(read("wait-count") || 0) + 1;
    fs.writeFileSync(path.join(dir, "wait-count"), String(n));
    switch (vars.FAKE_WAIT || "approve") {
      case "pending-once":
        if (n === 1) {
          await sleep(1);
          out(json({ state: "pending" }));
          err("varlatch login: not approved yet.");
          return 75;
        }
        break;
      case "deny":
        out(json({ state: "denied" }));
        err("varlatch login: the sign-in was denied in the browser. Nothing was stored.");
        return 77;
      case "expire":
        out(json({ state: "expired" }));
        err("varlatch login: the sign-in expired before it was approved and collected (a code lasts 10 minutes). Nothing was stored.");
        return 77;
      case "hang":
        await sleep(600);
        return 75;
    }
    out(json({ state: "signed-in", credentialId: "crd_test", expiresAt: "2099-01-01T12:00:00Z" }));
    return 0;
  }

  fs.appendFileSync(path.join(dir, "env.log"), `VARLATCH_NO_BROWSER=${process.env.VARLATCH_NO_BROWSER ?? ""}\n`);
  out("Complete passkey sign-in in your browser:");
  out(`  ${server || "https://vl.example.com"}/enroll?callback=http%3A%2F%2F127.0.0.1%3A49152%2F`);
  await sleep(Number(vars.FAKE_LOGIN_SLEEP || 0));
  await waitForGate(vars.FAKE_LOGIN_GATE);
  const rc = Number(vars.FAKE_LOGIN_RC || 0);
  if (rc !== 0) {
    err("varlatch login: browser sign-in failed: no passkey");
    return rc;
  }
  out("Issued CLI credential (expires 2099-01-01T12:00:00Z).");
  out(`Logged in to ${server || "https://vl.example.com"} (server 0.15.1, API v1).`);
  if (set("FAKE_REVOKE_FAIL")) err("varlatch: previous credential not revoked (network error); it may remain live.");
  return 0;
}

// `varlatch session`, as the Go CLI answers it (ADR-0074): one JSON document
// at the end, and the exit status that tells the outcomes apart.
async function session() {
  if (set("FAKE_NO_SESSION")) {
    err("varlatch: unknown command session");
    return 64;
  }
  const reqId = vars.FAKE_REQUEST_ID || "rr_test";
  const page = `${server || "https://vl.example.com"}/me/renewals/${reqId}`;
  const renewal = (outcome, code, extra = {}) => {
    out(json({
      server: server || "https://vl.example.com",
      outcome,
      requestId: reqId,
      url: page,
      expiresAt: null,
      credentialExpiresAt: null,
      rule: null,
      retryAfter: null,
      message: `The renewal request ended: ${outcome}.`,
      ...extra,
    }));
    return code;
  };
  if (args[1] === "renew") {
    if (args.includes("--cancel")) {
      switch (vars.FAKE_CANCEL || "cancelled") {
        case "approved":
          return renewal("approved", 0);
        case "denied":
          return renewal("denied", 77);
        case "expired":
          return renewal("expired", 80);
        case "none":
          return renewal("none", 0, { requestId: null, url: null });
        case "unreachable":
          return renewal("unreachable", 69);
        case "disabled":
          return renewal("cancelled", 81, { rule: "disabled" });
      }
      return renewal("cancelled", 81);
    }
    await sleep(Number(vars.FAKE_RENEW_SLEEP || 0));
    switch (vars.FAKE_RENEW || "approve") {
      case "deny":
        return renewal("denied", 77);
      case "expire":
        return renewal("expired", 80);
      case "refuse":
        return renewal("refused", 79, { rule: vars.FAKE_RULE || "cooldown", retryAfter: vars.FAKE_RETRY_AFTER || null });
      case "disabled":
        return renewal("refused", 79, {
          rule: "disabled",
          requestId: null,
          url: null,
          message: "Remote renewal was turned off for this session; sign in again, then turn it on.",
        });
      case "pending":
        return renewal("pending", 75);
      case "unreachable":
        return renewal("unreachable", 69);
      case "unreachable-no-url":
        return renewal("unreachable", 69, { requestId: null, url: null });
      case "lapsed":
      case "chain-ended":
      case "sign-in-again":
        return renewal(vars.FAKE_RENEW, 79);
      case "not-enrolled":
        return renewal("not-enrolled", 79, { requestId: null, url: null });
      case "crash":
        err("varlatch: something unexpected");
        err("  at a detail line");
        err("varlatch session renew: the journal is unreadable");
        return 3;
      case "hang":
        await sleep(600);
        return 75;
    }
    return renewal("approved", 0, { credentialExpiresAt: "2099-01-01T12:00:00Z" });
  }
  if (args[1] === "remote-renewal" && args[2] === "enable") {
    const confirm = `${server || "https://vl.example.com"}/me/renewal-enrollments/re_test`;
    const enrollment = (status, code, extra = {}) => {
      out(json({ server: server || "https://vl.example.com", status, url: null, expiresAt: null, rule: null,
                 message: `Enrollment: ${status}.`, ...extra }));
      return code;
    };
    const mode = vars.FAKE_ENABLE || "confirm";
    switch (mode) {
      case "token-entry":
      case "oidc-entry":
      case "no-sign-in-method":
      case "chain-end-pending":
        return enrollment(mode, 79);
      case "blocked":
        return enrollment("refused", 79, { rule: "blocked" });
      case "disabled":
        return enrollment("refused", 79, {
          rule: "disabled",
          message: "Remote renewal was turned off for this session; sign in again, then turn it on.",
        });
      case "too-old":
        return enrollment("refused", 79, { message: "The server refused to enroll this machine (the server does not support remote renewal: it is older than this CLI)." });
      case "already-enrolled":
        return enrollment("already-enrolled", 0, { message: "this machine is already enrolled for remote renewal on this server" });
      case "agent-run":
        err("varlatch session: not inside agent-safe run r1: a session's remote renewal is the person's, at this machine. Nothing was read or sent.");
        return 78;
    }
    if (args.includes("--no-wait")) {
      return enrollment("pending", 0, { url: confirm, expiresAt: new Date(Date.now() + 10 * 60 * 1000).toISOString() });
    }
    if (mode === "hang") {
      await sleep(600);
      return 75;
    }
    if (mode === "expire") return enrollment("expired", 80);
    return enrollment("confirmed", 0);
  }
  if (args[1] === "remote-renewal" && args[2] === "disable") {
    await sleep(Number(vars.FAKE_DISABLE_SLEEP || 0));
    await waitForGate(vars.FAKE_DISABLE_GATE);
    const rc = Number(vars.FAKE_DISABLE_RC || 0);
    if (rc === 69) {
      err(`${server} cannot be reached (connection refused); remote renewal is unchanged.`);
      return 69;
    }
    if (rc !== 0) {
      err(`Remote renewal could not be turned off for ${server} (FORBIDDEN).`);
      return rc;
    }
    out(`Remote renewal is off for this machine's session on ${server}; pending requests are closed.`);
    return 0;
  }
  if (args[1] === "cleanup") {
    const rc = Number(vars.FAKE_CLEANUP_RC || 0);
    const answer = vars.FAKE_CLEANUP_ANSWER;
    out(json({ servers: answer ? [{ server: "https://vl.example.com", chainEnds: [{ answer, liveUntil: null }], renewal: null }] : [] }));
    if (rc !== 0) err("varlatch: the remote renewal chain could not be ended yet.");
    return rc;
  }
  err("varlatch session: unknown subcommand");
  return 64;
}

async function whoami() {
  await sleep(Number(vars.FAKE_WHOAMI_SLEEP || 0));
  const n = Number(read("whoami-count") || 0) + 1;
  fs.writeFileSync(path.join(dir, "whoami-count"), String(n));
  const settleOn = Number(vars.FAKE_WHOAMI_SETTLE_ON || 1);
  const settled = read("whoami-settle-status.json");
  if (settled !== null && n >= settleOn) {
    fs.writeFileSync(path.join(dir, "status.json"), settled);
    fs.rmSync(path.join(dir, "whoami-settle-status.json"), { force: true });
  }
  const rc = Number(vars.FAKE_WHOAMI_RC || 0);
  if (rc === 69) {
    err(`${server} cannot be reached (connection refused).`);
    return 69;
  }
  if (rc !== 0) {
    err(`varlatch whoami: failed (${rc})`);
    return rc;
  }
  out(json({ server: server || "https://vl.example.com", email: "user@example.com" }));
  return 0;
}

// `varlatch browser`, as the Go CLI answers it, with the choices in files.
async function browser() {
  if (set("FAKE_NO_BROWSER")) {
    err("varlatch: unknown command browser");
    return 64;
  }
  const store = path.join(dir, "browser");
  fs.mkdirSync(store, { recursive: true });
  // One file per choice: "default", or the server's address, hex-encoded.
  const target = server ? Buffer.from(server).toString("hex") : "default";
  const file = (name) => path.join(store, name);
  switch (args[1]) {
    case "list": {
      const rc = Number(vars.FAKE_LIST_RC || 0);
      if (rc !== 0) {
        err("varlatch browser list: cannot read the browsers");
        return rc;
      }
      process.stdout.write(read("browser-list.json") ?? '{"version":1,"installations":[]}\n');
      return 0;
    }
    case "show": {
      let source;
      let stored = null;
      if (fs.existsSync(file(target))) {
        source = target === "default" ? "default" : "server";
        stored = JSON.parse(fs.readFileSync(file(target), "utf8"));
      } else if (fs.existsSync(file("default"))) {
        source = "default";
        stored = JSON.parse(fs.readFileSync(file("default"), "utf8"));
      }
      out(json(stored ? { source, ...stored } : { source: "system", install: "system" }));
      return 0;
    }
    case "set":
    case "unset": {
      if (set("FAKE_SET_FAIL")) {
        err(`varlatch browser ${args[1]}: not inside agent-safe run r1`);
        return 78;
      }
      if (args[1] === "unset") {
        fs.rmSync(file(target), { force: true });
        return 0;
      }
      let install = "";
      let profile = "";
      let app = false;
      for (let i = 2; i < args.length; i++) {
        if (args[i] === "--server" || args[i] === "--profile") {
          if (args[i] === "--profile") profile = args[i + 1];
          i++;
        } else if (args[i] === "--app") app = true;
        else if (args[i] !== "--default") install = args[i];
      }
      const entry = install === "system" ? { install } : profile ? { install, profile, app } : { install, app };
      fs.writeFileSync(file(target), JSON.stringify(entry));
      return 0;
    }
    case "open": {
      const chunks = [];
      for await (const chunk of process.stdin) chunks.push(chunk);
      fs.writeFileSync(path.join(dir, "opened-stdin"), Buffer.concat(chunks));
      const result = read("open.json");
      if (result !== null) {
        process.stdout.write(result);
        return result.includes('"none"') ? 1 : 0;
      }
      out(json({ opened: "chosen", install: "chrome", profile: "Profile 1", app: false }));
      return 0;
    }
    default:
      err("varlatch browser: unknown subcommand");
      return 64;
  }
}

main().then((code) => {
  fs.appendFileSync(path.join(dir, "events.log"), `end ${args.join(" ")}\n`);
  process.exitCode = code;
});
