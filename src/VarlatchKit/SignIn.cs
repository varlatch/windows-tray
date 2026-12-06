using System.Text.Json;
using System.Text.RegularExpressions;

namespace VarlatchKit;

/// <summary>
/// What <c>varlatch login --start --json</c> hands out: an address to open on
/// any device and a code to type there. The address has no code in it on
/// purpose.
/// </summary>
public sealed record DeviceCode(string VerificationUri, string UserCode, DateTimeOffset? ExpiresAt)
{
    public static DeviceCode? Parse(string text)
    {
        try
        {
            using var json = JsonDocument.Parse(text);
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (!root.TryGetProperty("verificationUri", out var uri) || uri.ValueKind != JsonValueKind.String) return null;
            if (!root.TryGetProperty("userCode", out var code) || code.ValueKind != JsonValueKind.String) return null;
            var expires = root.TryGetProperty("expiresAt", out var e) && e.ValueKind == JsonValueKind.String
                ? ServerStatus.ParseDate(e.GetString())
                : null;
            var parsed = new DeviceCode(uri.GetString()!, code.GetString()!, expires);
            return parsed.VerificationUri.Length == 0 || parsed.UserCode.Length == 0 ? null : parsed;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>"Code expires in 9m".</summary>
    public string ExpiryText(DateTimeOffset now)
    {
        if (ExpiresAt is not { } expiresAt) return "";
        var seconds = (expiresAt - now).TotalSeconds;
        if (seconds <= 0) return "Code expired";
        var minutes = (long)seconds / 60;
        return minutes >= 1 ? $"Code expires in {minutes}m" : "Code expires in under a minute";
    }

    public string ExpiryText() => ExpiryText(DateTimeOffset.Now);
}

public abstract record SignInState
{
    public sealed record Idle : SignInState;

    /// <summary>
    /// Waiting for the browser. <paramref name="Link"/> is the address the CLI
    /// printed, which the app opens, and opens again on request, for when the
    /// page opened in the wrong browser.
    /// </summary>
    public sealed record Browser(string Server, string? Link) : SignInState;

    /// <summary>Waiting for approval from another device; no code yet while <c>--start</c> runs.</summary>
    public sealed record Device(string Server, DeviceCode? Code) : SignInState;

    /// <summary>The server being signed in to, while one is.</summary>
    public string? Target => this switch
    {
        Browser b => b.Server,
        Device d => d.Server,
        _ => null,
    };
}

public abstract record SignInOutcome(string Server)
{
    /// <param name="Warning">The CLI's own line when the old credential could not be revoked.</param>
    public sealed record SignedIn(string Server, string? Warning) : SignInOutcome(Server);

    public sealed record Cancelled(string Server) : SignInOutcome(Server);

    /// <summary>The code was denied in the browser.</summary>
    public sealed record Denied(string Server) : SignInOutcome(Server);

    /// <summary>The code was not approved within its 10 minutes.</summary>
    public sealed record CodeExpired(string Server) : SignInOutcome(Server);

    /// <param name="Browser">A browser sign-in, which another device could replace.</param>
    public sealed record Failed(string Server, string Message, bool Browser) : SignInOutcome(Server);

    public string Text
    {
        get
        {
            var host = Sessions.Host(Server);
            return this switch
            {
                SignedIn s => $"Logged in to {host}." + (s.Warning is { } w ? " " + w : ""),
                Cancelled => $"Sign-in to {host} cancelled.",
                Denied => $"Sign-in to {host} was denied.",
                CodeExpired => $"The sign-in code for {host} expired before it was approved.",
                Failed f => $"Sign-in to {host} failed: {f.Message}",
                _ => "",
            };
        }
    }
}

/// <summary>
/// Sign-ins the app starts and owns, one at a time.
/// </summary>
/// <remarks>
/// A browser sign-in runs <c>varlatch login --server &lt;url&gt;</c>, which
/// prints the sign-in page's address and waits for the browser's callback.
/// The app opens that address itself (with <c>VARLATCH_NO_BROWSER</c> set,
/// so a CLI that would open it too does not). A device sign-in (CLI 0.14.0
/// and newer), for when the browser here has no passkey for the server, runs
/// <c>login --start --json</c> for an address and a code, then
/// <c>login --wait --json</c> until someone approves the code on any device.
///
/// Either way the CLI revokes the credential it replaces only after the new
/// one is saved, so renewing is signing in again, and a cancelled sign-in
/// never signs anyone out.
///
/// Made and used on the UI thread; the CLI's output arrives on another and
/// is posted back.
/// </remarks>
public sealed class SignInController : ObservableObject
{
    /// <summary>Exit status of <c>login --wait</c> while the code still waits.</summary>
    internal const int PendingExit = 75;

    public const int WaitSeconds = 600;
    internal static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(45);

    /// <summary>Tells the CLI not to open a browser: the app does.</summary>
    public const string NoBrowserVariable = "VARLATCH_NO_BROWSER";

    private readonly Func<CliInvocation?> cli;
    private readonly Func<string, Task<IDisposable>>? acquireServer;
    private readonly SynchronizationContext? context;
    private readonly object controlGate = new();
    private SignInState state = new SignInState.Idle();
    private CliProcess? process;
    private bool running;
    private bool cancelled;
    private bool quiet;
    private TaskCompletionSource idle = Completed();
    private long nextOwnerId;
    private long currentOwnerId;
    private long cancelGeneration;
    private IDisposable? serverLease;
    private string? serverLeaseAddress;
    private long serverLeaseOwnerId;

    public SignInController(Func<CliInvocation?> cli, Func<string, Task<IDisposable>>? acquireServer = null)
    {
        this.cli = cli;
        this.acquireServer = acquireServer;
        context = SynchronizationContext.Current;
    }

    public SignInState State { get => state; private set => Set(ref state, value); }

    /// <summary>Every sign-in's end, except one cancelled to make way for another.</summary>
    public event Action<SignInOutcome>? Outcome;

    /// <summary>After any sign-in ends, to read the sessions again.</summary>
    public event Action? Finished;

    /// <summary>The address of a browser sign-in, once, as soon as the CLI prints it: for the app to open.</summary>
    public event Action<string, string>? LinkFound;

    public bool IsIdle => State is SignInState.Idle;

    // Browser

    /// <summary>
    /// Starts a browser sign-in. While one already waits, starts nothing and
    /// returns its link, for the caller to open again.
    /// </summary>
    public string? SignIn(string server, IReadOnlyList<string>? ttlArguments = null)
    {
        if (State is SignInState.Browser waiting) return waiting.Link;
        if (!IsIdle) return null;
        if (cli() is not { } invocation)
        {
            Outcome?.Invoke(new SignInOutcome.Failed(server, "the varlatch CLI was not found.", Browser: false));
            return null;
        }
        var ownerId = Interlocked.Increment(ref nextOwnerId);
        Begin(new SignInState.Browser(server, null), ownerId);
        if (acquireServer is null)
        {
            StartBrowserProcess(server, ttlArguments, invocation, ownerId);
            return null;
        }
        _ = AcquireAndRunBrowserAsync(server, ttlArguments, invocation, ownerId);
        return null;
    }

    private async Task AcquireAndRunBrowserAsync(string server, IReadOnlyList<string>? ttlArguments, CliInvocation invocation, long ownerId)
    {
        IDisposable acquired;
        try
        {
            acquired = await acquireServer!(server);
        }
        catch (Exception e)
        {
            Post(() => Finish(new SignInOutcome.Failed(server, e.Message, Browser: true), ownerId));
            return;
        }
        var cancelledBeforeStart = false;
        lock (controlGate)
        {
            if (cancelled || currentOwnerId != ownerId)
            {
                cancelledBeforeStart = true;
            }
            else
            {
                serverLease = acquired;
                serverLeaseAddress = server;
                serverLeaseOwnerId = ownerId;
            }
        }
        if (cancelledBeforeStart)
        {
            acquired.Dispose();
            Post(() => Finish(new SignInOutcome.Cancelled(server), ownerId));
            return;
        }
        StartBrowserProcess(server, ttlArguments, invocation, ownerId);
    }

    private void StartBrowserProcess(string server, IReadOnlyList<string>? ttlArguments, CliInvocation invocation, long ownerId)
    {
        // The link as the CLI printed it, from the thread that reads its output.
        string? printed = null;
        var gate = new object();
        var started = invocation.With(NoBrowserVariable, "1").Process(
            ["login", "--server", server, .. ttlArguments ?? []],
            stdout =>
            {
                string? link;
                lock (gate)
                {
                    if (printed is not null || EnrollLink(stdout) is not { } found) return;
                    link = printed = found;
                }
                Post(() => Found(link, server));
            });
        bool cancelledBeforeStart;
        lock (controlGate)
        {
            cancelledBeforeStart = cancelled || currentOwnerId != ownerId;
            if (!cancelledBeforeStart) process = started;
        }
        if (cancelledBeforeStart)
        {
            Post(() => Finish(new SignInOutcome.Cancelled(server), ownerId));
            return;
        }
        started.Start();
        if (IsCancelled()) started.Terminate();
        _ = Complete();

        async Task Complete()
        {
            var result = await started.WaitAsync();
            Post(() =>
            {
                // A link printed before the end comes before the outcome,
                // whichever of the two posts arrives first.
                string? link;
                lock (gate) link = printed;
                if (link is not null) Found(link, server);
                SignInOutcome outcome;
                if (result.Succeeded) outcome = new SignInOutcome.SignedIn(server, Warning(result));
                else if (result.Signaled && !result.TimedOut) outcome = new SignInOutcome.Cancelled(server);
                else outcome = new SignInOutcome.Failed(server, result.LastErrorLines(), Browser: true);
                Finish(outcome, ownerId);
            });
        }
    }

    private void Found(string link, string server)
    {
        if (State is SignInState.Browser { Link: null } b && b.Server == server)
        {
            State = new SignInState.Browser(server, link);
            LinkFound?.Invoke(server, link);
        }
    }

    // Another device

    /// <summary>
    /// Starts a device sign-in. A browser sign-in still waiting makes way for
    /// it quietly; a device sign-in already under way is left alone.
    /// </summary>
    public async Task SignInFromAnotherDeviceAsync(string server, IReadOnlyList<string>? ttlArguments = null)
    {
        if (State is SignInState.Device) return;
        var ownerId = Interlocked.Increment(ref nextOwnerId);
        var hasLease = false;
        try
        {
            if (State is SignInState.Browser)
            {
                long startCancelGen;
                lock (controlGate)
                {
                    startCancelGen = cancelGeneration;
                    if (serverLease is not null && SameServer(serverLeaseAddress, server))
                    {
                        // Explicit ownership transfer: browser's Finish will not release this lease.
                        serverLeaseOwnerId = ownerId;
                        hasLease = true;
                    }
                }
                CancelInternal(quietly: true, userInitiated: false);
                await WaitUntilIdleAsync();
                bool abortedDuringHandoff;
                lock (controlGate) abortedDuringHandoff = cancelGeneration != startCancelGen;
                if (abortedDuringHandoff) return;
            }
            if (!IsIdle) return;
            if (cli() is not { } invocation)
            {
                Outcome?.Invoke(new SignInOutcome.Failed(server, "the varlatch CLI was not found.", Browser: false));
                return;
            }
            Begin(new SignInState.Device(server, null), ownerId);

            if (!hasLease && acquireServer is not null)
            {
                IDisposable acquired;
                try
                {
                    acquired = await acquireServer(server);
                }
                catch (Exception e)
                {
                    Finish(new SignInOutcome.Failed(server, e.Message, Browser: false), ownerId);
                    return;
                }
                var cancelledBeforeStart = false;
                lock (controlGate)
                {
                    if (cancelled || currentOwnerId != ownerId)
                    {
                        cancelledBeforeStart = true;
                    }
                    else
                    {
                        serverLease = acquired;
                        serverLeaseAddress = server;
                        serverLeaseOwnerId = ownerId;
                    }
                }
                if (cancelledBeforeStart)
                {
                    acquired.Dispose();
                    Finish(new SignInOutcome.Cancelled(server), ownerId);
                    return;
                }
            }

            var start = invocation.Process(["login", "--server", server, "--start", "--json", .. ttlArguments ?? []]);
            if (!AttachAndStart(start, StartTimeout))
            {
                Finish(new SignInOutcome.Cancelled(server), ownerId);
                return;
            }
            var started = await start.WaitAsync();
            if (IsCancelled())
            {
                Finish(new SignInOutcome.Cancelled(server), ownerId);
                return;
            }
            if (!started.Succeeded)
            {
                Finish(new SignInOutcome.Failed(server, started.LastErrorLines(), Browser: false), ownerId);
                return;
            }
            if (DeviceCode.Parse(started.Stdout.Trim()) is not { } code)
            {
                Finish(new SignInOutcome.Failed(server, "the CLI gave no address and code.", Browser: false), ownerId);
                return;
            }
            State = new SignInState.Device(server, code);

            // `--wait` gives up at its timeout with 75 while the code still waits;
            // ask again until it is approved, denied, or expired.
            while (true)
            {
                var wait = invocation.Process(["login", "--server", server, "--wait",
                                               "--timeout", WaitSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture), "--json"]);
                if (!AttachAndStart(wait, timeout: null))
                {
                    Finish(new SignInOutcome.Cancelled(server), ownerId);
                    return;
                }
                var result = await wait.WaitAsync();
                if (IsCancelled() || (result.Signaled && !result.TimedOut))
                {
                    Finish(new SignInOutcome.Cancelled(server), ownerId);
                    return;
                }
                if (result.ExitCode == PendingExit && result.LaunchError is null) continue;
                if (result.Succeeded)
                {
                    Finish(new SignInOutcome.SignedIn(server, Warning(result)), ownerId);
                    return;
                }
                Finish(WaitState(result.Stdout) switch
                {
                    "denied" => new SignInOutcome.Denied(server),
                    "expired" => new SignInOutcome.CodeExpired(server),
                    _ => new SignInOutcome.Failed(server, result.LastErrorLines(), Browser: false),
                }, ownerId);
                return;
            }
        }
        finally
        {
            ReleaseLeaseIfOwned(ownerId);
        }
    }

    /// <summary>
    /// The <c>state</c> in the JSON document <c>--wait</c> printed. The CLI
    /// prints it indented over several lines, so the whole output is the
    /// document (each <c>--wait</c> is its own process with its own output).
    /// </summary>
    internal static string? WaitState(string stdout)
    {
        var text = stdout.Trim();
        if (text.Length == 0) return null;
        try
        {
            using var json = JsonDocument.Parse(text);
            return json.RootElement.ValueKind == JsonValueKind.Object
                   && json.RootElement.TryGetProperty("state", out var s) && s.ValueKind == JsonValueKind.String
                ? s.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // Both

    /// <summary>Stops the sign-in under way. <paramref name="quietly"/>: another sign-in takes over, so no "cancelled" outcome.</summary>
    public void Cancel(bool quietly = false) => CancelInternal(quietly, userInitiated: true);

    private void CancelInternal(bool quietly, bool userInitiated)
    {
        CliProcess? target;
        lock (controlGate)
        {
            if (userInitiated) cancelGeneration++;
            if (!running) return;
            cancelled = true;
            quiet = quietly;
            target = process;
        }
        target?.Terminate();
    }

    private static bool SameServer(string? a, string? b) =>
        a is not null && b is not null
        && string.Equals(a.TrimEnd('/'), b.TrimEnd('/'), StringComparison.Ordinal);

    private void ReleaseLeaseIfOwned(long ownerId)
    {
        IDisposable? toDispose = null;
        lock (controlGate)
        {
            if (serverLease is not null && serverLeaseOwnerId == ownerId)
            {
                toDispose = serverLease;
                serverLease = null;
                serverLeaseAddress = null;
                serverLeaseOwnerId = 0;
            }
        }
        toDispose?.Dispose();
    }

    private bool IsCancelled()
    {
        lock (controlGate) return cancelled;
    }

    private bool AttachAndStart(CliProcess child, TimeSpan? timeout)
    {
        lock (controlGate)
        {
            if (cancelled) return false;
            process = child;
        }
        child.Start(timeout);
        if (IsCancelled()) child.Terminate();
        return true;
    }

    /// <summary>Completes once no sign-in is under way.</summary>
    public Task WaitUntilIdleAsync() => idle.Task;

    private void Begin(SignInState next, long ownerId)
    {
        lock (controlGate)
        {
            running = true;
            cancelled = false;
            quiet = false;
            currentOwnerId = ownerId;
            idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        State = next;
    }

    private void Finish(SignInOutcome outcome, long ownerId)
    {
        bool suppress;
        TaskCompletionSource done;
        lock (controlGate)
        {
            process = null;
            running = false;
            suppress = quiet && outcome is SignInOutcome.Cancelled;
            done = idle;
        }
        State = new SignInState.Idle();
        ReleaseLeaseIfOwned(ownerId);
        if (!suppress) Outcome?.Invoke(outcome);
        Finished?.Invoke();
        done.TrySetResult();
    }

    private void Post(Action action)
    {
        if (context is null) action();
        else context.Post(_ => action(), null);
    }

    private static TaskCompletionSource Completed()
    {
        var done = new TaskCompletionSource();
        done.SetResult();
        return done;
    }

    /// <summary>The CLI's <c>varlatch:</c> lines, such as a credential it could not revoke.</summary>
    internal static string? Warning(CliResult result)
    {
        var lines = (result.Stdout + "\n" + result.Stderr).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Where(l => l.StartsWith("varlatch:", StringComparison.Ordinal))
            .ToList();
        return lines.Count == 0 ? null : string.Join(" ", lines);
    }

    private static readonly Regex EnrollPattern = new(@"https?://\S+/enroll\?\S+", RegexOptions.CultureInvariant);

    /// <summary>The sign-in page's address in the CLI's output: <c>https://…/enroll?…</c>.</summary>
    public static string? EnrollLink(string output)
    {
        var match = EnrollPattern.Match(output);
        return match.Success ? match.Value : null;
    }
}
