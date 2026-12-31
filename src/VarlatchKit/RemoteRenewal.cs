using System.Globalization;
using System.Text.Json;

namespace VarlatchKit;

// Renewing a machine's session from another device, such as a phone
// (Varlatch ADR-0074). The app talks to the CLI only: it reads the state from
// `status --json`, which stays offline, and runs `session renew --remote`,
// `session remote-renewal enable|disable`, `session cleanup`, and `whoami`.
// The CLI's journal is the memory of what was already asked for; the app keeps
// nothing of it on disk.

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
/// <param name="CanAsk">What the server said when it last refused this session: whether it may still ask. Null until then.</param>
public sealed record RemoteRenewalState(bool Enrolled, PendingRenewal? Pending, string? LastOutcome,
                                        DateTimeOffset? RetryAfter, bool ChainEndPending, bool Disabled = false, bool? CanAsk = null)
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
            Flag(e, "disabled"),
            e.TryGetProperty("canAsk", out var ask) && ask.ValueKind is JsonValueKind.True or JsonValueKind.False ? ask.GetBoolean() : null);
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

    /// <summary>A user action (Cancel, Enable, Disable, Cleanup, Sign-in, Logout) holds or is queued on this server.</summary>
    public bool Working { get; init; }

    /// <summary>A request waits: "Waiting for approval on another device".</summary>
    public bool Waiting { get; init; }
    /// <summary>The request page, opened on a click; kept while a pending request stays in the journal.</summary>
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
    public bool ToggleEnabled => ShowToggle && !ToggleBusy && !Disabled && !Working;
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
/// Every CLI child for a server (--wait, whoami, cancel, enable, disable,
/// cleanup, sign-in, logout) runs only while holding that server's
/// <see cref="SemaphoreSlim"/>. Background work (--wait and whoami) runs with a
/// <see cref="CancellationToken"/>; user actions cancel the server's background
/// tokens, await the semaphore, and then run. Global cleanup acquires every
/// server's semaphore in sorted address order.
///
/// Every child runs in the app's job object, so it ends with the app;
/// <see cref="StopAll"/> cancels them all at once. Ending a <c>--wait</c> does
/// not cancel its request: the CLI keeps it in its journal.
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
    /// <summary>How far before <c>pending.expiresAt</c> the final pre-expiry <c>whoami</c> check is armed.</summary>
    public static readonly TimeSpan PreExpiryLead = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan MaxTimerDelay = TimeSpan.FromDays(1);
    private static readonly TimeSpan TimerJitterTolerance = TimeSpan.FromMilliseconds(250);

    private readonly Func<CliInvocation?> cli;
    private readonly Func<DateTimeOffset> clock;
    private readonly Func<TimeSpan, Action, IDisposable> scheduleOneShot;
    private readonly object gate = new();

    private RemoteRenewalCapabilities capabilities;
    private readonly Dictionary<string, RemoteRenewalCapabilities> known = [];
    private readonly Dictionary<string, Task<RemoteRenewalCapabilities?>> asking = [];
    private string? capabilityKey;

    private IReadOnlyList<ServerStatus>? servers;
    private DateTimeOffset? lastReadStarted;
    private DateTimeOffset? lastAppliedReadStarted;
    private bool startupDone;

    private sealed class WaitRun(string address, bool automatic, string? credentialId, PendingRenewal? pending)
    {
        public string Address { get; } = address;
        public bool Automatic { get; } = automatic;
        public string? CredentialId { get; } = credentialId;
        public PendingRenewal? Pending { get; } = pending;
        /// <summary>The pending request (id and url) observed in <c>status --json</c> while this wait ran.</summary>
        public PendingRenewal? SeenPending { get; set; }
    }

    /// <summary>One serializer per server address (normalized by <see cref="Key"/>).</summary>
    private sealed class ServerSlot
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        /// <summary>Interruptible work (--wait or whoami) holding or waiting on <see cref="Gate"/>.</summary>
        public List<CancellationTokenSource> Interruptibles { get; } = [];
        /// <summary>Active or queued user actions (Cancel, Disable, Enable, CleanUp, Renew, Logout).</summary>
        public int UserActions { get; set; }
        /// <summary>Active --wait metadata while holding <see cref="Gate"/>.</summary>
        public WaitRun? ActiveWait { get; set; }
        /// <summary>Server address while a background <c>whoami</c> holds <see cref="Gate"/>.</summary>
        public string? ResumingAddress { get; set; }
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

    private readonly Dictionary<string, ServerSlot> slots = [];
    private readonly HashSet<string> cancelling = [];
    /// <summary>The last result per server, for the session it was asked for.</summary>
    private readonly Dictionary<string, RecordedResult> results = [];
    /// <summary>When a --wait run for a session last ended, per server.</summary>
    private readonly Dictionary<string, (string? CredentialId, DateTimeOffset At)> autoTried = [];
    /// <summary>Bounded <c>whoami</c> resume schedule per server while a pending request stays set.</summary>
    private readonly Dictionary<string, ResumeState> resumeStates = [];
    /// <summary>Dedicated one-shot pre-expiry timers armed for <c>expiresAt - 5s</c>, per server.</summary>
    private readonly Dictionary<string, (string RequestId, DateTimeOffset ExpiresAt, IDisposable Timer)> preExpiryTimers = [];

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
                                   Func<TimeSpan, Action, IDisposable>? scheduleOneShot = null)
    {
        this.cli = cli;
        this.clock = clock ?? (() => DateTimeOffset.Now);
        this.scheduleOneShot = scheduleOneShot ?? DefaultOneShot;
    }

    private static IDisposable DefaultOneShot(TimeSpan delay, Action callback)
    {
        var due = delay <= TimeSpan.Zero ? TimeSpan.Zero : delay > MaxTimerDelay ? MaxTimerDelay : delay;
        return new Timer(_ => callback(), null, due, Timeout.InfiniteTimeSpan);
    }

    /// <summary>A run ended with an outcome; <c>true</c> when the app started it on its own.</summary>
    public event Action<RenewalResult, bool>? Finished;

    /// <summary>A run started: the request page appears in <c>status --json</c> once the CLI has sent it.</summary>
    public event Action<string>? Started;

    /// <summary>A command changed what <c>status --json</c> says: read it again.</summary>
    public event Action? NeedsRefresh;

    public RemoteRenewalCapabilities Capabilities { get => capabilities; private set => Set(ref capabilities, value); }

    private ServerSlot SlotForLocked(string server)
    {
        var key = Key(server);
        if (!slots.TryGetValue(key, out var slot)) slots[key] = slot = new ServerSlot();
        return slot;
    }

    private static List<CancellationTokenSource> DrainInterruptiblesLocked(ServerSlot slot)
    {
        if (slot.Interruptibles.Count == 0) return [];
        var copy = new List<CancellationTokenSource>(slot.Interruptibles);
        slot.Interruptibles.Clear();
        return copy;
    }

    private static void CancelAll(List<CancellationTokenSource> sources)
    {
        foreach (var cts in sources)
        {
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    private static void DisposeTimers(List<IDisposable> timers)
    {
        foreach (var timer in timers) timer.Dispose();
    }

    private static async Task<CliResult> RunProcessAsync(CliProcess process, TimeSpan timeout, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return new CliResult(127) { Signaled = true };
        using var reg = ct.Register(() => process.Terminate());
        if (ct.IsCancellationRequested) return new CliResult(127) { Signaled = true };
        process.Start(timeout);
        if (ct.IsCancellationRequested) process.Terminate();
        return await process.WaitAsync();
    }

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

    // The automatic run and level-triggered background resume

    /// <summary>
    /// After each read of <c>status --json</c>: prunes stale results, arms
    /// pre-expiry timers, starts automatic runs, and reconciles level-triggered
    /// <c>whoami</c> resume checks while a pending request stays set.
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
        var presentKeys = shown.Select(s => Key(s.Server)).ToHashSet();
        List<CancellationTokenSource> toCancel = [];
        List<IDisposable> timersToDispose = [];
        var prunedResults = false;
        lock (gate)
        {
            foreach (var gone in resumeStates.Keys.Where(k => !present.Contains(k)).ToList())
                resumeStates.Remove(gone);
            foreach (var gone in preExpiryTimers.Keys.Where(k => !present.Contains(k)).ToList())
            {
                timersToDispose.Add(preExpiryTimers[gone].Timer);
                preExpiryTimers.Remove(gone);
            }
            foreach (var (slotKey, slot) in slots)
            {
                if (!presentKeys.Contains(slotKey) && slot.ResumingAddress is not null)
                    toCancel.AddRange(DrainInterruptiblesLocked(slot));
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
                var slot = SlotForLocked(address);
                if (slot.ActiveWait is { } activeWait && activeWait.CredentialId == server.CredentialId
                    && state.Pending is { } seenPending)
                {
                    activeWait.SeenPending = seenPending;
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
                // Arm/re-arm the dedicated one-shot pre-expiry timer on each status read;
                // cancel when pending clears, expires, or the request id changes.
                if (preExpiryTimers.Remove(address, out var oldTimer))
                    timersToDispose.Add(oldTimer.Timer);
                if (!stopping && state.Pending is { ExpiresAt: { } exp } pendingForTimer && exp > now)
                {
                    var reqId = PendingKey(pendingForTimer);
                    var delay = (exp - PreExpiryLead) - now;
                    if (delay > TimeSpan.Zero)
                    {
                        var capturedAddress = address;
                        var capturedId = reqId;
                        var timer = scheduleOneShot(delay, () => OnPreExpiryTimer(capturedAddress, capturedId));
                        preExpiryTimers[address] = (reqId, exp, timer);
                    }
                }
            }
        }
        CancelAll(toCancel);
        DisposeTimers(timersToDispose);
        if (prunedResults) Announce(nameof(Results));

        foreach (var server in shown)
        {
            if (IsBusyLocked(server.Server)) continue;
            var state = server.RemoteRenewal;
            if (startup && state.Pending is not null && !state.Disabled && !HasPendingResult(server))
                StartAutomatic(server);
            else if (ShouldAsk(server, now))
                StartAutomatic(server);
        }
        ReconcileResumes(shown, now, readAt);
    }

    private void OnPreExpiryTimer(string address, string requestId)
    {
        if (!Capabilities.Renew || servers is not { } shown) return;
        var now = clock();
        lock (gate)
        {
            if (stopping) return;
            if (preExpiryTimers.TryGetValue(address, out var armed) && string.Equals(armed.RequestId, requestId, StringComparison.Ordinal))
            {
                armed.Timer.Dispose();
                preExpiryTimers.Remove(address);
            }
        }
        ReconcileResumes(shown, now, lastReadStarted ?? now, preExpiryTriggerServer: address, preExpiryRequestId: requestId);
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

    private bool IsBusyLocked(string server)
    {
        lock (gate)
        {
            if (cleaningUp || stopping) return true;
            if (!slots.TryGetValue(Key(server), out var slot)) return false;
            return slot.UserActions > 0 || slot.ActiveWait is not null || slot.ResumingAddress is not null || slot.Gate.CurrentCount == 0;
        }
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

    private void ReconcileResumesForKeys(IEnumerable<string> serverKeys)
    {
        if (!Capabilities.Renew || servers is not { } shown) return;
        var filter = serverKeys.ToHashSet(StringComparer.Ordinal);
        if (filter.Count == 0) return;
        var now = clock();
        ReconcileResumes(shown, now, lastReadStarted ?? now, onlyServerKeys: filter);
    }

    /// <summary>
    /// Level-triggered resume reconciliation: eligible whenever <c>pending</c>
    /// is set, not expired, not already closed by a terminal result for that
    /// exact stale pending, and nothing holds the server's semaphore.
    /// Does not require a prior 69/75 result.
    /// </summary>
    private void ReconcileResumes(IReadOnlyList<ServerStatus> shown, DateTimeOffset now, DateTimeOffset readAt,
                                  string? preExpiryTriggerServer = null, string? preExpiryRequestId = null,
                                  HashSet<string>? onlyServerKeys = null)
    {
        List<(string Address, ServerSlot Slot, ResumeState State, DateTimeOffset? ExpiresAt, CancellationTokenSource Cts, CliInvocation Invocation)> toStart = [];
        lock (gate)
        {
            if (stopping || cleaningUp) return;
            foreach (var server in shown)
            {
                var address = server.Server;
                if (onlyServerKeys is not null && !onlyServerKeys.Contains(Key(address))) continue;
                var state = server.RemoteRenewal;
                var slot = SlotForLocked(address);
                if (slot.UserActions > 0 || slot.ActiveWait is not null || slot.ResumingAddress is not null || slot.Gate.CurrentCount == 0)
                {
                    // Skip while any action holds the server; never tear down the schedule.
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
                // Do not run whoami on a stale pre-refresh pending snapshot right after
                // a terminal outcome (such as Cancel succeeding or --wait approving).
                if (results.TryGetValue(address, out var terminalEntry)
                    && terminalEntry.CredentialId == server.CredentialId
                    && !IsPendingResult(terminalEntry.Result)
                    && !IsNewerPending(pending, terminalEntry, readAt))
                {
                    resumeStates.Remove(address);
                    continue;
                }
                var requestId = PendingKey(pending);
                if (!resumeStates.TryGetValue(address, out var rs)
                    || rs.CredentialId != server.CredentialId
                    || !string.Equals(rs.RequestId, requestId, StringComparison.Ordinal))
                {
                    var hasPriorAttempt =
                        (results.TryGetValue(address, out var prevEntry)
                         && prevEntry.CredentialId == server.CredentialId
                         && IsPendingResult(prevEntry.Result)
                         && !IsNewerPending(pending, prevEntry, readAt)
                         && (prevEntry.RequestId is null || string.Equals(prevEntry.RequestId, requestId, StringComparison.Ordinal)));
                    DateTimeOffset candidate;
                    TimeSpan initialDelay;
                    if (hasPriorAttempt)
                    {
                        candidate = prevEntry!.FinishedAt + ResumeInterval;
                        initialDelay = DoubleCapped(ResumeInterval);
                    }
                    else if (autoTried.TryGetValue(address, out var tried) && tried.CredentialId == server.CredentialId)
                    {
                        candidate = tried.At + ResumeInterval;
                        initialDelay = DoubleCapped(ResumeInterval);
                    }
                    else if (state.Disabled)
                    {
                        candidate = now;
                        initialDelay = ResumeInterval;
                    }
                    else
                    {
                        candidate = now + ResumeInterval;
                        initialDelay = DoubleCapped(ResumeInterval);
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
                if (rs.FinalPreExpiryMade) continue;
                if (!stopping && pending.ExpiresAt is { } expArm && expArm > now)
                {
                    var delay = (expArm - PreExpiryLead) - now;
                    if (delay > TimeSpan.Zero && !preExpiryTimers.ContainsKey(address))
                    {
                        var capturedAddress = address;
                        var capturedId = requestId;
                        var timer = scheduleOneShot(delay, () => OnPreExpiryTimer(capturedAddress, capturedId));
                        preExpiryTimers[address] = (requestId, expArm, timer);
                    }
                }
                var fromPreExpiry = preExpiryTriggerServer == address
                                    && string.Equals(preExpiryRequestId, requestId, StringComparison.Ordinal)
                                    && pending.ExpiresAt is { } expTrig
                                    && now >= expTrig - PreExpiryLead - TimerJitterTolerance;
                if (now < rs.NextAt && !fromPreExpiry) continue;
                if (cli() is not { } invocation) continue;
                if (!slot.Gate.Wait(0)) continue;

                var cts = new CancellationTokenSource();
                slot.Interruptibles.Add(cts);
                slot.ResumingAddress = address;
                if (rs.NextIsFinalPreExpiry || fromPreExpiry)
                {
                    rs.NextIsFinalPreExpiry = true;
                    rs.FinalPreExpiryMade = true;
                }
                toStart.Add((address, slot, rs, pending.ExpiresAt, cts, invocation));
            }
        }
        foreach (var item in toStart)
        {
            Announce(nameof(Resuming));
            _ = RunWhoamiHoldingGateAsync(item.Address, item.Slot, item.State, item.ExpiresAt, item.Cts, item.Invocation);
        }
    }

    private async Task RunWhoamiHoldingGateAsync(string address, ServerSlot slot, ResumeState rs, DateTimeOffset? expiresAt,
                                                 CancellationTokenSource cts, CliInvocation invocation)
    {
        var cancelled = false;
        try
        {
            var process = invocation.Process(["whoami", "--server", address, "--json"]);
            var result = await RunProcessAsync(process, CommandTimeout, cts.Token);
            lock (gate)
            {
                cancelled = cts.IsCancellationRequested || stopping;
                if (cancelled)
                {
                    // If a user action killed a pre-expiry check before it finished,
                    // do not count that attempt as made.
                    if (!stopping && result.Signaled && rs.NextIsFinalPreExpiry)
                        rs.FinalPreExpiryMade = false;
                }
                else if (resumeStates.TryGetValue(address, out var state) && ReferenceEquals(state, rs))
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
        }
        finally
        {
            lock (gate)
            {
                slot.ResumingAddress = null;
                slot.Interruptibles.Remove(cts);
            }
            cts.Dispose();
            slot.Gate.Release();
            Announce(nameof(Resuming));
            if (!cancelled) NeedsRefresh?.Invoke();
        }
    }

    /// <summary>Whether a bounded <c>whoami</c> resume check is running for <paramref name="server"/>.</summary>
    public bool IsResuming(string server)
    {
        lock (gate) return slots.TryGetValue(Key(server), out var slot) && slot.ResumingAddress is not null;
    }

    /// <summary>The servers with a <c>whoami</c> resume check in flight.</summary>
    public IReadOnlyList<string> Resuming
    {
        get { lock (gate) return slots.Values.Where(s => s.ResumingAddress is not null).Select(s => s.ResumingAddress!).Order().ToList(); }
    }

    /// <summary>Whether a user action holds or is queued on <paramref name="server"/>.</summary>
    public bool IsWorking(string server)
    {
        lock (gate) return cleaningUp || (slots.TryGetValue(Key(server), out var slot) && slot.UserActions > 0);
    }

    /// <summary>
    /// Acquires exclusive ownership of <paramref name="server"/>'s serializer
    /// for an external user action (such as browser sign-in, device sign-in, or
    /// logout), cancelling any running background work first. Dispose the
    /// returned handle when the action finishes.
    /// </summary>
    public async Task<IDisposable> AcquireServerAsync(string server)
    {
        var key = Key(server);
        ServerSlot slot;
        List<CancellationTokenSource> toCancel;
        lock (gate)
        {
            slot = SlotForLocked(key);
            slot.UserActions++;
            toCancel = DrainInterruptiblesLocked(slot);
        }
        CancelAll(toCancel);
        Announce(nameof(Running));
        await slot.Gate.WaitAsync();
        return new ServerLease(this, key, slot);
    }

    /// <summary>
    /// Acquires exclusive ownership of every known server's serializer (plus
    /// <paramref name="additionalServers"/>) in sorted address order, cancelling
    /// any running background work first. Used by multi-server CLI actions such
    /// as <c>status --probe</c>.
    /// </summary>
    public async Task<IDisposable> AcquireAllServersAsync(IEnumerable<string>? additionalServers = null)
    {
        List<(string Key, ServerSlot Slot)> ordered = [];
        List<CancellationTokenSource> toCancel = [];
        lock (gate)
        {
            var allKeys = new SortedSet<string>(slots.Keys, StringComparer.Ordinal);
            if (servers is not null)
            {
                foreach (var s in servers) allKeys.Add(Key(s.Server));
            }
            if (additionalServers is not null)
            {
                foreach (var s in additionalServers)
                {
                    if (!string.IsNullOrWhiteSpace(s)) allKeys.Add(Key(s));
                }
            }
            foreach (var key in allKeys)
            {
                var slot = SlotForLocked(key);
                slot.UserActions++;
                toCancel.AddRange(DrainInterruptiblesLocked(slot));
                ordered.Add((key, slot));
            }
        }
        if (ordered.Count == 0) return NoOpDisposable.Instance;
        CancelAll(toCancel);
        Announce(nameof(Running));
        var acquired = new List<(string Key, ServerSlot Slot)>(ordered.Count);
        try
        {
            foreach (var entry in ordered)
            {
                await entry.Slot.Gate.WaitAsync();
                acquired.Add(entry);
            }
        }
        catch
        {
            lock (gate)
            {
                foreach (var entry in ordered) entry.Slot.UserActions--;
            }
            for (var i = acquired.Count - 1; i >= 0; i--)
                acquired[i].Slot.Gate.Release();
            Announce(nameof(Running));
            throw;
        }
        return new MultiServerLease(this, acquired);
    }

    private sealed class NoOpDisposable : IDisposable
    {
        public static readonly NoOpDisposable Instance = new();
        public void Dispose() { }
    }

    private sealed class ServerLease(RemoteRenewalController owner, string key, ServerSlot slot) : IDisposable
    {
        private int disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            lock (owner.gate) slot.UserActions--;
            slot.Gate.Release();
            owner.Announce(nameof(Running));
            owner.ReconcileResumesForKeys([key]);
        }
    }

    private sealed class MultiServerLease(RemoteRenewalController owner, List<(string Key, ServerSlot Slot)> acquired) : IDisposable
    {
        private int disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            lock (owner.gate)
            {
                foreach (var entry in acquired) entry.Slot.UserActions--;
            }
            for (var i = acquired.Count - 1; i >= 0; i--)
                acquired[i].Slot.Gate.Release();
            owner.Announce(nameof(Running));
            owner.ReconcileResumesForKeys(acquired.Select(e => e.Key));
        }
    }

    /// <summary>
    /// Stops any running background work for <paramref name="server"/> (kill
    /// and wait) without tearing down its resume schedule.
    /// </summary>
    public async Task StopResumeAsync(string server)
    {
        ServerSlot slot;
        List<CancellationTokenSource> toCancel;
        lock (gate)
        {
            slot = SlotForLocked(server);
            slot.UserActions++;
            toCancel = DrainInterruptiblesLocked(slot);
        }
        CancelAll(toCancel);
        await slot.Gate.WaitAsync();
        lock (gate) slot.UserActions--;
        slot.Gate.Release();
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
            if (cleaningUp || stopping) return false;
            if (slots.TryGetValue(Key(server.Server), out var slot)
                && (slot.UserActions > 0 || slot.ActiveWait is not null || slot.ResumingAddress is not null || slot.Gate.CurrentCount == 0))
                return false;
            return !(autoTried.TryGetValue(server.Server, out var tried) && tried.CredentialId == server.CredentialId
                     && now - tried.At < RetryDelay);
        }
    }

    /// <summary>Enrolled, and not disabled for this session.</summary>
    public bool Enrolled(ServerStatus server) => server.RemoteRenewal.Enrolled && !server.RemoteRenewal.Disabled;

    public bool IsRunning(string server)
    {
        lock (gate) return slots.TryGetValue(Key(server), out var slot) && slot.ActiveWait is not null;
    }

    /// <summary><b>Ask on phone</b>: a request of the person's own, once <c>retryAfter</c> has passed.</summary>
    public void AskOnPhone(ServerStatus server)
    {
        if (!Capabilities.Renew || !Enrolled(server)) return;
        if (RetryAfter(server) is { } after && after > clock()) return;
        StartManual(server);
    }

    private void StartAutomatic(ServerStatus server)
    {
        var address = server.Server;
        if (cli() is not { } invocation)
        {
            Record(address, server.CredentialId, new RenewalResult(address, RenewalResult.Error, 127, Detail: "the varlatch CLI was not found"),
                   automatic: true, server.RemoteRenewal.Pending);
            return;
        }
        ServerSlot slot;
        WaitRun wait;
        CancellationTokenSource cts;
        lock (gate)
        {
            if (stopping || cleaningUp) return;
            slot = SlotForLocked(address);
            if (slot.UserActions > 0 || slot.ActiveWait is not null || slot.ResumingAddress is not null || !slot.Gate.Wait(0))
                return;
            cts = new CancellationTokenSource();
            slot.Interruptibles.Add(cts);
            wait = new WaitRun(address, automatic: true, server.CredentialId, server.RemoteRenewal.Pending);
            slot.ActiveWait = wait;
            results.Remove(address);
        }
        Announce(nameof(Running));
        _ = RunWaitHoldingGateAsync(address, slot, wait, cts, invocation);
    }

    private void StartManual(ServerStatus server)
    {
        var address = server.Server;
        if (cli() is not { } invocation)
        {
            Record(address, server.CredentialId, new RenewalResult(address, RenewalResult.Error, 127, Detail: "the varlatch CLI was not found"),
                   automatic: false, server.RemoteRenewal.Pending);
            return;
        }
        ServerSlot slot;
        CancellationTokenSource cts;
        List<CancellationTokenSource> toCancel = [];
        WaitRun? immediateWait = null;
        lock (gate)
        {
            if (stopping || cleaningUp) return;
            slot = SlotForLocked(address);
            if (slot.ActiveWait is not null || slot.UserActions > 0) return;
            if (slot.Gate.Wait(0))
            {
                cts = new CancellationTokenSource();
                slot.Interruptibles.Add(cts);
                immediateWait = new WaitRun(address, automatic: false, server.CredentialId, server.RemoteRenewal.Pending);
                slot.ActiveWait = immediateWait;
                results.Remove(address);
            }
            else
            {
                // Handing off from a running background whoami: cancel it, register
                // our own interruptible token (so a concurrent Disable/Cancel aborts
                // us cleanly without hanging), and await the semaphore.
                toCancel = DrainInterruptiblesLocked(slot);
                cts = new CancellationTokenSource();
                slot.Interruptibles.Add(cts);
            }
        }
        if (immediateWait is not null)
        {
            Announce(nameof(Running));
            _ = RunWaitHoldingGateAsync(address, slot, immediateWait, cts, invocation);
            return;
        }
        CancelAll(toCancel);
        _ = AcquireAndRunManualWaitAsync(server, slot, cts, invocation);
    }

    private async Task AcquireAndRunManualWaitAsync(ServerStatus server, ServerSlot slot, CancellationTokenSource cts, CliInvocation invocation)
    {
        var acquired = false;
        try
        {
            await slot.Gate.WaitAsync(cts.Token);
            acquired = true;
        }
        catch (OperationCanceledException)
        {
            lock (gate) slot.Interruptibles.Remove(cts);
            cts.Dispose();
            return;
        }
        var address = server.Server;
        WaitRun? wait = null;
        lock (gate)
        {
            if (cts.IsCancellationRequested || stopping || cleaningUp || slot.UserActions > 0 || slot.ActiveWait is not null)
            {
                slot.Interruptibles.Remove(cts);
            }
            else
            {
                wait = new WaitRun(address, automatic: false, server.CredentialId, server.RemoteRenewal.Pending);
                slot.ActiveWait = wait;
                results.Remove(address);
            }
        }
        if (wait is null)
        {
            cts.Dispose();
            if (acquired)
            {
                slot.Gate.Release();
                ReconcileResumesForKeys([Key(address)]);
            }
            return;
        }
        Announce(nameof(Running));
        await RunWaitHoldingGateAsync(address, slot, wait, cts, invocation);
    }

    private async Task RunWaitHoldingGateAsync(string address, ServerSlot slot, WaitRun wait, CancellationTokenSource cts, CliInvocation invocation)
    {
        RenewalResult? parsed = null;
        var shouldNotify = false;
        IDisposable? timerToDispose = null;
        try
        {
            var process = invocation.Process(["session", "renew", "--remote", "--server", address, "--wait", "--json"]);
            if (!cts.IsCancellationRequested) Started?.Invoke(address);
            var result = await RunProcessAsync(process, WaitTimeout, cts.Token);
            lock (gate)
            {
                var stopped = cts.IsCancellationRequested;
                var seen = wait.SeenPending ?? wait.Pending;
                var finishedAt = clock();
                // Any run, the person's too: when it recorded nothing, the
                // automatic one waits RetryDelay after it.
                autoTried[address] = (wait.CredentialId, finishedAt);
                if (!stopping)
                {
                    shouldNotify = true;
                    if (!stopped)
                    {
                        parsed = RenewalResult.From(address, result);
                        RecordLocked(address, wait.CredentialId, parsed, finishedAt, seen);
                        if (!IsPendingResult(parsed))
                        {
                            resumeStates.Remove(address);
                            if (preExpiryTimers.Remove(address, out var oldTimer))
                                timerToDispose = oldTimer.Timer;
                        }
                    }
                }
            }
        }
        finally
        {
            lock (gate)
            {
                if (ReferenceEquals(slot.ActiveWait, wait)) slot.ActiveWait = null;
                slot.Interruptibles.Remove(cts);
            }
            cts.Dispose();
            slot.Gate.Release();
            timerToDispose?.Dispose();
        }
        if (parsed is not null)
        {
            Announce(nameof(Results));
            Finished?.Invoke(parsed, wait.Automatic);
        }
        Announce(nameof(Running));
        if (parsed is not null && IsPendingResult(parsed)) ReconcileResumesForKeys([Key(address)]);
        if (shouldNotify) NeedsRefresh?.Invoke();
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
        get { lock (gate) return slots.Values.Where(s => s.ActiveWait is not null).Select(s => s.ActiveWait!.Address).Order().ToList(); }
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
    /// Cancels the waiting request: cancels any background work on the server,
    /// acquires its serializer, then runs <c>session renew --remote --cancel</c>.
    /// </summary>
    public async Task CancelAsync(string server)
    {
        if (!Capabilities.Cancel) return;
        ServerSlot slot;
        List<CancellationTokenSource> toCancel;
        string? waitCred;
        PendingRenewal? waitPending;
        var pending = PendingOf(server);
        lock (gate)
        {
            if (!cancelling.Add(server)) return;
            slot = SlotForLocked(server);
            slot.UserActions++;
            waitCred = slot.ActiveWait?.CredentialId;
            waitPending = slot.ActiveWait?.SeenPending ?? slot.ActiveWait?.Pending;
            toCancel = DrainInterruptiblesLocked(slot);
        }
        CancelAll(toCancel);
        Announce(nameof(Running));
        await slot.Gate.WaitAsync();
        RenewalResult? outcome = null;
        try
        {
            if (cli() is not { } invocation)
            {
                outcome = new RenewalResult(server, RenewalResult.Error, 127, Detail: "the varlatch CLI was not found");
            }
            else
            {
                var result = await invocation.RunAsync(["session", "renew", "--remote", "--cancel", "--server", server, "--json"], CommandTimeout);
                outcome = RenewalResult.From(server, result);
            }
        }
        finally
        {
            IDisposable? timerToDispose = null;
            lock (gate)
            {
                cancelling.Remove(server);
                slot.UserActions--;
                if (outcome is not null)
                    RecordLocked(server, waitCred ?? CredentialOf(server), outcome, clock(), waitPending ?? pending);
                if (outcome is not null && !IsPendingResult(outcome))
                {
                    resumeStates.Remove(server);
                    if (preExpiryTimers.Remove(server, out var oldTimer))
                        timerToDispose = oldTimer.Timer;
                }
            }
            slot.Gate.Release();
            timerToDispose?.Dispose();
        }
        if (outcome is not null)
        {
            Announce(nameof(Results));
            Finished?.Invoke(outcome, false);
        }
        Announce(nameof(Running));
        if (outcome is null || IsPendingResult(outcome)) ReconcileResumesForKeys([Key(server)]);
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
        ServerSlot slot;
        List<CancellationTokenSource> toCancel;
        lock (gate)
        {
            if (toggling.ContainsKey(server)) return;
            toggling[server] = on ? Toggle.Enabling : Toggle.Disabling;
            toggleMessages.Remove(server);
            slot = SlotForLocked(server);
            slot.UserActions++;
            toCancel = DrainInterruptiblesLocked(slot);
        }
        CancelAll(toCancel);
        Announce(nameof(Toggling));
        await slot.Gate.WaitAsync();
        var credentialId = CredentialOf(server);
        string? message = null;
        try
        {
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
        }
        finally
        {
            IDisposable? timerToDispose = null;
            lock (gate)
            {
                toggling.Remove(server);
                confirming.Remove(server);
                enrollWaits.Remove(server);
                slot.UserActions--;
                if (message is not null)
                {
                    toggleMessages[server] = (credentialId, message);
                }
                else if (!on)
                {
                    resumeStates.Remove(server);
                    if (preExpiryTimers.Remove(server, out var oldTimer))
                        timerToDispose = oldTimer.Timer;
                }
            }
            slot.Gate.Release();
            timerToDispose?.Dispose();
        }
        Announce(nameof(Toggling));
        if (on || message is not null) ReconcileResumesForKeys([Key(server)]);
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

    /// <summary>
    /// <b>Clean up now</b>: <c>session cleanup --json</c>, which retries every
    /// server's pending chain end. Acquires every server's serializer in sorted
    /// address order so no other CLI child runs concurrently.
    /// </summary>
    public async Task CleanUpAsync()
    {
        if (!Capabilities.Cleanup) return;
        List<(string Key, ServerSlot Slot)> orderedSlots = [];
        List<CancellationTokenSource> toCancel = [];
        lock (gate)
        {
            if (cleaningUp) return;
            cleaningUp = true;
            cleanupMessage = null;
            cleanupMessages.Clear();
            var allKeys = new SortedSet<string>(slots.Keys, StringComparer.Ordinal);
            if (servers is not null)
            {
                foreach (var s in servers) allKeys.Add(Key(s.Server));
            }
            foreach (var key in allKeys)
            {
                var slot = SlotForLocked(key);
                slot.UserActions++;
                toCancel.AddRange(DrainInterruptiblesLocked(slot));
                orderedSlots.Add((key, slot));
            }
        }
        CancelAll(toCancel);
        Announce(nameof(CleaningUp));
        var acquired = new List<(string Key, ServerSlot Slot)>(orderedSlots.Count);
        string? message = null;
        try
        {
            foreach (var entry in orderedSlots)
            {
                await entry.Slot.Gate.WaitAsync();
                acquired.Add(entry);
            }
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
        }
        finally
        {
            lock (gate)
            {
                foreach (var entry in orderedSlots) entry.Slot.UserActions--;
                cleanupMessage = message;
                cleaningUp = false;
            }
            for (var i = acquired.Count - 1; i >= 0; i--)
                acquired[i].Slot.Gate.Release();
        }
        Announce(nameof(CleaningUp));
        ReconcileResumesForKeys(acquired.Select(e => e.Key));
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
        List<CancellationTokenSource> toCancel = [];
        List<CliProcess> enrollProcesses;
        List<IDisposable> timersToDispose;
        lock (gate)
        {
            stopping = true;
            foreach (var slot in slots.Values) toCancel.AddRange(DrainInterruptiblesLocked(slot));
            enrollProcesses = [.. enrollWaits.Values];
            timersToDispose = [.. preExpiryTimers.Values.Select(t => t.Timer)];
            preExpiryTimers.Clear();
        }
        CancelAll(toCancel);
        foreach (var process in enrollProcesses) process.Terminate();
        DisposeTimers(timersToDispose);
    }

    // The row

    /// <summary>What <paramref name="server"/>'s row shows.</summary>
    public RenewalRow Row(ServerStatus server, DateTimeOffset now)
    {
        var caps = Capabilities;
        if (!caps.Renew) return RenewalRow.Hidden;
        var state = server.RemoteRenewal;
        var address = server.Server;
        bool isRunning, isCancelling, busy, working;
        (string Url, DateTimeOffset? ExpiresAt)? confirm = null;
        string? toggleMessage = null;
        string? cleanupFor;
        lock (gate)
        {
            var hasSlot = slots.TryGetValue(Key(address), out var slot);
            isRunning = hasSlot && slot!.ActiveWait is not null;
            isCancelling = cancelling.Contains(address);
            busy = toggling.ContainsKey(address);
            working = cleaningUp || (hasSlot && slot!.UserActions > 0);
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
        // Offered for a waiting request, and from when the session is about to
        // end for as long as the server doesn't say it can no longer ask.
        var canAsk = state.CanAsk != false && !state.ChainEndPending && server.Health(now) != SessionHealth.Ok;
        var askable = enrolled && !isRunning && !isCancelling && (hasPending || (outcome is not null && state.CanAsk != false) || canAsk);
        var waitingForRetry = retryAfter is { } r && r > now;
        return new RenewalRow
        {
            Visible = true,
            Working = working,
            Waiting = waiting,
            WaitingUrl = waitingUrl,
            CanCancel = caps.Cancel && !isCancelling && !working && (isRunning || hasPending),
            Cancelling = isCancelling,
            OutcomeText = outcome,
            OutcomeIsError = outcomeError,
            ShowAskOnPhone = askable,
            AskOnPhoneEnabled = askable && !waitingForRetry && !working,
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
