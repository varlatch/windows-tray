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
public sealed record RemoteRenewalState(bool Enrolled, PendingRenewal? Pending, string? LastOutcome,
                                        DateTimeOffset? RetryAfter, bool ChainEndPending)
{
    public static readonly RemoteRenewalState None = new(false, null, null, null, false);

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
            Flag(e, "chainEndPending"));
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
                                   DateTimeOffset? RetryAfter = null, string? Detail = null)
{
    public const string Error = "error";

    public bool Approved => Outcome == "approved";

    /// <summary>Reads the one JSON document the CLI prints, falling back on the exit status.</summary>
    public static RenewalResult From(string server, CliResult result)
    {
        string? outcome = null, url = null, rule = null, message = null;
        DateTimeOffset? retryAfter = null;
        try
        {
            using var json = JsonDocument.Parse(result.Stdout.Trim() is { Length: > 0 } text ? text : "null");
            var root = json.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                // An empty outcome (another process handles the request) says
                // nothing: the exit status does.
                outcome = RemoteRenewalState.Text(root, "outcome") is { Length: > 0 } named ? named : null;
                url = RemoteRenewalState.Text(root, "url");
                rule = RemoteRenewalState.Text(root, "rule");
                message = RemoteRenewalState.Text(root, "message");
                retryAfter = ServerStatus.ParseDate(RemoteRenewalState.Text(root, "retryAfter"));
            }
        }
        catch (JsonException)
        {
            // Not JSON: the exit status says what it can.
        }
        if (result.LaunchError is not null || result.TimedOut) outcome = null;
        outcome ??= result.LaunchError is null && !result.TimedOut ? ByExit(result.ExitCode) : null;
        var detail = message is { Length: > 0 } ? message : result.LastErrorLines(1);
        return new RenewalResult(server, outcome ?? Error, result.ExitCode, url, rule, retryAfter, detail.Length == 0 ? null : detail);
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

    /// <summary>An outcome, as the row shows it; null for none.</summary>
    public static string? Outcome(string? outcome, string? rule = null, string? detail = null) => outcome switch
    {
        null or "" => null,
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
        "none" => "No request was waiting",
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
            case "refused":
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

    private readonly Func<CliInvocation?> cli;
    private readonly Func<DateTimeOffset> clock;
    private readonly object gate = new();

    private RemoteRenewalCapabilities capabilities;
    private readonly Dictionary<string, RemoteRenewalCapabilities> known = [];
    private readonly Dictionary<string, Task<RemoteRenewalCapabilities?>> asking = [];
    private string? capabilityKey;

    private IReadOnlyList<ServerStatus>? servers;
    private bool startupDone;

    private sealed class Run(CliProcess process, bool automatic, string? credentialId)
    {
        public CliProcess Process { get; } = process;
        public bool Automatic { get; } = automatic;
        public string? CredentialId { get; } = credentialId;
        /// <summary>Ended by the app (Cancel, quitting): no outcome to show.</summary>
        public bool Stopped { get; set; }
    }

    private readonly Dictionary<string, Run> running = [];
    private readonly HashSet<string> cancelling = [];
    /// <summary>The last result per server, for the session it was asked for.</summary>
    private readonly Dictionary<string, (string? CredentialId, RenewalResult Result)> results = [];
    /// <summary>When an automatic run for a session last ended, per server.</summary>
    private readonly Dictionary<string, (string? CredentialId, DateTimeOffset At)> autoTried = [];

    private enum Toggle { Enabling, Confirming, Disabling }
    private readonly Dictionary<string, Toggle> toggling = [];
    private readonly Dictionary<string, (string Url, DateTimeOffset? ExpiresAt)> confirming = [];
    private readonly Dictionary<string, CliProcess> enrollWaits = [];
    private readonly Dictionary<string, string> toggleMessages = [];
    /// <summary>
    /// Sessions turned off here, per server. <c>disable</c> keeps the machine
    /// key, so <c>status --json</c> still says <c>enrolled</c>; the app
    /// remembers the switch for that session while it runs.
    /// </summary>
    private readonly Dictionary<string, string?> turnedOff = [];
    private bool cleaningUp;
    private string? cleanupMessage;
    /// <summary>Per server, from <c>session cleanup --json</c>'s answers.</summary>
    private readonly Dictionary<string, string> cleanupMessages = [];
    /// <summary>The app is quitting: no outcomes, no refreshes.</summary>
    private bool stopping;

    public RemoteRenewalController(Func<CliInvocation?> cli, Func<DateTimeOffset>? clock = null)
    {
        this.cli = cli;
        this.clock = clock ?? (() => DateTimeOffset.Now);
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
        if (servers is { } list) Evaluate(list);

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
    /// After each read of <c>status --json</c>: starts the runs the rules ask
    /// for. Reads nothing and runs nothing otherwise.
    /// </summary>
    public void Evaluate(IReadOnlyList<ServerStatus> shown)
    {
        servers = shown;
        if (!Capabilities.Renew) return;
        var startup = !startupDone;
        startupDone = true;
        var now = clock();
        foreach (var server in shown)
        {
            if (IsRunning(server.Server)) continue;
            var state = server.RemoteRenewal;
            if (startup && state.Pending is not null) Start(server, automatic: true);
            else if (ShouldAsk(server, now)) Start(server, automatic: true);
        }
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
            if (cancelling.Contains(server.Server)) return false;
            return !(autoTried.TryGetValue(server.Server, out var tried) && tried.CredentialId == server.CredentialId
                     && now - tried.At < RetryDelay);
        }
    }

    /// <summary>Enrolled, and not turned off here for this session.</summary>
    public bool Enrolled(ServerStatus server)
    {
        if (!server.RemoteRenewal.Enrolled) return false;
        lock (gate) return !(turnedOff.TryGetValue(server.Server, out var off) && off == server.CredentialId);
    }

    public bool IsRunning(string server)
    {
        lock (gate) return running.ContainsKey(server);
    }

    /// <summary><b>Ask on phone</b>: a request of the person's own, once <c>retryAfter</c> has passed.</summary>
    public void AskOnPhone(ServerStatus server)
    {
        if (!Capabilities.Renew || IsRunning(server.Server)) return;
        if (RetryAfter(server) is { } after && after > clock()) return;
        Start(server, automatic: false);
    }

    private void Start(ServerStatus server, bool automatic)
    {
        var address = server.Server;
        if (cli() is not { } invocation)
        {
            Record(address, server.CredentialId, new RenewalResult(address, RenewalResult.Error, 127, Detail: "the varlatch CLI was not found"), automatic);
            return;
        }
        var process = invocation.Process(["session", "renew", "--remote", "--server", address, "--wait", "--json"]);
        var run = new Run(process, automatic, server.CredentialId);
        lock (gate)
        {
            if (running.ContainsKey(address)) return;
            running[address] = run;
            results.Remove(address);
        }
        Announce(nameof(Running));
        process.Start(WaitTimeout);
        Started?.Invoke(address);
        _ = Finish();

        async Task Finish()
        {
            var result = await process.WaitAsync();
            bool stopped;
            lock (gate)
            {
                stopped = run.Stopped;
                if (running.TryGetValue(address, out var current) && ReferenceEquals(current, run)) running.Remove(address);
                // Any run, the person's too: when it recorded nothing, the
                // automatic one waits RetryDelay after it.
                autoTried[address] = (run.CredentialId, clock());
                if (stopping) return;
            }
            if (!stopped) Record(address, run.CredentialId, RenewalResult.From(address, result), automatic);
            Announce(nameof(Running));
            NeedsRefresh?.Invoke();
        }
    }

    private void Record(string server, string? credentialId, RenewalResult result, bool automatic)
    {
        lock (gate) results[server] = (credentialId, result);
        Announce(nameof(Results));
        Finished?.Invoke(result, automatic);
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
    public RenewalResult? LastResult(ServerStatus server)
    {
        lock (gate)
            return results.TryGetValue(server.Server, out var r) && r.CredentialId == server.CredentialId ? r.Result : null;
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
        lock (gate)
        {
            if (!cancelling.Add(server)) return;
            running.TryGetValue(server, out run);
            if (run is not null) run.Stopped = true;
        }
        Announce(nameof(Running));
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
        lock (gate) cancelling.Remove(server);
        Record(server, run?.CredentialId ?? CredentialOf(server), outcome, automatic: false);
        NeedsRefresh?.Invoke();
    }

    private string? CredentialOf(string server) => servers?.FirstOrDefault(s => s.Server == server)?.CredentialId;

    // Remote renewal: on/off

    /// <summary>
    /// On: <c>remote-renewal enable --no-wait --json</c> for the confirmation
    /// page, then <c>enable --json</c>, which waits until the person confirms
    /// it with a passkey or the confirmation expires. Off: <c>disable</c>.
    /// </summary>
    public async Task SetEnrolledAsync(string server, bool on)
    {
        if (!Capabilities.Enroll) return;
        lock (gate)
        {
            if (toggling.ContainsKey(server)) return;
            toggling[server] = on ? Toggle.Enabling : Toggle.Disabling;
            toggleMessages.Remove(server);
        }
        Announce(nameof(Toggling));
        var credentialId = CredentialOf(server);
        bool wasOff;
        lock (gate) wasOff = turnedOff.TryGetValue(server, out var off) && off == credentialId;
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
            message = await Enable(invocation, server, wasOff);
        }
        lock (gate)
        {
            toggling.Remove(server);
            confirming.Remove(server);
            enrollWaits.Remove(server);
            if (message is not null) toggleMessages[server] = message;
            else if (on) turnedOff.Remove(server);
            else turnedOff[server] = credentialId;
        }
        Announce(nameof(Toggling));
        NeedsRefresh?.Invoke();
    }

    /// <summary>
    /// After <c>disable</c> the machine keeps its key, so <c>enable</c>
    /// answers <c>already-enrolled</c> while the server keeps the chain off.
    /// </summary>
    public const string TurnedOffForThisSession = "Remote renewal was turned off for this session. Sign in again, then turn it on.";

    /// <summary>Turns it on; null when on, else why not.</summary>
    /// <param name="wasOff">Turned off here for this session.</param>
    private async Task<string?> Enable(CliInvocation invocation, string server, bool wasOff)
    {
        var first = await invocation.RunAsync(["session", "remote-renewal", "enable", "--server", server, "--no-wait", "--json"], CommandTimeout);
        var started = Enrollment.From(first);
        if (started.Status == "already-enrolled" && wasOff) return TurnedOffForThisSession;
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
        if (!Capabilities.Cleanup || cleaningUp) return;
        cleaningUp = true;
        cleanupMessage = null;
        lock (gate) cleanupMessages.Clear();
        Announce(nameof(CleaningUp));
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
        cleanupMessage = message;
        cleaningUp = false;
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
            processes = [.. running.Values.Select(r => r.Process), .. enrollWaits.Values];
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
        string? toggleMessage, cleanupFor;
        lock (gate)
        {
            isRunning = running.ContainsKey(address);
            isCancelling = cancelling.Contains(address);
            busy = toggling.ContainsKey(address);
            if (confirming.TryGetValue(address, out var c)) confirm = c;
            toggleMessage = toggleMessages.GetValueOrDefault(address);
            cleanupFor = cleanupMessages.GetValueOrDefault(Key(address));
        }
        var last = LastResult(server);
        // A request in the CLI's journal that a run of the app's left
        // behind (unreachable, or still waiting at the end of --wait) is
        // shown by that run's outcome, with Ask on phone to resume it.
        var waiting = (isRunning || (state.Pending is not null && last is null)) && !isCancelling;
        var waitingUrl = state.Pending?.Url ?? (last?.Outcome == "pending" ? last.Url : null);
        if (waitingUrl is not null && !BrowserController.IsWebLink(waitingUrl)) waitingUrl = null;

        string? outcome = null;
        var outcomeError = false;
        if (!waiting && !isCancelling)
        {
            var (name, rule, detail) = last is not null ? (last.Outcome, last.Rule, last.Detail) : (state.LastOutcome, null, null);
            outcome = RenewalText.Outcome(name, rule, detail);
            outcomeError = outcome is not null && !RenewalText.IsGood(name);
        }
        var retryAfter = RetryAfter(server);
        var enrolled = Enrolled(server);
        var askable = enrolled && !isRunning && !isCancelling && (outcome is not null || state.Pending is not null);
        var waitingForRetry = retryAfter is { } r && r > now;
        return new RenewalRow
        {
            Visible = true,
            Waiting = waiting,
            WaitingUrl = waiting ? waitingUrl : null,
            CanCancel = caps.Cancel && !isCancelling && (isRunning || state.Pending is not null),
            Cancelling = isCancelling,
            OutcomeText = outcome,
            OutcomeIsError = outcomeError,
            ShowAskOnPhone = askable,
            AskOnPhoneEnabled = askable && !waitingForRetry,
            AskOnPhoneNote = askable && waitingForRetry ? RenewalText.AskAgainAfter(retryAfter!.Value, now) : null,
            ShowToggle = caps.Enroll,
            ToggleOn = enrolled,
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
