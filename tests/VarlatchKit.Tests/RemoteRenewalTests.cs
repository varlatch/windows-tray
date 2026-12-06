namespace VarlatchKit.Tests;

public class RemoteRenewalStatusTests
{
    [Fact]
    public void MissingMeansNothingToReport()
    {
        var server = StatusDocument.Parse(FakeCli.Status(FakeCli.Server("https://vl.example.com")))!.Servers[0];
        Assert.Same(RemoteRenewalState.None, server.RemoteRenewal);
        Assert.Equal(new RemoteRenewalState(false, null, null, null, false), server.RemoteRenewal);
    }

    [Fact]
    public void Reads()
    {
        var server = StatusDocument.Parse(FakeCli.Status(FakeCli.Server("https://vl.example.com", remoteRenewal: """
            {"enrolled":true,"pending":{"requestedAt":"2026-12-05T10:00:00Z","expiresAt":"2026-12-05T10:10:00.000Z",
             "url":"https://vl.example.com/me/renewals/rr_1"},"lastOutcome":"denied","retryAfter":"2026-12-05T11:00:00Z",
             "chainEndPending":true}
            """)))!.Servers[0];
        var state = server.RemoteRenewal;
        Assert.True(state.Enrolled);
        Assert.Equal(new PendingRenewal(Dates.Date("2026-12-05T10:00:00Z"), Dates.Date("2026-12-05T10:10:00Z"),
                                        "https://vl.example.com/me/renewals/rr_1"), state.Pending);
        Assert.Equal("denied", state.LastOutcome);
        Assert.Equal(Dates.Date("2026-12-05T11:00:00Z"), state.RetryAfter);
        Assert.True(state.ChainEndPending);
    }

    [Fact]
    public void NullsAndOddValuesReadAsDefaults()
    {
        var status = FakeCli.Status(
            FakeCli.Server("https://a.example.com", remoteRenewal: """{"enrolled":true,"pending":null,"lastOutcome":null,"retryAfter":null,"chainEndPending":false}"""),
            FakeCli.Server("https://b.example.com", remoteRenewal: """{"enrolled":"yes","pending":"soon","lastOutcome":7,"retryAfter":"later","chainEndPending":1}"""),
            FakeCli.Server("https://c.example.com", remoteRenewal: "null"));
        var servers = StatusDocument.Parse(status)!.Servers;
        Assert.Equal(new RemoteRenewalState(true, null, null, null, false), servers[0].RemoteRenewal);
        Assert.Equal(RemoteRenewalState.None, servers[1].RemoteRenewal);
        Assert.Equal(RemoteRenewalState.None, servers[2].RemoteRenewal);
    }

    [Fact]
    public void CapabilitiesFromHelp()
    {
        var help = """
            Usage:
              varlatch session renew --remote [--server <url>] [--wait] [--cancel] [--json]
              varlatch session remote-renewal enable [--server <url>] [--no-wait] [--json]
              varlatch session remote-renewal disable [--server <url>]
              varlatch session cleanup [--json]
            """;
        Assert.Equal(new RemoteRenewalCapabilities(true, true, true, true), RemoteRenewalCapabilities.FromHelp(help));
        Assert.Equal(new RemoteRenewalCapabilities(true, false, false, false),
                     RemoteRenewalCapabilities.FromHelp("  varlatch session renew --remote [--server <url>] [--wait] [--json]"));
        Assert.Equal(RemoteRenewalCapabilities.None, RemoteRenewalCapabilities.FromHelp("Usage: varlatch <command> [options]"));
        // Enrolling without renewing is of no use: hidden too.
        Assert.False(RemoteRenewalCapabilities.FromHelp("  varlatch session remote-renewal enable").Enroll);
    }
}

public class RenewalResultTests
{
    [Theory]
    [InlineData(0, "approved")]
    [InlineData(69, "unreachable")]
    [InlineData(75, "pending")]
    [InlineData(77, "denied")]
    [InlineData(79, "refused")]
    [InlineData(80, "expired")]
    [InlineData(81, "cancelled")]
    [InlineData(3, "error")]
    public void ByExitStatusWithoutJson(int code, string outcome)
    {
        var result = RenewalResult.From("https://vl.example.com", new CliResult(code, "", "varlatch: something\n  indented\nvarlatch: the last line\n"));
        Assert.Equal(outcome, result.Outcome);
        // The summary line only, never a dump.
        Assert.Equal("varlatch: the last line", result.Detail);
    }

    [Fact]
    public void TheJsonIsRicher()
    {
        var result = RenewalResult.From("https://vl.example.com", new CliResult(79, """
            {
              "version": 1,
              "server": "https://vl.example.com",
              "outcome": "lapsed",
              "requestId": "rr_1",
              "url": "https://vl.example.com/me/renewals/rr_1",
              "expiresAt": null,
              "credentialExpiresAt": null,
              "rule": null,
              "retryAfter": "2026-12-05T11:00:00.000Z",
              "message": "The approved session expired before this machine used it; sign in at this machine again."
            }
            """));
        Assert.Equal("lapsed", result.Outcome);
        Assert.Equal("https://vl.example.com/me/renewals/rr_1", result.Url);
        Assert.Equal(Dates.Date("2026-12-05T11:00:00Z"), result.RetryAfter);
        Assert.StartsWith("The approved session expired", result.Detail);
    }

    [Fact]
    public void ACliThatCouldNotRun()
    {
        var result = RenewalResult.From("https://vl.example.com", new CliResult(127) { LaunchError = "cannot run varlatch" });
        Assert.Equal("error", result.Outcome);
        Assert.Equal("Remote renewal failed: cannot run varlatch", RenewalText.Outcome(result.Outcome, result.Rule, result.Detail));
    }

    [Theory]
    [InlineData("approved", null, "Renewed from another device")]
    [InlineData("denied", null, "Renewal denied on the other device")]
    [InlineData("expired", null, "Renewal request expired before anyone approved it")]
    [InlineData("cancelled", null, "Renewal request cancelled")]
    [InlineData("refused", "cooldown", "The server refused the renewal: asked again too soon after a denial")]
    [InlineData("refused", "blocked", "The server refused the renewal: an administrator has blocked remote renewal")]
    [InlineData("capped", "chain-cap", "The server refused the renewal: this machine's renewals reached their maximum age")]
    [InlineData("refused", null, "The server refused the renewal")]
    [InlineData("chain-ended", null, "This machine's session was ended; sign in again")]
    [InlineData("lapsed", null, "The approved session expired before this machine used it; sign in again")]
    [InlineData("sign-in-again", null, "Remote renewal cannot renew this session; sign in again")]
    [InlineData("unreachable", null, "The server cannot be reached; the request is kept")]
    [InlineData("pending", null, "Still waiting for approval")]
    public void Wording(string outcome, string? rule, string text)
    {
        Assert.Equal(text, RenewalText.Outcome(outcome, rule));
    }

    [Fact]
    public void UnknownOutcomesUseTheClisLine()
    {
        Assert.Equal("Remote renewal failed: the journal is unreadable", RenewalText.Outcome("something-new", null, "the journal is unreadable"));
        Assert.Null(RenewalText.Outcome(null));
    }
}

public class RemoteRenewalControllerTests
{
    private const string Url = "https://vl.example.com";
    private const string Enrolled = """{"enrolled":true,"pending":null,"lastOutcome":null,"retryAfter":null,"chainEndPending":false}""";

    private readonly FakeCli fake = new();
    private DateTimeOffset now = DateTimeOffset.Now;

    private sealed class Seen
    {
        public List<(RenewalResult Result, bool Automatic)> Finished { get; } = [];
    }

    private async Task<(RemoteRenewalController, Seen)> Controller(bool capable = true)
    {
        if (!capable) fake.Set(new() { ["FAKE_NO_SESSION"] = "1" });
        var invocation = fake.Invocation();
        var controller = new RemoteRenewalController(() => invocation, () => now);
        var seen = new Seen();
        controller.Finished += (r, automatic) => { lock (seen) seen.Finished.Add((r, automatic)); };
        await controller.CheckCapabilityAsync(new ReleaseVersion(0, 58, 0));
        return (controller, seen);
    }

    private static IReadOnlyList<ServerStatus> Servers(params string[] servers) =>
        StatusDocument.Parse(FakeCli.Status(servers))!.Servers;

    private static ServerStatus Expiring(string? remoteRenewal = Enrolled, string credentialId = "crd_x") =>
        Servers(FakeCli.Server(Url, expiresIn: 1, expiring: true, credentialId: credentialId, remoteRenewal: remoteRenewal))[0];

    private static string State(bool enrolled = true, string pending = "null", string? lastOutcome = null,
                                string? retryAfter = null, bool chainEndPending = false) =>
        $"{{\"enrolled\":{(enrolled ? "true" : "false")},\"pending\":{pending}," +
        $"\"lastOutcome\":{(lastOutcome is null ? "null" : $"\"{lastOutcome}\"")}," +
        $"\"retryAfter\":{(retryAfter is null ? "null" : $"\"{retryAfter}\"")},\"chainEndPending\":{(chainEndPending ? "true" : "false")}}}";

    private const string Pending = """{"requestedAt":"2026-12-05T10:00:00Z","expiresAt":"2099-12-05T10:10:00Z","url":"https://vl.example.com/me/renewals/rr_1"}""";

    private IReadOnlyList<string> Renews => fake.Calls.Where(c => c.StartsWith("cli session renew", StringComparison.Ordinal)).ToList();

    private static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 400 && !done(); i++) await Task.Delay(25);
        Assert.True(done());
    }

    [Fact]
    public async Task AsksOncePerSessionWhenExpiring()
    {
        var (controller, seen) = await Controller();
        var server = Expiring();
        Assert.True(controller.ShouldAsk(server, now));
        controller.Evaluate([server]);
        Assert.True(controller.IsRunning(Url));
        await Until(() => !controller.IsRunning(Url));
        Assert.Equal([$"cli session renew --remote --server {Url} --wait --json"], Renews);
        var (result, automatic) = Assert.Single(seen.Finished);
        Assert.True(automatic);
        Assert.True(result.Approved);

        // The CLI recorded the outcome for that session: never again on its own.
        controller.Evaluate([Expiring(State(lastOutcome: "denied"))]);
        controller.Evaluate([Expiring(State(lastOutcome: "expired"))]);
        controller.Evaluate([Expiring(State(lastOutcome: "cancelled"))]);
        controller.Evaluate([Expiring(State(lastOutcome: "refused"))]);
        Assert.Single(Renews);
    }

    [Fact]
    public async Task ARunThatRecordedNothingWaitsBeforeTheNext()
    {
        fake.Set(new() { ["FAKE_RENEW"] = "unreachable" });
        var (controller, seen) = await Controller();
        controller.Evaluate([Expiring()]);
        await Until(() => !controller.IsRunning(Url));
        Assert.Equal("unreachable", seen.Finished[0].Result.Outcome);
        controller.Evaluate([Expiring()]);
        Assert.Single(Renews);
        now += RemoteRenewalController.RetryDelay;
        controller.Evaluate([Expiring()]);
        await Until(() => !controller.IsRunning(Url));
        Assert.Equal(2, Renews.Count);
        // A new session (another credential) is asked for at once.
        controller.Evaluate([Expiring(credentialId: "crd_y")]);
        await Until(() => !controller.IsRunning(Url));
        Assert.Equal(3, Renews.Count);
    }

    [Fact]
    public async Task OnlyWhenDue()
    {
        var (controller, _) = await Controller();
        var fine = Servers(FakeCli.Server(Url, expiresIn: 10, remoteRenewal: Enrolled))[0];
        var expiredRecently = Servers(FakeCli.Server(Url, expiresIn: -23, expired: true, remoteRenewal: Enrolled))[0];
        var expiredLongAgo = Servers(FakeCli.Server(Url, expiresIn: -25, expired: true, remoteRenewal: Enrolled))[0];
        Assert.False(controller.ShouldAsk(fine, now));
        Assert.True(controller.ShouldAsk(expiredRecently, now));
        Assert.False(controller.ShouldAsk(expiredLongAgo, now));
        Assert.False(controller.ShouldAsk(Expiring(remoteRenewal: null), now));
        Assert.False(controller.ShouldAsk(Expiring(State(enrolled: false)), now));
        Assert.False(controller.ShouldAsk(Expiring(State(chainEndPending: true)), now));
        // A request already waits: an earlier attempt for this session.
        Assert.False(controller.ShouldAsk(Expiring(State(pending: Pending)), now));
        controller.Evaluate([fine]);
        controller.Evaluate([expiredLongAgo]);
        Assert.Empty(Renews);
    }

    [Fact]
    public async Task FinishesAWaitingRequestAtStartUp()
    {
        var (controller, seen) = await Controller();
        // Not expiring: only the start-up resumes it.
        var waiting = Servers(FakeCli.Server(Url, expiresIn: 10, remoteRenewal: State(pending: Pending)))[0];
        controller.Evaluate([waiting]);
        await Until(() => !controller.IsRunning(Url));
        Assert.Single(Renews);
        Assert.True(seen.Finished[0].Automatic);
        // Later reads do not start another.
        controller.Evaluate([waiting]);
        Assert.Single(Renews);
    }

    [Fact]
    public async Task TheStartUpWaitsForTheCapability()
    {
        var invocation = fake.Invocation();
        var controller = new RemoteRenewalController(() => invocation, () => now);
        var waiting = Servers(FakeCli.Server(Url, expiresIn: 10, remoteRenewal: State(pending: Pending)))[0];
        // Read before the CLI was asked: nothing yet, then the start-up once it answers.
        controller.Evaluate([waiting]);
        Assert.Empty(Renews);
        await controller.CheckCapabilityAsync(new ReleaseVersion(0, 58, 0));
        await Until(() => !controller.IsRunning(Url));
        Assert.Single(Renews);
    }

    [Fact]
    public async Task NeverTwoAtOnce()
    {
        fake.Set(new() { ["FAKE_RENEW_SLEEP"] = "2" });
        var (controller, seen) = await Controller();
        var server = Expiring(State(lastOutcome: "denied"));
        controller.AskOnPhone(server);
        controller.AskOnPhone(server);
        controller.Evaluate([Expiring()]);
        controller.Evaluate([Expiring()]);
        await Until(() => !controller.IsRunning(Url));
        Assert.Single(Renews);
        var (_, automatic) = Assert.Single(seen.Finished);
        Assert.False(automatic);
    }

    [Fact]
    public async Task WaitingRowAndCancel()
    {
        fake.Set(new() { ["FAKE_RENEW"] = "hang" });
        var (controller, seen) = await Controller();
        controller.Evaluate([Expiring()]);
        Assert.True(controller.IsRunning(Url));

        // Waiting, before the CLI has a request id, then with the page.
        var row = controller.Row(Expiring(), now);
        Assert.True(row.Waiting);
        Assert.Null(row.WaitingUrl);
        Assert.True(row.CanCancel);
        Assert.Null(row.OutcomeText);
        Assert.False(row.ShowAskOnPhone);
        row = controller.Row(Expiring(State(pending: Pending)), now);
        Assert.Equal("https://vl.example.com/me/renewals/rr_1", row.WaitingUrl);

        await Until(() => Renews.Count == 1);
        await controller.CancelAsync(Url);
        Assert.False(controller.IsRunning(Url));
        Assert.Equal([$"cli session renew --remote --server {Url} --wait --json",
                      $"cli session renew --remote --cancel --server {Url} --json"], Renews);
        // Only the cancel's outcome: the stopped wait has none.
        var (result, automatic) = Assert.Single(seen.Finished);
        Assert.Equal("cancelled", result.Outcome);
        Assert.False(automatic);
        row = controller.Row(Expiring(State(lastOutcome: "cancelled")), now);
        Assert.False(row.Waiting);
        Assert.Equal("Renewal request cancelled", row.OutcomeText);
        Assert.True(row.OutcomeIsError);
        Assert.True(row.ShowAskOnPhone);
        Assert.True(row.AskOnPhoneEnabled);
    }

    [Fact]
    public async Task CancelLosingToAnApproval()
    {
        fake.Set(new() { ["FAKE_CANCEL"] = "approved" });
        var (controller, seen) = await Controller();
        // A request from the terminal, not the app's.
        await controller.CancelAsync(Url);
        Assert.Equal([$"cli session renew --remote --cancel --server {Url} --json"], Renews);
        Assert.True(seen.Finished[0].Result.Approved);
    }

    [Fact]
    public async Task AskOnPhoneHonoursRetryAfter()
    {
        var (controller, seen) = await Controller();
        var later = now.AddMinutes(30);
        var server = Expiring(State(lastOutcome: "refused", retryAfter: later.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'")));
        var row = controller.Row(server, now);
        Assert.Equal("The server refused the renewal", row.OutcomeText);
        Assert.True(row.ShowAskOnPhone);
        Assert.False(row.AskOnPhoneEnabled);
        Assert.StartsWith("Ask again after ", row.AskOnPhoneNote);
        controller.AskOnPhone(server);
        Assert.Empty(Renews);

        now = later.AddSeconds(1);
        row = controller.Row(server, now);
        Assert.True(row.AskOnPhoneEnabled);
        Assert.Null(row.AskOnPhoneNote);
        controller.AskOnPhone(server);
        await Until(() => !controller.IsRunning(Url));
        Assert.Equal([$"cli session renew --remote --server {Url} --wait --json"], Renews);
        Assert.False(seen.Finished[0].Automatic);
    }

    [Fact]
    public async Task ARefusalsRetryAfterFromTheRun()
    {
        var retry = DateTimeOffset.UtcNow.AddHours(2);
        fake.Set(new() { ["FAKE_RENEW"] = "refuse", ["FAKE_RULE"] = "cooldown",
                         ["FAKE_RETRY_AFTER"] = retry.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'") });
        var (controller, _) = await Controller();
        controller.AskOnPhone(Expiring(State(lastOutcome: "denied")));
        await Until(() => !controller.IsRunning(Url));
        var row = controller.Row(Expiring(State(lastOutcome: "refused")), now);
        Assert.Equal("The server refused the renewal: asked again too soon after a denial", row.OutcomeText);
        Assert.False(row.AskOnPhoneEnabled);
        Assert.NotNull(row.AskOnPhoneNote);
    }

    [Theory]
    [InlineData("deny", "denied", "Renewal denied on the other device")]
    [InlineData("expire", "expired", "Renewal request expired before anyone approved it")]
    [InlineData("lapsed", "lapsed", "The approved session expired before this machine used it; sign in again")]
    [InlineData("chain-ended", "chain-ended", "This machine's session was ended; sign in again")]
    [InlineData("sign-in-again", "sign-in-again", "Remote renewal cannot renew this session; sign in again")]
    [InlineData("not-enrolled", "not-enrolled", "Remote renewal is off for this session")]
    [InlineData("unreachable", "unreachable", "The server cannot be reached; the request is kept")]
    [InlineData("crash", "error", "Remote renewal failed: varlatch session renew: the journal is unreadable")]
    public async Task EachOutcomesWords(string mode, string outcome, string text)
    {
        fake.Set(new() { ["FAKE_RENEW"] = mode });
        var (controller, seen) = await Controller();
        controller.Evaluate([Expiring()]);
        await Until(() => !controller.IsRunning(Url));
        Assert.Equal(outcome, seen.Finished[0].Result.Outcome);
        var row = controller.Row(Expiring(), now);
        Assert.Equal(text, row.OutcomeText);
        Assert.True(row.OutcomeIsError);
        Assert.True(row.ShowAskOnPhone);
    }

    [Fact]
    public async Task EnableShowsTheConfirmationThenTurnsOn()
    {
        fake.Set(new() { ["FAKE_ENABLE"] = "hang" });
        var (controller, _) = await Controller();
        var server = Servers(FakeCli.Server(Url))[0];
        controller.Evaluate([server]);
        var row = controller.Row(server, now);
        Assert.True(row.ShowToggle);
        Assert.False(row.ToggleOn);

        var enabling = controller.SetEnrolledAsync(Url, true);
        await Until(() => controller.Row(server, now).ConfirmUrl is not null);
        row = controller.Row(server, now);
        Assert.True(row.ToggleBusy);
        Assert.Equal("https://vl.example.com/me/renewal-enrollments/re_test", row.ConfirmUrl);
        Assert.NotNull(row.ConfirmExpiresAt);
        // Stopping the wait leaves the enrollment with the CLI, without a message.
        await Until(() => fake.Calls.Count(c => c.Contains("remote-renewal", StringComparison.Ordinal)) == 2);
        controller.StopEnrolling(Url);
        await enabling;
        row = controller.Row(server, now);
        Assert.False(row.ToggleBusy);
        Assert.Null(row.ConfirmUrl);
        Assert.Null(row.ToggleMessage);

        fake.Set(new() { ["FAKE_ENABLE"] = "confirm" });
        await controller.SetEnrolledAsync(Url, true);
        Assert.Null(controller.Row(server, now).ToggleMessage);
        Assert.Equal([$"cli session remote-renewal enable --server {Url} --no-wait --json",
                      $"cli session remote-renewal enable --server {Url} --json",
                      $"cli session remote-renewal enable --server {Url} --no-wait --json",
                      $"cli session remote-renewal enable --server {Url} --json"],
                     fake.Calls.Where(c => c.Contains("remote-renewal", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("expire", "The confirmation expired before anyone confirmed it. Turn remote renewal on again.")]
    [InlineData("token-entry", "This session came from a token. Sign in with the browser or a code, then turn remote renewal on.")]
    [InlineData("oidc-entry", "This session came from an OIDC sign-in. Sign in with the browser or a code, then turn remote renewal on.")]
    [InlineData("no-sign-in-method", "This session was not signed in here with the browser or a code, or an older CLI stored it. Sign in again, then turn remote renewal on.")]
    [InlineData("chain-end-pending", "An earlier sign-out is still finishing. Clean up first.")]
    [InlineData("blocked", "An administrator has blocked remote renewal on this server.")]
    [InlineData("too-old", "This server is too old for remote renewal.")]
    [InlineData("agent-run", "Not available inside an agent-safe run.")]
    public async Task EnableRefusals(string mode, string message)
    {
        fake.Set(new() { ["FAKE_ENABLE"] = mode });
        var (controller, _) = await Controller();
        var server = Servers(FakeCli.Server(Url))[0];
        controller.Evaluate([server]);
        await controller.SetEnrolledAsync(Url, true);
        var row = controller.Row(server, now);
        Assert.Equal(message, row.ToggleMessage);
        Assert.False(row.ToggleOn);
        Assert.False(row.ToggleBusy);
    }

    [Fact]
    public async Task Disable()
    {
        var (controller, _) = await Controller();
        var server = Expiring(State(lastOutcome: "denied"));
        controller.Evaluate([server]);
        Assert.True(controller.Row(server, now).ToggleOn);
        await controller.SetEnrolledAsync(Url, false);
        Assert.Contains($"cli session remote-renewal disable --server {Url}", fake.Calls);
        // The CLI keeps the key, so status still says enrolled; this session
        // shows off, offers no Ask on phone and is not asked for.
        var row = controller.Row(Expiring(), now);
        Assert.False(row.ToggleOn);
        Assert.False(row.ShowAskOnPhone);
        Assert.Null(row.ToggleMessage);
        Assert.False(controller.ShouldAsk(Expiring(), now));
        // A new session is the CLI's to say.
        Assert.True(controller.Row(Expiring(credentialId: "crd_new"), now).ToggleOn);

        fake.Set(new() { ["FAKE_DISABLE_RC"] = "69" });
        await controller.SetEnrolledAsync(Url, false);
        Assert.Equal("The server cannot be reached; remote renewal is unchanged.", controller.Row(server, now).ToggleMessage);
    }

    [Fact]
    public async Task ChainEndPendingAndCleanUp()
    {
        var (controller, _) = await Controller();
        var server = Servers(FakeCli.Server(Url, remoteRenewal: State(enrolled: false, chainEndPending: true)))[0];
        var row = controller.Row(server, now);
        Assert.True(row.ChainEndPending);
        Assert.True(row.CanCleanUp);
        Assert.Equal("Finishing sign-out when the server is reachable", RenewalText.ChainEndPending);
        await controller.CleanUpAsync();
        Assert.Contains("cli session cleanup --json", fake.Calls);
        Assert.Null(controller.Row(server, now).CleanupMessage);

        fake.Set(new() { ["FAKE_CLEANUP_RC"] = "69" });
        await controller.CleanUpAsync();
        row = controller.Row(server, now);
        Assert.Equal("Not finished yet. The CLI tries again by itself.", row.CleanupMessage);
        Assert.True(row.CanCleanUp);
        // Nothing pending: nothing shown.
        Assert.False(controller.Row(Expiring(), now).ChainEndPending);
    }

    [Fact]
    public async Task AnOlderCliHidesEverything()
    {
        var (controller, seen) = await Controller(capable: false);
        Assert.Equal(RemoteRenewalCapabilities.None, controller.Capabilities);
        var server = Expiring(State(pending: Pending, chainEndPending: true));
        controller.Evaluate([server]);
        controller.AskOnPhone(server);
        await controller.CancelAsync(Url);
        await controller.SetEnrolledAsync(Url, true);
        await controller.CleanUpAsync();
        Assert.Same(RenewalRow.Hidden, controller.Row(server, now));
        Assert.False(controller.Row(server, now).Visible);
        Assert.Empty(seen.Finished);
        Assert.Equal(["cli help session"], fake.Calls);
    }

    [Fact]
    public async Task TheCapabilityIsAskedOncePerVersion()
    {
        var (controller, _) = await Controller();
        await controller.CheckCapabilityAsync(new ReleaseVersion(0, 58, 0));
        Assert.Single(fake.Calls, c => c == "cli help session");
        await controller.CheckCapabilityAsync(new ReleaseVersion(0, 59, 0));
        Assert.Equal(2, fake.Calls.Count(c => c == "cli help session"));
        await controller.CheckCapabilityAsync(null);
        Assert.False(controller.Capabilities.Renew);
    }

    [Fact]
    public async Task S1_AWaitThatEndedWithoutAnOutcomeOffersAskOnPhone()
    {
        fake.Set(new() { ["FAKE_RENEW"] = "unreachable" });
        var (controller, _) = await Controller();
        controller.Evaluate([Expiring()]);
        await Until(() => !controller.IsRunning(Url));
        // The request stays in the CLI's journal, so status still has it.
        var row = controller.Row(Expiring(State(pending: Pending)), now);
        Assert.False(row.Waiting);
        Assert.Equal("The server cannot be reached; the request is kept", row.OutcomeText);
        Assert.True(row.ShowAskOnPhone);
        Assert.True(row.AskOnPhoneEnabled);
        Assert.True(row.CanCancel);
        // Ask on phone resumes it.
        fake.Set(new() { ["FAKE_RENEW"] = "approve" });
        controller.AskOnPhone(Expiring(State(pending: Pending)));
        await Until(() => !controller.IsRunning(Url));
        Assert.Equal(2, Renews.Count);
    }

    [Fact]
    public async Task S2_OffThenOnSaysWhyItStaysOff()
    {
        var (controller, _) = await Controller();
        var server = Expiring();
        controller.Evaluate([server]);
        await Until(() => !controller.IsRunning(Url));
        await controller.SetEnrolledAsync(Url, false);
        // disable keeps the key: enable answers already-enrolled.
        fake.Set(new() { ["FAKE_ENABLE"] = "already-enrolled" });
        await controller.SetEnrolledAsync(Url, true);
        var row = controller.Row(server, now);
        Assert.False(row.ToggleOn);
        Assert.Equal("Remote renewal was turned off for this session. Sign in again, then turn it on.", row.ToggleMessage);
        Assert.False(controller.ShouldAsk(Expiring(), now + RemoteRenewalController.RetryDelay));
    }

    [Fact]
    public void S3_AnEmptyOutcomeFallsBackOnTheExitStatus()
    {
        var result = RenewalResult.From(Url, new CliResult(75, """
            {"version":1,"server":"https://vl.example.com","outcome":"","requestId":null,"url":null,"expiresAt":null,
             "credentialExpiresAt":null,"rule":null,"retryAfter":null,
             "message":"Another varlatch process is handling the renewal request for https://vl.example.com; run the command again."}
            """));
        Assert.Equal("pending", result.Outcome);
        Assert.Equal("Still waiting for approval", RenewalText.Outcome(result.Outcome, result.Rule, result.Detail));
    }

    [Fact]
    public async Task TheLaterRetryAfterWins()
    {
        var soon = DateTimeOffset.UtcNow.AddMinutes(5);
        var later = DateTimeOffset.UtcNow.AddHours(3);
        fake.Set(new() { ["FAKE_RENEW"] = "refuse", ["FAKE_RETRY_AFTER"] = soon.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'") });
        var (controller, _) = await Controller();
        controller.AskOnPhone(Expiring(State(lastOutcome: "denied")));
        await Until(() => !controller.IsRunning(Url));
        var status = Expiring(State(lastOutcome: "refused", retryAfter: later.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'")));
        Assert.False(controller.Row(status, soon.AddMinutes(1)).AskOnPhoneEnabled);
        Assert.True(controller.Row(status, later.AddMinutes(1)).AskOnPhoneEnabled);
    }

    [Fact]
    public async Task AManualRunThatRecordedNothingAlsoHoldsTheAutomaticOne()
    {
        fake.Set(new() { ["FAKE_RENEW"] = "unreachable" });
        var (controller, _) = await Controller();
        controller.AskOnPhone(Expiring(State(lastOutcome: "denied")));
        await Until(() => !controller.IsRunning(Url));
        Assert.False(controller.ShouldAsk(Expiring(), now));
        Assert.True(controller.ShouldAsk(Expiring(), now + RemoteRenewalController.RetryDelay));
    }

    [Theory]
    [InlineData("not-tip", "This machine's renewals have a newer session this computer does not hold. End it from the dashboard (Account, Sessions).")]
    [InlineData("too-old", "The server is too old for remote renewal. The earlier sessions stay live until they expire or are ended from the dashboard.")]
    [InlineData("not-ended", "Not finished yet. The CLI tries again by itself.")]
    public async Task CleanUpAnswers(string answer, string message)
    {
        fake.Set(new() { ["FAKE_CLEANUP_RC"] = "69", ["FAKE_CLEANUP_ANSWER"] = answer });
        var (controller, _) = await Controller();
        var server = Servers(FakeCli.Server(Url, remoteRenewal: State(enrolled: false, chainEndPending: true)))[0];
        await controller.CleanUpAsync();
        Assert.Equal(message, controller.Row(server, now).CleanupMessage);
    }

    [Fact]
    public async Task QuittingAsksForNoRefresh()
    {
        fake.Set(new() { ["FAKE_RENEW"] = "hang" });
        var (controller, _) = await Controller();
        var refreshes = 0;
        controller.NeedsRefresh += () => Interlocked.Increment(ref refreshes);
        controller.Evaluate([Expiring()]);
        await Until(() => Renews.Count == 1);
        controller.StopAll();
        await Until(() => !controller.IsRunning(Url));
        await Task.Delay(100);
        Assert.Equal(0, refreshes);
    }

    [Fact]
    public async Task StopAllEndsTheWaitWithoutAnOutcome()
    {
        fake.Set(new() { ["FAKE_RENEW"] = "hang" });
        var (controller, seen) = await Controller();
        controller.Evaluate([Expiring()]);
        Assert.True(controller.IsRunning(Url));
        await Until(() => Renews.Count == 1);
        controller.StopAll();
        await Until(() => !controller.IsRunning(Url));
        Assert.Empty(seen.Finished);
        // Stopping never cancels the request.
        Assert.DoesNotContain(fake.Calls, c => c.Contains("--cancel", StringComparison.Ordinal));
    }
}
