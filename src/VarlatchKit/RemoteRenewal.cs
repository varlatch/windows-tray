using System.Globalization;
using System.Text.Json;

namespace VarlatchKit;

// Renewing a machine's session from another device, such as a phone
// (Varlatch ADR-0074). The app talks to the CLI only: it reads the state from
// `status --json`, which stays offline, and runs `session renew --remote`,
// `session remote-renewal enable|disable` and `session cleanup`. The CLI's
// journal is the memory of what was already asked for; the app keeps nothing
// of it on disk.

/// <summary>A request waiting for approval, from <c>status --json</c>.</summary>
/// <param name="Url">The request page. It holds no secret.</param>
public sealed record PendingRenewal(DateTimeOffset? RequestedAt, DateTimeOffset? ExpiresAt, string? Url);

/// <summary>
/// A server's <c>remoteRenewal</c> in <c>status --json</c>. The CLI leaves it
/// out when there is nothing to report; that reads as <see cref="None"/>.
/// </summary>
/// <param name="LastOutcome">The last outcome recorded for the stored session, such as <c>denied</c>.</param>
/// <param name="RetryAfter">When the server takes a new request again.</param>
/// <param name="ChainEndPending">An earlier sign-out or sign-in still has to end this machine's chain on the server.</param>
/// <param name="Disabled">Remote renewal was turned off for this session; turning it back on needs a fresh sign-in.</param>
public sealed record RemoteRenewalState(bool Enrolled, PendingRenewal? Pending, string? LastOutcome,
                                        DateTimeOffset? RetryAfter, bool ChainEndPending, bool Disabled = false)
{
    public static readonly RemoteRenewalState None = new(false, null, null, null, false, false);

    /// <summary>Lenient: a field of the wrong kind reads as missing, never failing the whole status.</summary>
    internal static RemoteRenewalState Read(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.Object) return None;
        PendingRenewal? pending = null;
        if (e.TryGetProperty("pending", out var p) && p.ValueKind == JsonValueKind.Object)
        {
            pending = new PendingRenewal(ServerStatus.ParseDate(Text(p, "requestedAt")), ServerStatus.ParseDate(Text(p, "expiresAt")),
                                         Text(p, "url"));
        }
        return new RemoteRenewalState(
            Flag(e, "enrolled"),
            pending,
            Text(e, "lastOutcome") is { Length: > 0 } outcome ? outcome : null,
            ServerStatus.ParseDate(Text(e, "retryAfter")),
            Flag(e, "chainEndPending"),
            Flag(e, "disabled"));
    }

    internal static string? Text(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool Flag(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
}

/// <summary>Which remote renewal commands the installed CLI has, from <c>varlatch help session</c>.</summary>
/// <param name="Renew"><c>session renew --remote</c>. Without it everything about remote renewal is hidden.</param>
/// <param name="Cancel"><c>session renew --remote --cancel</c>.</param>
/// <param name="Enroll"><c>session remote-renewal enable|disable</c>.</param>
/// <param name="Cleanup"><c>session cleanup</c>.</param>
public readonly record struct RemoteRenewalCapabilities(bool Renew, bool Cancel, bool Enroll, bool Cleanup)
{
    public static readonly RemoteRenewalCapabilities None = default;

    public static RemoteRenewalCapabilities FromHelp(string help)
    {
        var lines = help.Split(['\r', '\n']);
        bool Has(params string[] parts) => lines.Any(l => parts.All(part => l.Contains(part, StringComparison.Ordinal)));
        var renew = Has("varlatch session renew", "--remote");
        return new RemoteRenewalCapabilities(
            renew,
            renew && Has("varlatch session renew", "--cancel"),
            renew && Has("varlatch session remote-renewal enable"),
            Has("varlatch session cleanup"));
    }
}

/// <summary>The CLI's exit statuses for <c>session renew --remote</c> and <c>remote-renewal enable</c>.</summary>
public static class RenewalExit
{
    public const int Done = 0;
    public const int Unreachable = 69;
    public const int Pending = 75;
    public const int Denied = 77;
    /// <summary>A command refused inside an agent-safe run.</summary>
    public const int AgentRun = 78;
    public const int Refused = 79;
    public const int Expired = 80;
    public const int Cancelled = 81;
}

/// <summary>How one <c>session renew --remote</c> run ended.</summary>
/// <param name="Outcome">The JSON's <c>outcome</c>, or one worked out from the exit status; <c>error</c> when neither says.</param>
/// <param name="Url">The request page, when the CLI gave one.</param>
/// <param name="Detail">The CLI's own message, or its stderr summary line: for outcomes the app has no words for.</param>
public sealed record RenewalResult(string Server, string Outcome, int ExitCode, string? Url = null, string? Rule = null,
                                   DateTimeOffset? RetryAfter = null, string? Detail = null, string? RequestId = null)
{
    public const string Error = "error";

    public bool Approved => Outcome == "approved";

    /// <summary>Reads the one JSON document the CLI prints, falling back on the exit status.</summary>
    public static RenewalResult From(string server, CliResult result)
    {
        string? outcome = null, requestId = null, url = null, rule = null, message = null;
        DateTimeOffset? retryAfter = null;
        var parsedJson = false;
        try
        {
            using var json = JsonDocument.Parse(result.Stdout.Trim() is { Length: > 0 } text ? text : "null");
            var root = json.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                parsedJson = true;
                // An empty or missing outcome (e.g. another process handles the
                // request) says nothing: the exit status or stderr summary does.
                var rawOutcome = RemoteRenewalState.Text(root, "outcome");
                outcome = string.IsNullOrWhiteSpace(rawOutcome) ? null : rawOutcome.Trim();
                requestId = RemoteRenewalState.Text(root, "requestId") is { Length: > 0 } id ? id : null;
                url = RemoteRenewalState.Text(root, "url");
                rule = RemoteRenewalState.Text(root, "rule");
                var rawMessage = RemoteRenewalState.Text(root, "message");
                message = string.IsNullOrWhiteSpace(rawMessage) ? null : rawMessage.Trim();
                retryAfter = ServerStatus.ParseDate(RemoteRenewalState.Text(root, "retryAfter"));
            }
        }
        catch (JsonException)
        {
            // Not JSON: the exit status says what it can.
        }
        if (result.LaunchError is not null || result.TimedOut) outcome = null;
        outcome ??= result.LaunchError is null && !result.TimedOut ? ByExit(result.ExitCode) : null;
        var detail = message is not null
            ? message
            : parsedJson && result.LaunchError is null && !result.TimedOut && string.IsNullOrWhiteSpace(result.Stderr)
                ? ""
                : result.LastErrorLines(1);
        return new RenewalResult(server, outcome ?? Error, result.ExitCode, url, rule, retryAfter, detail.Length == 0 ? null : detail, requestId);
    }

    private static string? ByExit(int code) => code switch
    {
        RenewalExit.Done => "approved",
        RenewalExit.Unreachable => "unreachable",
        RenewalExit.Pending => "pending",
        RenewalExit.Denied => "denied",
        RenewalExit.Refused => "refused",
        RenewalExit.Expired => "expired",
        RenewalExit.Cancelled => "cancelled",
        _ => null,
    };
}

/// <summary>What the person reads about remote renewal, in plain words.</summary>
public static class RenewalText
{
    public const string Waiting = "Waiting for approval on another device";
    public const string ChainEndPending = "Finishing sign-out when the server is reachable";
    public const string ConfirmEnrollment = "Confirm remote renewal on your phone";
    public const string Disabled = "Turned off for this session. Sign in again to turn it on.";

    /// <summary>An outcome, as the row shows it; null for none.</summary>
    public static string? Outcome(string? outcome, string? rule = null, string? detail = null) => outcome switch
    {
        null or "" or "none" => null,
        "disabled" => Disabled,
        "refused" or "capped" or "cancelled" when rule == "disabled" => Disabled,
        "approved" => "Renewed from another device",
        "pending" => "Still waiting for approval",
        "denied" => "Renewal denied on the other device",
        "expired" => "Renewal request expired before anyone approved it",
        "cancelled" => "Renewal request cancelled",
        "refused" or "capped" => "The server refused the renewal" + (Rule(rule) is { } why ? ": " + why : ""),
        "lapsed" => "The approved session expired before this machine used it; sign in again",
        "chain-ended" => "This machine's session was ended; sign in again",
        "sign-in-again" => "Remote renewal cannot renew this session; sign in again",
        "replaced" => "A renewal was approved after a new sign-in; it is being ended",
        "not-enrolled" => "Remote renewal is off for this session",
        "enrollment-unconfirmed" => "Remote renewal is not confirmed yet",
        "chain-end-pending" => "An earlier sign-out is still finishing; clean up first",
        "not-signed-in" => "Not signed in to this server",
        "unreachable" => "The server cannot be reached; the request is kept",
        "bad-proof" => "The server did not accept this machine's proof; check this computer's clock",
        _ => detail is { Length: > 0 } ? "Remote renewal failed: " + detail : "Remote renewal failed",
    };

    /// <summary>Outcomes that are not a failure.</summary>
    public static bool IsGood(string? outcome) => outcome is "approved" or "pending" or "none";

    /// <summary>Why the server refused a request or an enrollment (<c>details.rule</c>).</summary>
    public static string? Rule(string? rule) => rule switch
    {
        null or "" => null,
        "cooldown" => "asked again too soon after a denial",
        "pending-quota" => "too many requests are waiting",
        "daily-quota" => "too many requests today",
        "chain-cap" => "this machine's renewals reached their maximum age",
        "blocked" => "an administrator has blocked remote renewal",
        "disabled" => "remote renewal is off for this session",
        "not-enrolled" => "this session is not enrolled",
        "not-activated" => "this session was not used yet",
        "already-renewed" => "this session was already renewed",
        "superseded" => "this session was already replaced",
        "sign-in-again" => "sign in at this machine again",
        "identity-disabled" => "this account is disabled",
        "not-renewable" => "only a person's CLI session can be renewed",
        "pending" => "a request is already waiting",
        "already-enrolled" => "this session is already enrolled",
        _ => rule,
    };

    /// <summary>"Ask again after 14:05", in local time.</summary>
    public static string AskAgainAfter(DateTimeOffset at, DateTimeOffset now)
    {
        var local = at.ToLocalTime();
        var format = local.Date == now.ToLocalTime().Date ? "t" : "g";
        return "Ask again after " + local.ToString(format, CultureInfo.CurrentCulture);
    }

    /// <summary>Why <c>remote-renewal enable</c> did not turn it on, from its JSON <c>status</c> and <c>rule</c>.</summary>
    public static string EnableRefusal(string? status, string? rule, string? message, int exitCode)
    {
        switch (status)
        {
            case "token-entry":
                return "This session came from a token. Sign in with the browser or a code, then turn remote renewal on.";
            case "oidc-entry":
                return "This session came from an OIDC sign-in. Sign in with the browser or a code, then turn remote renewal on.";
            case "no-sign-in-method":
                return "This session was not signed in here with the browser or a code, or an older CLI stored it. Sign in again, then turn remote renewal on.";
            case "not-signed-in":
                return "Not signed in to this server.";
            case "no-credential-id":
                return "This session has no credential id recorded. Sign in again, then turn remote renewal on.";
            case "chain-end-pending":
                return "An earlier sign-out is still finishing. Clean up first.";
            case "staged-for-another-session":
                return "An enrollment for an earlier session is still open: run varlatch logout --forget-chain, sign in again, then turn remote renewal on.";
            case "expired":
                return "The confirmation expired before anyone confirmed it. Turn remote renewal on again.";
            case "cancelled":
                return "The confirmation was cancelled. Nothing is enrolled.";
            case "unreachable":
                return "The server cannot be reached. Turn remote renewal on again later.";
            case "bad-proof":
                return "The server did not accept this machine's proof. Check this computer's clock.";
            case "disabled":
                return Disabled;
            case "refused":
                if (rule is "disabled") return Disabled;
                if (rule is "blocked") return "An administrator has blocked remote renewal on this server.";
                if (Rule(rule) is { } why) return "The server refused: " + why + ".";
                if (message is { } m && (m.Contains("older than this CLI", StringComparison.Ordinal) || m.Contains("too old", StringComparison.Ordinal)))
                    return "This server is too old for remote renewal.";
                return "The server refused to enroll this machine.";
        }
        if (exitCode == RenewalExit.AgentRun || message?.Contains("agent-safe run", StringComparison.Ordinal) == true)
            return "Not available inside an agent-safe run.";
        return message is { Length: > 0 } ? "Remote renewal could not be turned on: " + message : "Remote renewal could not be turned on.";
    }
}

/// <summary>What a server's row shows about remote renewal.</summary>
public sealed record RenewalRow
{
    public static readonly RenewalRow Hidden = new();

    /// <summary>The installed CLI has <c>session renew --remote</c>.</summary>
    public bool Visible { get; init; }

    /// <summary>A request waits: "Waiting for approval on another device".</summary>
    public bool Waiting { get; init; }
    /// <summary>The request page, opened on a click; null until the CLI has a request id.</summary>
    public string? WaitingUrl { get; init; }
    public bool CanCancel { get; init; }
    public bool Cancelling { get; init; }

    /// <summary>The last outcome in plain words, when nothing waits.</summary>
    public string? OutcomeText { get; init; }
    public bool OutcomeIsError { get; init; }

    /// <summary>A manual request, after an outcome.</summary>
    public bool ShowAskOnPhone { get; init; }
    public bool AskOnPhoneEnabled { get; init; }
    /// <summary>"Ask again after 14:05" while the server's <c>retryAfter</c> has not passed.</summary>
    public string? AskOnPhoneNote { get; init; }

    /// <summary>The Remote renewal: on/off switch, with a CLI that has <c>remote-renewal</c>.</summary>
    public bool ShowToggle { get; init; }
    public bool ToggleOn { get; init; }
    /// <summary>Remote renewal was turned off for this session; turning it back on needs a fresh sign-in.</summary>
    public bool Disabled { get; init; }
    /// <summary>Plain-words note when <see cref="Disabled"/> is true.</summary>
    public string? DisabledNote { get; init; }
    public bool ToggleEnabled => ShowToggle && !ToggleBusy && !Disabled;
    public bool ToggleBusy { get; init; }
    /// <summary>The enrollment's confirmation page, while it waits for the person.</summary>
    public string? ConfirmUrl { get; init; }
    public DateTimeOffset? ConfirmExpiresAt { get; init; }
    /// <summary>Why turning it on or off did not work.</summary>
    public string? ToggleMessage { get; init; }

    public bool ChainEndPending { get; init; }
    public bool CanCleanUp { get; init; }
    public bool CleaningUp { get; init; }
    public string? CleanupMessage { get; init; }
}

/// <summary>
/// Remote renewal for the panel's rows (Varlatch ADR-0074 Decision 9): asks
/// automatically once per session, shows a waiting request with Cancel,
/// offers <b>Ask on phone</b> after an outcome, and the per-server switch.
/// </summary>
/// <remarks>
/// The automatic run is <c>session renew --remote --server &lt;url&gt; --wait --json</c>:
/// at start-up for a server with a waiting request (to finish it), and
/// otherwise once per stored session, when it is expiring or expired at most
/// <see cref="GraceWindow"/> ago, is enrolled, and has no outcome recorded.
/// The CLI records every outcome for the session it renews, so after a
/// denial, an expiry, a cancel or a refusal the app does not ask again on
/// its own. In memory only, the app never runs two at once for one server,
/// and waits <see cref="RetryDelay"/> before asking again after a run that
/// recorded nothing (an unreachable server).
///
/// Every run is a child in the app's job object, so it ends with the app;
/// <see cref="StopAll"/> ends them at once. Ending a <c>--wait</c> does not
/// cancel its request: the CLI keeps it in its journal.
///
/// Made and used on the UI thread, like <see cref="SessionStore"/>.
/// </remarks>
public sealed class RemoteRenewalController : ObservableObject
{
    public static readonly TimeSpan HelpTimeout = TimeSpan.FromSeconds(20);
    /// <summary>The CLI waits 10 minutes from the request's first send, plus its last status read.</summary>
    public static readonly TimeSpan WaitTimeout = TimeSpan.FromMinutes(12);
    public static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(90);
    /// <summary>An expired session can still be renewed this long after its expiry (ADR-0074).</summary>
    public static readonly TimeSpan GraceWindow = TimeSpan.FromHours(24);
    /// <summary>After an automatic run that recorded no outcome, before the next one.</summary>
    public static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(5);
    /// <summary>First wait before contacting the server with <c>whoami</c> to settle a pending request.</summary>
    public static readonly TimeSpan ResumeInterval = TimeSpan.FromMinutes(1);
    /// <summary>Maximum wait between <c>whoami</c> resume checks while a request stays pending.</summary>
    public static readonly TimeSpan ResumeMaxInterval = TimeSpan.FromMinutes(10);
    /// <summary>Upper bound for <c>whoami</c> resume checks when <c>pending.expiresAt</c> is missing.</summary>
    public static readonly TimeSpan ResumeMaxWindow = TimeSpan.FromMinutes(15);
    /// <summary>How far before <c>pending.expiresAt</c> a final pre-expiry <c>whoami</c> check runs when backoff would overshoot expiry.</summary>
    public static readonly TimeSpan PreExpiryLead = TimeSpan.FromSeconds(5);

    private readonly Func<CliInvocation?> cli;
    private readonly Func<DateTimeOffset> clock;
    private readonly Func<string, bool>? isServerBusy;
    private readonly object gate = new();

    private RemoteRenewalCapabilities capabilities;
    private readonly Dictionary<string, RemoteRenewalCapabilities> known = [];
    private readonly Dictionary<string, Task<RemoteRenewalCapabilities?>> asking = [];
    private string? capabilityKey;

    private IReadOnlyList<ServerStatus>? servers;
    private DateTimeOffset? lastReadStarted;
    private DateTimeOffset? lastAppliedReadStarted;
    private bool startupDone;

    private sealed class Run(CliProcess process, bool automatic, string? credentialId, PendingRenewal? pending)
    {
        public CliProcess Process { get; } = process;
        public bool Automatic { get; } = automatic;
        public string? CredentialId { get; } = credentialId;
        public PendingRenewal? Pending { get; } = pending;
        /// <summary>The pending request (id and url) observed in <c>status --json</c> while this run was in flight.</summary>
        public PendingRenewal? SeenPending { get; set; }
        /// <summary>Ended by the app (Cancel, quitting): no outcome to show.</summary>
        public bool Stopped { get; set; }
    }

    private sealed record RecordedResult(
        string? CredentialId,
        RenewalResult Result,
        DateTimeOffset FinishedAt,
        string? RequestId,
        string? PendingUrl,
        DateTimeOffset? PendingRequestedAt);

    private sealed class ResumeState(
        string? credentialId,
        string requestId,
        DateTimeOffset createdAt,
        DateTimeOffset firstSeenAt,
        DateTimeOffset nextAt,
        TimeSpan delay,
        bool nextIsFinalPreExpiry,
        DateTimeOffset? expiresAt)
    {
        public string? CredentialId { get; } = credentialId;
        public string RequestId { get; } = requestId;
        public DateTimeOffset CreatedAt { get; } = createdAt;
        public DateTimeOffset FirstSeenAt { get; } = firstSeenAt;
        public DateTimeOffset NextAt { get; set; } = nextAt;
        public TimeSpan Delay { get; set; } = delay;
        public bool NextIsFinalPreExpiry { get; set; } = nextIsFinalPreExpiry;
        public bool FinalPreExpiryMade { get; set; }
        public DateTimeOffset? ExpiresAt { get; set; } = expiresAt;
    }

    private sealed class ResumeRun(CliProcess process)
    {
        public CliProcess Process { get; } = process;
        public bool Stopped { get; set; }
    }

    private readonly Dictionary<string, Run> running = [];
    private readonly HashSet<string> cancelling = [];
    /// <summary>The last result per server, for the session it was asked for.</summary>
    private readonly Dictionary<string, RecordedResult> results = [];
    /// <summary>When an automatic run for a session last ended, per server.</summary>
    private readonly Dictionary<string, (string? CredentialId, DateTimeOffset At)> autoTried = [];
    /// <summary>Bounded <c>whoami</c> resume schedule per server while a pending request stays set.</summary>
    private readonly Dictionary<string, ResumeState> resumeStates = [];
    private readonly Dictionary<string, ResumeRun> resuming = [];

    private enum Toggle { Enabling, Confirming, Disabling }
    private readonly Dictionary<string, Toggle> toggling = [];
    private readonly Dictionary<string, (string Url, DateTimeOffset? ExpiresAt)> confirming = [];
    private readonly Dictionary<string, CliProcess> enrollWaits = [];
    /// <summary>Enable/disable refusal messages, tied to the session they were for.</summary>
    private readonly Dictionary<string, (string? CredentialId, string Message)> toggleMessages = [];
    private bool cleaningUp;
    private string? cleanupMessage;
    /// <summary>Per server, from <c>session cleanup --json</c>'s answers.</summary>
    private readonly Dictionary<string, string> cleanupMessages = [];
    /// <summary>The app is quitting: no outcomes, no refreshes.</summary>
    private bool stopping;

    public RemoteRenewalController(Func<CliInvocation?> cli, Func<DateTimeOffset>? clock = null,
                                   Func<string, bool>? isServerBusy = null)
    {
        this.cli = cli;
        this.clock = clock ?? (() => DateTimeOffset.Now);
        this.isServerBusy = isServerBusy;
    }

    /// <summary>A run ended with an outcome; <c>true</c> when the app started it on its own.</summary>
    public event Action<RenewalResult, bool>? Finished;

    /// <summary>A run started: the request page appears in <c>status --json</c> once the CLI has sent it.</summary>
    public event Action<string>? Started;

    /// <summary>A command changed what <c>status --json</c> says: read it again.</summary>
    public event Action? NeedsRefresh;

    public RemoteRenewalCapabilities Capabilities { get => capabilities; private set => Set(ref capabilities, value); }

    // Whether the CLI has it

    /// <summary>
    /// Asks the CLI once per path and version (<c>varlatch help session</c>).
    /// Without a version, or with an older CLI, everything is hidden.
    /// </summary>
    public async Task CheckCapabilityAsync(ReleaseVersion? version)
    {
        if (version is not { } v || cli() is not { } invocation)
        {
            capabilityKey = null;
            Capabilities = RemoteRenewalCapabilities.None;
            return;
        }
        var key = invocation.Command.Path + "\n" + v;
        capabilityKey = key;
        if (!known.TryGetValue(key, out var found))
        {
            if (!asking.TryGetValue(key, out var task)) asking[key] = task = Ask(invocation);
            var answer = await task;
            asking.Remove(key);
            if (answer is { } a) known[key] = a;
            if (capabilityKey != key) return;
            found = answer ?? RemoteRenewalCapabilities.None;
        }
        Capabilities = found;
        if (servers is { } list) Evaluate(list, lastReadStarted);

        static async Task<RemoteRenewalCapabilities?> Ask(CliInvocation invocation)
        {
            var result = await invocation.RunAsync(["help", "session"], HelpTimeout);
            // A timeout or a failed start is not an answer: asked again next time.
            if (result.LaunchError is not null || result.TimedOut) return null;
            return RemoteRenewalCapabilities.FromHelp(result.Stdout + "\n" + result.Stderr);
        }
    }

    // The automatic run

    /// <summary>
    /// After each read of <c>status --json</c>: prunes stale results, starts
    /// the runs the rules ask for, and reconciles level-triggered <c>whoami</c>
    /// resume checks while a pending request stays set.
    /// </summary>
    /// <param name="readStartedAt">
    /// When the <c>status --json</c> command started; a 69/75 explanation is
    /// pruned only by a read started after that run finished, and a delayed
    /// read started before an already-applied read is ignored.
    /// </param>
    public void Evaluate(IReadOnlyList<ServerStatus> shown, DateTimeOffset? readStartedAt = null)
    {
        if (readStartedAt is { } started)
        {
            if (lastAppliedReadStarted is { } prev && started < prev) return;
            lastAppliedReadStarted = started;
        }
        servers = shown;
        lastReadStarted = readStartedAt;
        if (!Capabilities.Renew) return;
        var startup = !startupDone;
        startupDone = true;
        var now = clock();
        var readAt = readStartedAt ?? now;
        var present = shown.Select(s => s.Server).ToHashSet();
        List<CliProcess> toStop = [];
        var prunedResults = false;
        lock (gate)
        {
            foreach (var gone in resumeStates.Keys.Where(k => !present.Contains(k)).ToList())
                resumeStates.Remove(gone);
            foreach (var gone in resuming.Keys.Where(k => !present.Contains(k)).ToList())
            {
                var r = resuming[gone];
                r.Stopped = true;
                toStop.Add(r.Process);
                resuming.Remove(gone);
            }
            foreach (var gone in results.Keys.Where(k => !present.Contains(k)).ToList())
            {
                if (readAt > results[gone].FinishedAt)
                {
                    results.Remove(gone);
                    prunedResults = true;
                }
            }
            foreach (var gone in toggleMessages.Keys.Where(k => !present.Contains(k)).ToList())
                toggleMessages.Remove(gone);

            foreach (var server in shown)
            {
                var address = server.Server;
                var state = server.RemoteRenewal;
                if (running.TryGetValue(address, out var activeRun) && activeRun.CredentialId == server.CredentialId
                    && state.Pending is { } seenPending)
                {
                    activeRun.SeenPending = seenPending;
                }
                if (toggleMessages.TryGetValue(address, out var tm) && tm.CredentialId != server.CredentialId)
                    toggleMessages.Remove(address);
                if (results.TryGetValue(address, out var entry))
                {
                    if (entry.CredentialId != server.CredentialId)
                    {
                        results.Remove(address);
                        prunedResults = true;
                    }
                    else if (state.Pending is { } pending)
                    {
                        if (IsNewerPending(pending, entry, readAt))
                        {
                            results.Remove(address);
                            prunedResults = true;
                        }
                    }
                    else if (readAt > entry.FinishedAt && (IsPendingResult(entry.Result) || entry.Result.Outcome == "none"))
                    {
                        results.Remove(address);
                        prunedResults = true;
                    }
                }
            }
        }
        foreach (var process in toStop) process.Terminate();
        if (prunedResults) Announce(nameof(Results));

        foreach (var server in shown)
        {
            if (IsActionInFlight(server.Server)) continue;
            var state = server.RemoteRenewal;
            if (startup && state.Pending is not null && !state.Disabled && !HasPendingResult(server))
                Start(server, automatic: true);
            else if (ShouldAsk(server, now))
                Start(server, automatic: true);
        }
        ReconcileResumes(shown, now, readAt);
    }

    private bool IsActionInFlight(string server)
    {
        lock (gate)
            return running.ContainsKey(server) || cancelling.Contains(server)
                   || toggling.ContainsKey(server) || cleaningUp
                   || isServerBusy?.Invoke(server) == true;
    }

    /// <summary>
    /// Level-triggered timer tick: reconciles bounded <c>whoami</c> resume
    /// checks from the latest applied status without needing a new poll.
    /// </summary>
    public void Tick()
    {
        if (!Capabilities.Renew || servers is not { } shown) return;
        var now = clock();
        ReconcileResumes(shown, now, lastReadStarted ?? now);
    }

    private bool HasPendingResult(ServerStatus server)
    {
        lock (gate)
            return results.TryGetValue(server.Server, out var entry)
                   && entry.CredentialId == server.CredentialId
                   && IsPendingResult(entry.Result);
    }

    private static bool IsPendingResult(RenewalResult result) =>
        result.Outcome is "unreachable" or "pending" or "bad-proof"
        || result.ExitCode is RenewalExit.Unreachable or RenewalExit.Pending;

    private static bool IsNewerPending(PendingRenewal pending, RecordedResult entry, DateTimeOffset readAt)
    {
        if (pending.RequestedAt is { } requestedAt && requestedAt > entry.FinishedAt) return true;
        // A 69/75 (or any) explanation belongs to its own request id: never
        // show it on a row whose pending request id differs.
        var pendingId = RequestIdFromUrl(pending.Url);
        if (pendingId is not null && entry.RequestId is not null
            && !string.Equals(pendingId, entry.RequestId, StringComparison.Ordinal))
        {
            return true;
        }
        if (IsPendingResult(entry.Result)) return false;
        if (readAt > entry.FinishedAt) return true;
        if (pending.Url is { Length: > 0 } pendingUrl)
        {
            var entryUrl = entry.Result.Url ?? entry.PendingUrl;
            if (entryUrl is not { Length: > 0 } || !string.Equals(pendingUrl, entryUrl, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    internal static string? RequestIdFromUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            var path = uri.AbsolutePath.TrimEnd('/');
            var slash = path.LastIndexOf('/');
            var segment = slash >= 0 ? path[(slash + 1)..] : path;
            if (segment.Length > 0) return Uri.UnescapeDataString(segment);
        }
        return url;
    }

    private static string PendingKey(PendingRenewal pending) =>
        RequestIdFromUrl(pending.Url) ?? pending.RequestedAt?.ToString("O") ?? "";

    private static TimeSpan DoubleCapped(TimeSpan delay)
    {
        var doubled = TimeSpan.FromTicks(delay.Ticks * 2);
        return doubled > ResumeMaxInterval ? ResumeMaxInterval : doubled;
    }

    /// <summary>
    /// Schedules the next <c>whoami</c> at <c>min(candidate, expiresAt - 5s)</c>
    /// so backoff or a failed action never pushes the last check past expiry.
    /// </summary>
    private static (DateTimeOffset NextAt, bool IsFinalPreExpiry) ClampToExpiry(DateTimeOffset candidate, DateTimeOffset? expiresAt)
    {
        if (expiresAt is { } exp)
        {
            var lastChance = exp - PreExpiryLead;
            if (candidate >= lastChance) return (lastChance, true);
        }
        return (candidate, false);
    }

    /// <summary>
    /// Level-triggered resume reconciliation: per server, <c>whoami</c> is
    /// scheduled while <c>pending</c> is set and not expired and either a
    /// <c>--wait</c> or <c>--cancel</c> run for that request id ended 69/75,
    /// or the server is disabled. While an action runs for that server, the
    /// tick skips without tearing down the schedule.
    /// </summary>
    private void ReconcileResumes(IReadOnlyList<ServerStatus> shown, DateTimeOffset now, DateTimeOffset readAt)
    {
        List<(string Address, ResumeState State, DateTimeOffset? ExpiresAt)> toStart = [];
        lock (gate)
        {
            if (stopping) return;
            foreach (var server in shown)
            {
                var address = server.Server;
                var state = server.RemoteRenewal;
                if (running.ContainsKey(address) || cancelling.Contains(address)
                    || toggling.ContainsKey(address) || cleaningUp || resuming.ContainsKey(address)
                    || isServerBusy?.Invoke(address) == true)
                {
                    continue;
                }
                if (state.Pending is not { } pending)
                {
                    if (resumeStates.TryGetValue(address, out var stale) && readAt >= stale.CreatedAt
                        && !(results.TryGetValue(address, out var pendingEntry) && IsPendingResult(pendingEntry.Result)
                             && readAt <= pendingEntry.FinishedAt))
                    {
                        resumeStates.Remove(address);
                    }
                    continue;
                }
                if (pending.ExpiresAt is { } expiresAt && now >= expiresAt)
                {
                    resumeStates.Remove(address);
                    continue;
                }
                var requestId = PendingKey(pending);
                var hasPendingResult = results.TryGetValue(address, out var entry)
                    && entry.CredentialId == server.CredentialId
                    && IsPendingResult(entry.Result)
                    && !IsNewerPending(pending, entry, readAt)
                    && (entry.RequestId is null || string.Equals(entry.RequestId, requestId, StringComparison.Ordinal));
                var needed = state.Disabled || hasPendingResult;
                if (!needed)
                {
                    resumeStates.Remove(address);
                    continue;
                }
                if (!resumeStates.TryGetValue(address, out var rs)
                    || rs.CredentialId != server.CredentialId
                    || !string.Equals(rs.RequestId, requestId, StringComparison.Ordinal))
                {
                    DateTimeOffset candidate;
                    TimeSpan initialDelay;
                    if (hasPendingResult)
                    {
                        candidate = entry!.FinishedAt + ResumeInterval;
                        initialDelay = DoubleCapped(ResumeInterval);
                    }
                    else
                    {
                        candidate = now;
                        initialDelay = ResumeInterval;
                    }
                    var (initialNextAt, nextIsFinal) = ClampToExpiry(candidate, pending.ExpiresAt);
                    rs = new ResumeState(server.CredentialId, requestId, readAt, now, initialNextAt, initialDelay, nextIsFinal, pending.ExpiresAt);
                    resumeStates[address] = rs;
                }
                rs.ExpiresAt = pending.ExpiresAt;
                if (!rs.FinalPreExpiryMade && pending.ExpiresAt is { } expClamp)
                {
                    var lastChance = expClamp - PreExpiryLead;
                    if (rs.NextAt > lastChance)
                    {
                        rs.NextAt = lastChance;
                        rs.NextIsFinalPreExpiry = true;
                    }
                }
                if (pending.ExpiresAt is null && now - rs.FirstSeenAt >= ResumeMaxWindow)
                {
                    resumeStates.Remove(address);
                    continue;
                }
                if (rs.FinalPreExpiryMade || now < rs.NextAt) continue;
                toStart.Add((address, rs, pending.ExpiresAt));
            }
        }
        foreach (var (address, rs, expiresAt) in toStart)
            StartResume(address, rs, expiresAt);
    }

    private void StartResume(string address, ResumeState rs, DateTimeOffset? expiresAt)
    {
        if (cli() is not { } invocation) return;
        var process = invocation.Process(["whoami", "--server", address, "--json"]);
        var run = new ResumeRun(process);
        lock (gate)
        {
            if (stopping || running.ContainsKey(address) || cancelling.Contains(address)
                || toggling.ContainsKey(address) || cleaningUp || resuming.ContainsKey(address)
                || isServerBusy?.Invoke(address) == true)
                return;
            if (!resumeStates.TryGetValue(address, out var cur) || !ReferenceEquals(cur, rs))
                return;
            resuming[address] = run;
            // The final pre-expiry attempt counts only when actually launched.
            if (rs.NextIsFinalPreExpiry) rs.FinalPreExpiryMade = true;
        }
        Announce(nameof(Resuming));
        process.Start(CommandTimeout);
        _ = Finish();

        async Task Finish()
        {
            await process.WaitAsync();
            bool stopped;
            lock (gate)
            {
                stopped = run.Stopped;
                if (resuming.TryGetValue(address, out var current) && ReferenceEquals(current, run))
                    resuming.Remove(address);
                if (stopping) return;
                if (!stopped && resumeStates.TryGetValue(address, out var state) && ReferenceEquals(state, rs))
                {
                    var finishedAt = clock();
                    if (state.FinalPreExpiryMade)
                    {
                        state.NextAt = expiresAt ?? DateTimeOffset.MaxValue;
                    }
                    else
                    {
                        var (nextAt, isFinal) = ClampToExpiry(finishedAt + state.Delay, expiresAt ?? state.ExpiresAt);
                        state.Delay = DoubleCapped(state.Delay);
                        state.NextAt = nextAt;
                        state.NextIsFinalPreExpiry = isFinal;
                    }
                }
            }
            Announce(nameof(Resuming));
            if (!stopped) NeedsRefresh?.Invoke();
        }
    }

    /// <summary>Whether a bounded <c>whoami</c> resume check is running for <paramref name="server"/>.</summary>
    public bool IsResuming(string server)
    {
        lock (gate) return resuming.ContainsKey(server);
    }

    /// <summary>The servers with a <c>whoami</c> resume check in flight.</summary>
    public IReadOnlyList<string> Resuming
    {
        get { lock (gate) return resuming.Keys.Order().ToList(); }
    }

    /// <summary>
    /// Stops any running background <c>whoami</c> for <paramref name="server"/>
    /// (kill and wait) without tearing down its resume schedule, so at most one
    /// CLI child runs per server during a user action (Renew, Logout, etc.).
    /// </summary>
    public async Task StopResumeAsync(string server)
    {
        ResumeRun? active;
        lock (gate)
        {
            if (!resuming.Remove(server, out active)) return;
            active.Stopped = true;
        }
        active.Process.Terminate();
        await active.Process.WaitAsync();
        Announce(nameof(Resuming));
    }

    /// <summary>Whether the app asks for this session on its own now.</summary>
    public bool ShouldAsk(ServerStatus server, DateTimeOffset now)
    {
        var state = server.RemoteRenewal;
        if (!Capabilities.Renew || !Enrolled(server) || state.Pending is not null || state.LastOutcome is not null
            || state.ChainEndPending) return false;
        var health = server.Health(now);
        var due = health == SessionHealth.Expiring
                  || (health == SessionHealth.Expired && server.ExpiresAt is { } expired && now - expired <= GraceWindow);
        if (!due) return false;
        lock (gate)
        {
            if (cancelling.Contains(server.Server) || toggling.ContainsKey(server.Server) || cleaningUp
                || isServerBusy?.Invoke(server.Server) == true)
                return false;
            return !(autoTried.TryGetValue(server.Server, out var tried) && tried.CredentialId == server.CredentialId
                     && now - tried.At < RetryDelay);
        }
    }

    /// <summary>Enrolled, and not disabled for this session.</summary>
    public bool Enrolled(ServerStatus server) => server.RemoteRenewal.Enrolled && !server.RemoteRenewal.Disabled;

    public bool IsRunning(string server)
    {
        lock (gate) return running.ContainsKey(server);
    }

    /// <summary><b>Ask on phone</b>: a request of the person's own, once <c>retryAfter</c> has passed.</summary>
    public void AskOnPhone(ServerStatus server)
    {
        if (!Capabilities.Renew || !Enrolled(server) || IsRunning(server.Server)) return;
        if (RetryAfter(server) is { } after && after > clock()) return;
        Start(server, automatic: false);
    }

    private void Start(ServerStatus server, bool automatic)
    {
        var address = server.Server;
        if (cli() is not { } invocation)
        {
            Record(address, server.CredentialId, new RenewalResult(address, RenewalResult.Error, 127, Detail: "the varlatch CLI was not found"),
                   automatic, server.RemoteRenewal.Pending);
            return;
        }
        var process = invocation.Process(["session", "renew", "--remote", "--server", address, "--wait", "--json"]);
        var run = new Run(process, automatic, server.CredentialId, server.RemoteRenewal.Pending);
        ResumeRun? activeResume = null;
        lock (gate)
        {
            if (running.ContainsKey(address) || cancelling.Contains(address)
                || toggling.ContainsKey(address) || cleaningUp)
                return;
            running[address] = run;
            results.Remove(address);
            if (resuming.Remove(address, out activeResume)) activeResume.Stopped = true;
        }
        Announce(nameof(Running));
        if (activeResume is null)
        {
            process.Start(WaitTimeout);
            Started?.Invoke(address);
        }
        _ = Finish();

        async Task Finish()
        {
            if (activeResume is not null)
            {
                activeResume.Process.Terminate();
                await activeResume.Process.WaitAsync();
                Announce(nameof(Resuming));
                lock (gate)
                {
                    if (run.Stopped || stopping)
                    {
                        if (running.TryGetValue(address, out var cur) && ReferenceEquals(cur, run)) running.Remove(address);
                        return;
                    }
                }
                process.Start(WaitTimeout);
                Started?.Invoke(address);
            }
            var result = await process.WaitAsync();
            RenewalResult? parsed = null;
            bool stopped;
            lock (gate)
            {
                stopped = run.Stopped;
                var seen = run.SeenPending ?? run.Pending;
                if (running.TryGetValue(address, out var current) && ReferenceEquals(current, run)) running.Remove(address);
                var finishedAt = clock();
                // Any run, the person's too: when it recorded nothing, the
                // automatic one waits RetryDelay after it.
                autoTried[address] = (run.CredentialId, finishedAt);
                if (stopping) return;
                if (!stopped)
                {
                    parsed = RenewalResult.From(address, result);
                    RecordLocked(address, run.CredentialId, parsed, finishedAt, seen);
                }
            }
            if (parsed is not null)
            {
                Announce(nameof(Results));
                Finished?.Invoke(parsed, automatic);
            }
            Announce(nameof(Running));
            NeedsRefresh?.Invoke();
        }
    }

    private void Record(string server, string? credentialId, RenewalResult result, bool automatic, PendingRenewal? pending = null)
    {
        lock (gate) RecordLocked(server, credentialId, result, clock(), pending);
        Announce(nameof(Results));
        Finished?.Invoke(result, automatic);
    }

    private void RecordLocked(string server, string? credentialId, RenewalResult result, DateTimeOffset finishedAt, PendingRenewal? pending)
    {
        var requestId = result.RequestId ?? RequestIdFromUrl(result.Url) ?? RequestIdFromUrl(pending?.Url);
        var pendingUrl = result.Url ?? pending?.Url;
        var recorded = new RecordedResult(credentialId, result, finishedAt, requestId, pendingUrl, pending?.RequestedAt);
        results[server] = recorded;
        if (IsPendingResult(result) && resumeStates.TryGetValue(server, out var rs)
            && rs.CredentialId == credentialId
            && (requestId is null || string.Equals(rs.RequestId, requestId, StringComparison.Ordinal))
            && !rs.FinalPreExpiryMade)
        {
            var exp = pending?.ExpiresAt ?? rs.ExpiresAt;
            var (earliest, isFinal) = ClampToExpiry(finishedAt + ResumeInterval, exp);
            if (earliest > rs.NextAt)
            {
                rs.NextAt = earliest;
                if (isFinal) rs.NextIsFinalPreExpiry = true;
            }
            else if (exp is { } e && rs.NextAt > e - PreExpiryLead)
            {
                rs.NextAt = e - PreExpiryLead;
                rs.NextIsFinalPreExpiry = true;
            }
        }
    }

    /// <summary>The servers with a run in flight, for the debug state.</summary>
    public IReadOnlyList<string> Running
    {
        get { lock (gate) return running.Keys.Order().ToList(); }
    }

    /// <summary>The last results, for the debug state.</summary>
    public IReadOnlyDictionary<string, RenewalResult> Results
    {
        get { lock (gate) return results.ToDictionary(e => e.Key, e => e.Value.Result); }
    }

    /// <summary>The result of the last run for <paramref name="server"/>'s current session.</summary>
    public RenewalResult? LastResult(ServerStatus server) => LastEntry(server)?.Result;

    private RecordedResult? LastEntry(ServerStatus server)
    {
        lock (gate)
        {
            if (!results.TryGetValue(server.Server, out var r) || r.CredentialId != server.CredentialId) return null;
            if (server.RemoteRenewal.Pending is { } pending && IsNewerPending(pending, r, readAt: r.FinishedAt)) return null;
            return r;
        }
    }

    /// <summary>The later of the last run's and the CLI's journal's.</summary>
    private DateTimeOffset? RetryAfter(ServerStatus server)
    {
        var run = LastResult(server)?.RetryAfter;
        var recorded = server.RemoteRenewal.RetryAfter;
        if (run is null) return recorded;
        if (recorded is null) return run;
        return run > recorded ? run : recorded;
    }

    // Cancel

    /// <summary>
    /// Cancels the waiting request: ends the app's own <c>--wait</c> for the
    /// server first, then runs <c>session renew --remote --cancel</c>.
    /// </summary>
    public async Task CancelAsync(string server)
    {
        if (!Capabilities.Cancel) return;
        Run? run;
        ResumeRun? activeResume = null;
        var pending = PendingOf(server);
        lock (gate)
        {
            if (!cancelling.Add(server)) return;
            running.TryGetValue(server, out run);
            if (run is not null) run.Stopped = true;
            if (resuming.Remove(server, out activeResume)) activeResume.Stopped = true;
        }
        Announce(nameof(Running));
        if (activeResume is not null)
        {
            activeResume.Process.Terminate();
            await activeResume.Process.WaitAsync();
        }
        if (run is not null)
        {
            run.Process.Terminate();
            await run.Process.WaitAsync();
        }
        RenewalResult outcome;
        if (cli() is not { } invocation)
        {
            outcome = new RenewalResult(server, RenewalResult.Error, 127, Detail: "the varlatch CLI was not found");
        }
        else
        {
            var result = await invocation.RunAsync(["session", "renew", "--remote", "--cancel", "--server", server, "--json"], CommandTimeout);
            outcome = RenewalResult.From(server, result);
        }
        lock (gate)
        {
            cancelling.Remove(server);
            RecordLocked(server, run?.CredentialId ?? CredentialOf(server), outcome, clock(), run?.SeenPending ?? run?.Pending ?? pending);
        }
        Announce(nameof(Results));
        Finished?.Invoke(outcome, false);
        NeedsRefresh?.Invoke();
    }

    private string? CredentialOf(string server) => servers?.FirstOrDefault(s => s.Server == server)?.CredentialId;

    private PendingRenewal? PendingOf(string server) => servers?.FirstOrDefault(s => s.Server == server)?.RemoteRenewal.Pending;

    // Remote renewal: on/off

    /// <summary>
    /// On: <c>remote-renewal enable --no-wait --json</c> for the confirmation
    /// page, then <c>enable --json</c>, which waits until the person confirms
    /// it with a passkey or the confirmation expires. Off: <c>disable</c>.
    /// </summary>
    public async Task SetEnrolledAsync(string server, bool on)
    {
        if (!Capabilities.Enroll) return;
        Run? activeWait;
        ResumeRun? activeResume;
        lock (gate)
        {
            if (toggling.ContainsKey(server)) return;
            toggling[server] = on ? Toggle.Enabling : Toggle.Disabling;
            toggleMessages.Remove(server);
            running.TryGetValue(server, out activeWait);
            if (activeWait is not null) activeWait.Stopped = true;
            if (resuming.Remove(server, out activeResume)) activeResume.Stopped = true;
        }
        Announce(nameof(Toggling));
        if (activeResume is not null)
        {
            activeResume.Process.Terminate();
            await activeResume.Process.WaitAsync();
            Announce(nameof(Resuming));
        }
        if (activeWait is not null)
        {
            activeWait.Process.Terminate();
            await activeWait.Process.WaitAsync();
            lock (gate)
            {
                if (running.TryGetValue(server, out var current) && ReferenceEquals(current, activeWait))
                    running.Remove(server);
            }
            Announce(nameof(Running));
        }
        var credentialId = CredentialOf(server);
        string? message = null;
        if (cli() is not { } invocation)
        {
            message = "The varlatch CLI was not found.";
        }
        else if (!on)
        {
            var result = await invocation.RunAsync(["session", "remote-renewal", "disable", "--server", server], CommandTimeout);
            if (!result.Succeeded) message = DisableFailure(result);
        }
        else
        {
            message = await Enable(invocation, server);
        }
        lock (gate)
        {
            toggling.Remove(server);
            confirming.Remove(server);
            enrollWaits.Remove(server);
            if (message is not null) toggleMessages[server] = (credentialId, message);
        }
        Announce(nameof(Toggling));
        NeedsRefresh?.Invoke();
    }

    /// <summary>Turns it on; null when on, else why not.</summary>
    private async Task<string?> Enable(CliInvocation invocation, string server)
    {
        var first = await invocation.RunAsync(["session", "remote-renewal", "enable", "--server", server, "--no-wait", "--json"], CommandTimeout);
        var started = Enrollment.From(first);
        if (started.Status is "confirmed" or "already-enrolled") return null;
        if (started.Status != "pending") return started.Failure(first);
        var wait = invocation.Process(["session", "remote-renewal", "enable", "--server", server, "--json"]);
        lock (gate)
        {
            toggling[server] = Toggle.Confirming;
            if (started.Url is { } url) confirming[server] = (url, started.ExpiresAt);
            // Started under the lock, so StopEnrolling always finds it running.
            enrollWaits[server] = wait;
            wait.Start(WaitTimeout);
        }
        Announce(nameof(Toggling));
        var settled = await wait.WaitAsync();
        if (settled.Signaled && !settled.TimedOut) return null; // Stopped by the person: the enrollment stays staged.
        var end = Enrollment.From(settled);
        return end.Status is "confirmed" or "already-enrolled" ? null : end.Failure(settled);
    }

    /// <summary>Stops waiting for the confirmation. The CLI keeps the enrollment; turning it on again resumes it.</summary>
    public void StopEnrolling(string server)
    {
        CliProcess? wait;
        lock (gate) enrollWaits.TryGetValue(server, out wait);
        wait?.Terminate();
    }

    private sealed record Enrollment(string? Status, string? Url, DateTimeOffset? ExpiresAt, string? Rule, string? Message)
    {
        public static Enrollment From(CliResult result)
        {
            try
            {
                using var json = JsonDocument.Parse(result.Stdout.Trim() is { Length: > 0 } text ? text : "null");
                var root = json.RootElement;
                if (root.ValueKind == JsonValueKind.Object)
                {
                    var url = RemoteRenewalState.Text(root, "url");
                    return new Enrollment(RemoteRenewalState.Text(root, "status"),
                                          url is not null && BrowserController.IsWebLink(url) ? url : null,
                                          ServerStatus.ParseDate(RemoteRenewalState.Text(root, "expiresAt")),
                                          RemoteRenewalState.Text(root, "rule"), RemoteRenewalState.Text(root, "message"));
                }
            }
            catch (JsonException)
            {
                // Not JSON: an older CLI's usage, or a failure before the JSON.
            }
            return new Enrollment(null, null, null, null, null);
        }

        public string Failure(CliResult result)
        {
            if (result.LaunchError is not null) return "Remote renewal could not be turned on: " + result.LaunchError;
            if (result.TimedOut) return "Remote renewal could not be turned on: the CLI did not finish in time.";
            var status = Status ?? (result.ExitCode == RenewalExit.Unreachable ? "unreachable" : null);
            return RenewalText.EnableRefusal(status, Rule, Message ?? result.LastErrorLines(1), result.ExitCode);
        }
    }

    private static string DisableFailure(CliResult result)
    {
        if (result.LaunchError is not null) return "Remote renewal could not be turned off: " + result.LaunchError;
        return result.ExitCode switch
        {
            RenewalExit.Unreachable => "The server cannot be reached; remote renewal is unchanged.",
            RenewalExit.Denied => "The stored session was not accepted. Sign in again.",
            _ => "Remote renewal could not be turned off" + (result.LastErrorLines(1) is { Length: > 0 } d ? ": " + d : "."),
        };
    }

    /// <summary>The servers being turned on or off, for the debug state.</summary>
    public IReadOnlyList<string> Toggling
    {
        get { lock (gate) return toggling.Keys.Order().ToList(); }
    }

    // Chain end pending

    /// <summary><b>Clean up now</b>: <c>session cleanup --json</c>, which retries every server's pending chain end.</summary>
    public async Task CleanUpAsync()
    {
        if (!Capabilities.Cleanup) return;
        List<Run> activeWaits;
        List<ResumeRun> activeResumes;
        lock (gate)
        {
            if (cleaningUp) return;
            cleaningUp = true;
            cleanupMessage = null;
            cleanupMessages.Clear();
            activeWaits = [.. running.Values];
            foreach (var w in activeWaits) w.Stopped = true;
            running.Clear();
            activeResumes = [.. resuming.Values];
            foreach (var r in activeResumes) r.Stopped = true;
            resuming.Clear();
        }
        Announce(nameof(CleaningUp));
        if (activeResumes.Count > 0)
        {
            foreach (var r in activeResumes) r.Process.Terminate();
            await Task.WhenAll(activeResumes.Select(r => r.Process.WaitAsync()));
            Announce(nameof(Resuming));
        }
        if (activeWaits.Count > 0)
        {
            foreach (var w in activeWaits) w.Process.Terminate();
            await Task.WhenAll(activeWaits.Select(w => w.Process.WaitAsync()));
            Announce(nameof(Running));
        }
        string? message = null;
        if (cli() is not { } invocation)
        {
            message = "The varlatch CLI was not found.";
        }
        else
        {
            var result = await invocation.RunAsync(["session", "cleanup", "--json"], CommandTimeout);
            if (!result.Succeeded)
            {
                var left = result.LaunchError is null && !result.TimedOut && result.ExitCode == RenewalExit.Unreachable;
                message = left
                    ? CleanupAnswer(null)
                    : "Clean up failed" + (result.LastErrorLines(1) is { Length: > 0 } d ? ": " + d : ".");
                if (left)
                {
                    var answers = CleanupAnswers(result.Stdout);
                    lock (gate)
                        foreach (var (address, answer) in answers) cleanupMessages[address] = CleanupAnswer(answer);
                }
            }
        }
        lock (gate)
        {
            cleanupMessage = message;
            cleaningUp = false;
        }
        Announce(nameof(CleaningUp));
        NeedsRefresh?.Invoke();
    }

    public bool CleaningUp => cleaningUp;

    /// <summary>A chain end that is not finished, in plain words.</summary>
    private static string CleanupAnswer(string? answer) => answer switch
    {
        "not-tip" => "This machine's renewals have a newer session this computer does not hold. End it from the dashboard (Account, Sessions).",
        "too-old" => "The server is too old for remote renewal. The earlier sessions stay live until they expire or are ended from the dashboard.",
        _ => "Not finished yet. The CLI tries again by itself.",
    };

    /// <summary>The first unfinished answer per server, from <c>{"servers":[{"server","chainEnds":[{"answer"}]}]}</c>.</summary>
    private static Dictionary<string, string> CleanupAnswers(string stdout)
    {
        var found = new Dictionary<string, string>();
        try
        {
            using var json = JsonDocument.Parse(stdout.Trim() is { Length: > 0 } text ? text : "null");
            if (json.RootElement.ValueKind != JsonValueKind.Object
                || !json.RootElement.TryGetProperty("servers", out var servers) || servers.ValueKind != JsonValueKind.Array) return found;
            foreach (var server in servers.EnumerateArray())
            {
                if (server.ValueKind != JsonValueKind.Object || RemoteRenewalState.Text(server, "server") is not { } address
                    || !server.TryGetProperty("chainEnds", out var ends) || ends.ValueKind != JsonValueKind.Array) continue;
                foreach (var end in ends.EnumerateArray())
                {
                    if (end.ValueKind == JsonValueKind.Object && RemoteRenewalState.Text(end, "answer") is { } answer
                        && answer is not ("ended" or "dropped" or "unknown") && !found.ContainsKey(Key(address)))
                        found[Key(address)] = answer;
                }
            }
        }
        catch (JsonException)
        {
            // No answers: the general message.
        }
        return found;
    }

    private static string Key(string address) => address.TrimEnd('/');

    // Quitting

    /// <summary>Ends every run the app started; their requests stay in the CLI's journal.</summary>
    public void StopAll()
    {
        List<CliProcess> processes;
        lock (gate)
        {
            stopping = true;
            foreach (var run in running.Values) run.Stopped = true;
            foreach (var run in resuming.Values) run.Stopped = true;
            processes = [.. running.Values.Select(r => r.Process), .. resuming.Values.Select(r => r.Process), .. enrollWaits.Values];
        }
        foreach (var process in processes) process.Terminate();
    }

    // The row

    /// <summary>What <paramref name="server"/>'s row shows.</summary>
    public RenewalRow Row(ServerStatus server, DateTimeOffset now)
    {
        var caps = Capabilities;
        if (!caps.Renew) return RenewalRow.Hidden;
        var state = server.RemoteRenewal;
        var address = server.Server;
        bool isRunning, isCancelling, busy;
        (string Url, DateTimeOffset? ExpiresAt)? confirm = null;
        string? toggleMessage = null;
        string? cleanupFor;
        lock (gate)
        {
            isRunning = running.ContainsKey(address);
            isCancelling = cancelling.Contains(address);
            busy = toggling.ContainsKey(address);
            if (confirming.TryGetValue(address, out var c)) confirm = c;
            if (toggleMessages.TryGetValue(address, out var tm) && tm.CredentialId == server.CredentialId)
                toggleMessage = tm.Message;
            cleanupFor = cleanupMessages.GetValueOrDefault(Key(address));
        }
        var entry = LastEntry(server);
        var last = entry?.Result;
        var pendingClearedByLast = state.Pending is not null && last is not null && !IsPendingResult(last);
        var pendingUrlFromLast = last is not null && IsPendingResult(last) ? (last.Url ?? entry!.PendingUrl) : null;
        var hasPending = (state.Pending is not null && !pendingClearedByLast)
                         || (last is not null && IsPendingResult(last) && (last.Outcome == "pending" || pendingUrlFromLast is not null));
        // A request in the CLI's journal that a run of the app's left behind
        // (unreachable, or still waiting at the end of --wait) shows that run's
        // explanation while keeping the request page link and Cancel.
        var waiting = (isRunning || (state.Pending is not null && last is null)) && !isCancelling;
        var rawUrl = pendingClearedByLast
            ? null
            : state.Pending?.Url ?? pendingUrlFromLast;
        var waitingUrl = !isCancelling && (waiting || hasPending) && rawUrl is not null && BrowserController.IsWebLink(rawUrl)
            ? rawUrl
            : null;

        string? outcome = null;
        var outcomeError = false;
        if (!waiting && !isCancelling)
        {
            var (name, rule, detail) = last is not null && last.Outcome != "none"
                ? (last.Outcome, last.Rule, last.Detail)
                : (state.LastOutcome, null, null);
            outcome = RenewalText.Outcome(name, rule, detail);
            outcomeError = outcome is not null && !RenewalText.IsGood(name);
        }
        var retryAfter = RetryAfter(server);
        var enrolled = Enrolled(server);
        var disabled = state.Disabled;
        var askable = enrolled && !isRunning && !isCancelling && (outcome is not null || hasPending);
        var waitingForRetry = retryAfter is { } r && r > now;
        return new RenewalRow
        {
            Visible = true,
            Waiting = waiting,
            WaitingUrl = waitingUrl,
            CanCancel = caps.Cancel && !isCancelling && (isRunning || hasPending),
            Cancelling = isCancelling,
            OutcomeText = outcome,
            OutcomeIsError = outcomeError,
            ShowAskOnPhone = askable,
            AskOnPhoneEnabled = askable && !waitingForRetry,
            AskOnPhoneNote = askable && waitingForRetry ? RenewalText.AskAgainAfter(retryAfter!.Value, now) : null,
            ShowToggle = caps.Enroll,
            ToggleOn = enrolled,
            Disabled = disabled,
            DisabledNote = disabled ? RenewalText.Disabled : null,
            ToggleBusy = busy,
            ConfirmUrl = confirm?.Url,
            ConfirmExpiresAt = confirm?.ExpiresAt,
            ToggleMessage = busy ? null : toggleMessage,
            ChainEndPending = state.ChainEndPending,
            CanCleanUp = state.ChainEndPending && caps.Cleanup && !cleaningUp,
            CleaningUp = state.ChainEndPending && cleaningUp,
            CleanupMessage = state.ChainEndPending ? cleanupFor ?? cleanupMessage : null,
        };
    }
}
