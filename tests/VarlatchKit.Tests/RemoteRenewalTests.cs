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
            {"enrolled":true,"disabled":true,"pending":{"requestedAt":"2026-12-05T10:00:00Z","expiresAt":"2026-12-05T10:10:00.000Z",
             "url":"https://vl.example.com/me/renewals/rr_1"},"lastOutcome":"denied","retryAfter":"2026-12-05T11:00:00Z",
             "chainEndPending":true}
            """)))!.Servers[0];
        var state = server.RemoteRenewal;
        Assert.True(state.Enrolled);
        Assert.True(state.Disabled);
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
            FakeCli.Server("https://b.example.com", remoteRenewal: """{"enrolled":"yes","disabled":"yes","pending":"soon","lastOutcome":7,"retryAfter":"later","chainEndPending":1}"""),
            FakeCli.Server("https://c.example.com", remoteRenewal: "null"));
        var servers = StatusDocument.Parse(status)!.Servers;
        Assert.Equal(new RemoteRenewalState(true, null, null, null, false, false), servers[0].RemoteRenewal);
        Assert.False(servers[0].RemoteRenewal.Disabled);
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
    [InlineData("refused", "disabled", "Turned off for this session. Sign in again to turn it on.")]
    [InlineData("cancelled", "disabled", "Turned off for this session. Sign in again to turn it on.")]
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
                                string? retryAfter = null, bool chainEndPending = false, bool disabled = false) =>
        $"{{\"enrolled\":{(enrolled ? "true" : "false")}" +
        (disabled ? ",\"disabled\":true" : "") +
        $",\"pending\":{pending}," +
        $"\"lastOutcome\":{(lastOutcome is null ? "null" : $"\"{lastOutcome}\"")}," +
        $"\"retryAfter\":{(retryAfter is null ? "null" : $"\"{retryAfter}\"")},\"chainEndPending\":{(chainEndPending ? "true" : "false")}}}";

    private const string Pending = """{"requestedAt":"2026-12-05T10:00:00Z","expiresAt":"2099-12-05T10:10:00Z","url":"https://vl.example.com/me/renewals/rr_1"}""";

    private static string PendingJson(string id, DateTimeOffset requestedAt, DateTimeOffset? expiresAt) =>
        $"{{\"requestedAt\":\"{requestedAt.UtcDateTime:yyyy-MM-dd'T'HH:mm:ss'Z'}\"," +
        $"\"expiresAt\":{(expiresAt is { } e ? $"\"{e.UtcDateTime:yyyy-MM-dd'T'HH:mm:ss'Z'}\"" : "null")}," +
        $"\"url\":\"{Url}/me/renewals/{id}\"}}";

    private IReadOnlyList<string> Renews => fake.Calls.Where(c => c.StartsWith("cli session renew", StringComparison.Ordinal)).ToList();

    private IReadOnlyList<string> Whoamis => fake.Calls.Where(c => c.StartsWith("cli whoami", StringComparison.Ordinal)).ToList();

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
    public async Task AskOnPhoneShowsWhileTheMachineCanStillAsk()
    {
        var (controller, _) = await Controller();
        ServerStatus Ended(double hoursAgo, string more = "") => Servers(FakeCli.Server(Url, expiresIn: -hoursAgo, expired: true,
            remoteRenewal: "{\"enrolled\":true" + more + "}"))[0];

        // Never asked before, and off for a month: offered, not asked by itself.
        Assert.True(controller.Row(Ended(720), now).AskOnPhoneEnabled);
        Assert.False(controller.ShouldAsk(Ended(720), now));
        Assert.True(controller.Row(Ended(720, ",\"canAsk\":true"), now).ShowAskOnPhone);
        Assert.True(controller.Row(Expiring(), now).ShowAskOnPhone);

        // The server said it can no longer ask, also after an earlier answer.
        Assert.False(controller.Row(Ended(720, ",\"canAsk\":false"), now).ShowAskOnPhone);
        Assert.False(controller.Row(Ended(1, ",\"canAsk\":false,\"lastOutcome\":\"denied\""), now).ShowAskOnPhone);

        // Nothing to ask for yet.
        Assert.False(controller.Row(Servers(FakeCli.Server(Url, remoteRenewal: Enrolled))[0], now).ShowAskOnPhone);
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
    [InlineData("disabled", "Turned off for this session. Sign in again to turn it on.")]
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
        Assert.True(controller.Row(server, now).ToggleEnabled);
        await controller.SetEnrolledAsync(Url, false);
        Assert.Contains($"cli session remote-renewal disable --server {Url}", fake.Calls);

        // The CLI records disabled:true in status --json (enrolled stays true).
        var disabled = Expiring(State(enrolled: true, disabled: true));
        var row = controller.Row(disabled, now);
        Assert.False(row.ToggleOn);
        Assert.True(row.Disabled);
        Assert.False(row.ToggleEnabled);
        Assert.Equal("Turned off for this session. Sign in again to turn it on.", row.DisabledNote);
        Assert.False(row.ShowAskOnPhone);
        Assert.Null(row.ToggleMessage);
        Assert.False(controller.ShouldAsk(disabled, now));
        controller.AskOnPhone(disabled);
        Assert.Empty(Renews);
        // A fresh sign-in clears disabled.
        var fresh = Expiring(credentialId: "crd_new");
        Assert.True(controller.Row(fresh, now).ToggleOn);
        Assert.False(controller.Row(fresh, now).Disabled);
        Assert.True(controller.Row(fresh, now).ToggleEnabled);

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
    public async Task S1_AWaitThatEndedWithoutAnOutcomeOffersAskOnPhoneAndKeepsLink()
    {
        fake.Set(new() { ["FAKE_RENEW"] = "unreachable", ["FAKE_REQUEST_ID"] = "rr_1" });
        var (controller, _) = await Controller();
        controller.Evaluate([Expiring()]);
        await Until(() => !controller.IsRunning(Url));
        // The request stays in the CLI's journal, so status still has it, with its page link and Cancel.
        var row = controller.Row(Expiring(State(pending: Pending)), now);
        Assert.False(row.Waiting);
        Assert.Equal("The server cannot be reached; the request is kept", row.OutcomeText);
        Assert.Equal("https://vl.example.com/me/renewals/rr_1", row.WaitingUrl);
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
    public async Task StillPendingRunKeepsRequestPageLink()
    {
        fake.Set(new() { ["FAKE_RENEW"] = "pending", ["FAKE_REQUEST_ID"] = "rr_1" });
        var (controller, _) = await Controller();
        controller.Evaluate([Expiring()]);
        await Until(() => !controller.IsRunning(Url));
        var row = controller.Row(Expiring(State(pending: Pending)), now);
        Assert.False(row.Waiting);
        Assert.Equal("Still waiting for approval", row.OutcomeText);
        Assert.False(row.OutcomeIsError);
        Assert.Equal("https://vl.example.com/me/renewals/rr_1", row.WaitingUrl);
        Assert.True(row.CanCancel);
        // Even before status --json includes pending, the CLI's JSON URL is kept.
        var beforeStatus = controller.Row(Expiring(), now);
        Assert.Equal("https://vl.example.com/me/renewals/rr_1", beforeStatus.WaitingUrl);
        Assert.True(beforeStatus.CanCancel);
    }

    [Fact]
    public async Task S2_DisabledRefusalUsesPlainWordingAndDropsOnFreshSignIn()
    {
        fake.Set(new() { ["FAKE_ENABLE"] = "disabled" });
        var (controller, _) = await Controller();
        var server = Expiring(State(enrolled: true, disabled: false));
        controller.Evaluate([server]);
        await Until(() => !controller.IsRunning(Url));
        await controller.SetEnrolledAsync(Url, true);
        var row = controller.Row(server, now);
        Assert.Equal("Turned off for this session. Sign in again to turn it on.", row.ToggleMessage);
        // A fresh sign-in (new credential id) drops the old session's enable refusal.
        var fresh = Expiring(credentialId: "crd_fresh");
        Assert.Null(controller.Row(fresh, now).ToggleMessage);

        // Renew returning rule disabled uses the same wording, not generic "refused".
        fake.Set(new() { ["FAKE_RENEW"] = "disabled" });
        controller.AskOnPhone(fresh);
        await Until(() => !controller.IsRunning(Url));
        Assert.Equal("Turned off for this session. Sign in again to turn it on.", controller.Row(fresh, now).OutcomeText);
    }

    [Fact]
    public void S3_AnEmptyOrMissingOutcomeFallsBackOnExitStatusOrStderr()
    {
        var empty75 = RenewalResult.From(Url, new CliResult(75, """
            {"version":1,"server":"https://vl.example.com","outcome":"","requestId":null,"url":null,"expiresAt":null,
             "credentialExpiresAt":null,"rule":null,"retryAfter":null,
             "message":"Another varlatch process is handling the renewal request for https://vl.example.com; run the command again."}
            """));
        Assert.Equal("pending", empty75.Outcome);
        Assert.Equal("Still waiting for approval", RenewalText.Outcome(empty75.Outcome, empty75.Rule, empty75.Detail));

        var missing69 = RenewalResult.From(Url, new CliResult(69, """{"version":1,"server":"https://vl.example.com"}"""));
        Assert.Equal("unreachable", missing69.Outcome);
        Assert.Equal("The server cannot be reached; the request is kept", RenewalText.Outcome(missing69.Outcome, missing69.Rule, missing69.Detail));

        var unknownWithStderr = RenewalResult.From(Url, new CliResult(1, """{"version":1,"outcome":""}""", "varlatch: detail\nvarlatch: failed to lock journal\n"));
        Assert.Equal("error", unknownWithStderr.Outcome);
        Assert.Equal("Remote renewal failed: varlatch: failed to lock journal", RenewalText.Outcome(unknownWithStderr.Outcome, unknownWithStderr.Rule, unknownWithStderr.Detail));

        // JSON stdout with empty stderr must not leak "}" as the detail.
        var unknownEmptyStderr = RenewalResult.From(Url, new CliResult(1, """{"version":1,"outcome":""}""", ""));
        Assert.Equal("error", unknownEmptyStderr.Outcome);
        Assert.Equal("Remote renewal failed", RenewalText.Outcome(unknownEmptyStderr.Outcome, unknownEmptyStderr.Rule, unknownEmptyStderr.Detail));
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
        await Task.Delay(100, TestContext.Current.CancellationToken);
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

    [Fact]
    public async Task CancelNoneClearsWaitingRowWithoutError()
    {
        fake.Set(new() { ["FAKE_CANCEL"] = "none" });
        var (controller, seen) = await Controller();
        var waiting = Servers(FakeCli.Server(Url, expiresIn: 10, remoteRenewal: State(pending: Pending)))[0];
        // Pre-populate servers without startup renew by passing disabled/non-pending first, then evaluating.
        controller.Evaluate([Servers(FakeCli.Server(Url, expiresIn: 10))[0]]);
        controller.Evaluate([waiting]);
        await controller.CancelAsync(Url);
        Assert.Equal([$"cli session renew --remote --cancel --server {Url} --json"], Renews);
        var (result, _) = Assert.Single(seen.Finished);
        Assert.Equal("none", result.Outcome);
        Assert.Equal(0, result.ExitCode);
        // Even before status refreshes, the stale waiting row is cleared and never shown as an error.
        var row = controller.Row(waiting, now);
        Assert.False(row.Waiting);
        Assert.Null(row.WaitingUrl);
        Assert.False(row.CanCancel);
        Assert.Null(row.OutcomeText);
        Assert.False(row.OutcomeIsError);
    }

    [Theory]
    [InlineData("denied", 77, "Renewal denied on the other device")]
    [InlineData("expired", 80, "Renewal request expired before anyone approved it")]
    public async Task CancelAlreadyDeniedOrExpiredHandledLikeRunOutcome(string outcome, int exitCode, string text)
    {
        fake.Set(new() { ["FAKE_CANCEL"] = outcome });
        var (controller, seen) = await Controller();
        var waiting = Expiring(State(pending: Pending));
        controller.Evaluate([Servers(FakeCli.Server(Url, expiresIn: 10))[0]]);
        controller.Evaluate([waiting]);
        await controller.CancelAsync(Url);
        var (result, automatic) = Assert.Single(seen.Finished);
        Assert.False(automatic);
        Assert.Equal(outcome, result.Outcome);
        Assert.Equal(exitCode, result.ExitCode);
        var row = controller.Row(Expiring(State(lastOutcome: outcome)), now);
        Assert.False(row.Waiting);
        Assert.Equal(text, row.OutcomeText);
        Assert.True(row.OutcomeIsError);
        Assert.True(row.ShowAskOnPhone);
    }

    [Fact]
    public async Task StaleLastResultDoesNotHideNewerPendingRequest()
    {
        fake.Set(new() { ["FAKE_RENEW"] = "deny", ["FAKE_REQUEST_ID"] = "rr_old" });
        var (controller, _) = await Controller();
        controller.Evaluate([Expiring()]);
        await Until(() => !controller.IsRunning(Url));
        Assert.Equal("Renewal denied on the other device", controller.Row(Expiring(), now).OutcomeText);

        // A newer pending request arrives (different id / requested after the denial).
        var newer = PendingJson("rr_new", now.AddSeconds(5), now.AddMinutes(10));
        var server = Expiring(State(pending: newer, lastOutcome: "denied"));
        var row = controller.Row(server, now.AddSeconds(5));
        Assert.True(row.Waiting);
        Assert.Equal($"{Url}/me/renewals/rr_new", row.WaitingUrl);
        Assert.Null(row.OutcomeText);
        Assert.True(row.CanCancel);

        // Evaluate also prunes the stale denial on a fresh status read.
        controller.Evaluate([server], readStartedAt: now.AddSeconds(5));
        Assert.Null(controller.LastResult(server));
    }

    [Fact]
    public async Task PrunesStale69ExplanationOnlyByStatusReadStartedAfterRunFinished()
    {
        fake.Set(new() { ["FAKE_RENEW"] = "unreachable", ["FAKE_REQUEST_ID"] = "rr_1" });
        var (controller, _) = await Controller();
        var readBeforeRunFinished = now.AddSeconds(-2);
        controller.Evaluate([Expiring()]);
        await Until(() => !controller.IsRunning(Url));
        Assert.Equal("The server cannot be reached; the request is kept", controller.Row(Expiring(), now).OutcomeText);

        // A status read that STARTED before the 69 run finished must NOT prune the 69 explanation.
        controller.Evaluate([Expiring()], readStartedAt: readBeforeRunFinished);
        Assert.Equal("The server cannot be reached; the request is kept", controller.Row(Expiring(), now).OutcomeText);

        // A status read that STARTED after the 69 run finished DOES prune it once pending is gone.
        var settled = Expiring(State(lastOutcome: "denied"));
        controller.Evaluate([settled], readStartedAt: now.AddSeconds(1));
        Assert.Null(controller.LastResult(settled));
        Assert.Equal("Renewal denied on the other device", controller.Row(settled, now.AddSeconds(1)).OutcomeText);
    }

    [Theory]
    [InlineData("approved")]
    [InlineData("denied")]
    [InlineData("expired")]
    public async Task WhoamiResumesAfterUnreachableAndSettlesRow(string settledOutcome)
    {
        fake.Set(new() { ["FAKE_RENEW"] = "unreachable", ["FAKE_REQUEST_ID"] = "rr_1" });
        var (controller, _) = await Controller();
        var pending = PendingJson("rr_1", now.AddSeconds(-5), now.AddMinutes(10));
        var settled = new TaskCompletionSource<ServerStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new SessionStore(new Preferences(cliPath: FakeCli.ScriptPath), fake.System(), clock: () => now);
        controller.NeedsRefresh += () => _ = store.RefreshAsync();
        store.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(SessionStore.AllServers)) return;
            var servers = store.Servers;
            controller.Evaluate(servers, store.LastReadStarted);
            // The store publishes AllServers before Evaluate clears the previous waiting link.
            if (servers.Count == 1 && servers[0].RemoteRenewal.Pending is null)
                settled.TrySetResult(servers[0]);
        };

        // Start with the pending request in status.json, so startup --wait runs and ends 69.
        fake.SetStatus(FakeCli.Status(FakeCli.Server(Url, expiresIn: 1, expiring: true, credentialId: "crd_x",
                                                     remoteRenewal: State(pending: pending))));
        await store.RefreshAsync();
        await Until(() => !controller.IsRunning(Url));
        Assert.Single(Renews);
        Assert.Empty(Whoamis);

        // Configure whoami to settle status.json into the target outcome on its first call.
        var settledStatus = settledOutcome == "approved"
            ? FakeCli.Status(FakeCli.Server(Url, expiresIn: 10, expiring: false, credentialId: "crd_new",
                                            remoteRenewal: State(lastOutcome: "approved")))
            : FakeCli.Status(FakeCli.Server(Url, expiresIn: 1, expiring: true, credentialId: "crd_x",
                                            remoteRenewal: State(lastOutcome: settledOutcome)));
        fake.SetWhoamiSettleStatus(settledStatus);

        // Before 60s, no whoami runs.
        now = now.AddSeconds(30);
        controller.Tick();
        Assert.Empty(Whoamis);

        // At 60s, whoami runs (never a second session renew --remote), settles status.json, and refreshes.
        now = now.AddSeconds(31);
        controller.Tick();
        await Until(() => Whoamis.Count == 1 && !controller.IsResuming(Url));
        var finalServer = await settled.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Single(Renews);
        Assert.Equal([$"cli whoami --server {Url} --json"], Whoamis);
        var row = controller.Row(finalServer, now);
        Assert.False(row.Waiting);
        Assert.Null(row.WaitingUrl);
        Assert.False(row.CanCancel);
        var expected = settledOutcome switch
        {
            "approved" => "Renewed from another device",
            "denied" => "Renewal denied on the other device",
            _ => "Renewal request expired before anyone approved it",
        };
        Assert.Equal(expected, row.OutcomeText);

        // Once settled, further ticks do not run whoami again.
        now = now.AddMinutes(5);
        controller.Tick();
        Assert.Single(Whoamis);
    }

    [Fact]
    public async Task DisabledServerWithPendingNeverRunsRenewAndResumesWithWhoamiAndBacksOff()
    {
        var (controller, _) = await Controller();
        var pending = PendingJson("rr_dis", now.AddSeconds(-5), now.AddMinutes(30));
        var disabledPending = Expiring(State(enrolled: true, disabled: true, pending: pending));

        // Startup with disabled + pending MUST NOT run session renew --remote; runs whoami immediately.
        controller.Evaluate([disabledPending], readStartedAt: now);
        Assert.Empty(Renews);
        await Until(() => Whoamis.Count == 1 && !controller.IsResuming(Url));
        Assert.Equal([$"cli whoami --server {Url} --json"], Whoamis);
        var row = controller.Row(disabledPending, now);
        Assert.True(row.Waiting);
        Assert.Equal($"{Url}/me/renewals/rr_dis", row.WaitingUrl);
        Assert.True(row.CanCancel);
        Assert.False(row.ShowAskOnPhone);
        Assert.True(row.Disabled);
        Assert.Equal("Turned off for this session. Sign in again to turn it on.", row.DisabledNote);

        // Backoff: 60s -> 120s -> 240s -> 480s -> 600s.
        now = now.AddSeconds(59);
        controller.Tick();
        Assert.Single(Whoamis);
        now = now.AddSeconds(1); // +60s
        controller.Tick();
        await Until(() => Whoamis.Count == 2 && !controller.IsResuming(Url));

        now = now.AddSeconds(119);
        controller.Tick();
        Assert.Equal(2, Whoamis.Count);
        now = now.AddSeconds(1); // +120s
        controller.Tick();
        await Until(() => Whoamis.Count == 3 && !controller.IsResuming(Url));

        // Request id change resets the schedule.
        var nextPending = PendingJson("rr_dis2", now, now.AddMinutes(30));
        controller.Evaluate([Expiring(State(enrolled: true, disabled: true, pending: nextPending))], readStartedAt: now.AddSeconds(1));
        await Until(() => Whoamis.Count == 4 && !controller.IsResuming(Url));

        // Removing the server stops resuming.
        controller.Evaluate([], readStartedAt: now.AddSeconds(2));
        now = now.AddMinutes(20);
        controller.Tick();
        Assert.Equal(4, Whoamis.Count);
        Assert.Empty(Renews);
    }

    [Fact]
    public async Task StaleDelayedReadDoesNotTearDownWhoamiResumeAndOnlyWhoamiSettlesIt()
    {
        fake.Set(new() { ["FAKE_RENEW"] = "unreachable", ["FAKE_REQUEST_ID"] = "rr_1" });
        var (controller, _) = await Controller();
        var pending = PendingJson("rr_1", now.AddSeconds(-5), now.AddMinutes(10));
        var pendingServer = Expiring(State(pending: pending));
        var staleReadStarted = now.AddSeconds(-10);

        controller.Evaluate([pendingServer], readStartedAt: now);
        await Until(() => !controller.IsRunning(Url));
        Assert.Single(Renews);

        // A delayed status read that started BEFORE the 69 run arrives with pending:null.
        // It must NOT prune the 69 explanation and must NOT tear down the resume schedule.
        controller.Evaluate([Expiring()], readStartedAt: staleReadStarted);
        Assert.Equal("The server cannot be reached; the request is kept", controller.Row(pendingServer, now).OutcomeText);

        // At +60s, ONLY whoami runs (no second renew) and settles the request.
        now = now.AddSeconds(60);
        controller.Tick();
        await Until(() => Whoamis.Count == 1 && !controller.IsResuming(Url));
        Assert.Single(Renews);

        // Fresh status read after whoami shows denied -> row settles.
        var settled = Expiring(State(lastOutcome: "denied"));
        controller.Evaluate([settled], readStartedAt: now.AddSeconds(1));
        Assert.Equal("Renewal denied on the other device", controller.Row(settled, now.AddSeconds(1)).OutcomeText);
    }

    [Fact]
    public async Task CancelReturning69WithPendingStillSetResumesViaWhoami()
    {
        fake.Set(new() { ["FAKE_CANCEL"] = "unreachable", ["FAKE_REQUEST_ID"] = "rr_1" });
        var (controller, _) = await Controller();
        var pending = PendingJson("rr_1", now.AddSeconds(-5), now.AddMinutes(10));
        var pendingServer = Expiring(State(pending: pending));
        // Skip startup wait with an already-live read, then show pending.
        controller.Evaluate([Servers(FakeCli.Server(Url, expiresIn: 10))[0]], readStartedAt: now);
        controller.Evaluate([pendingServer], readStartedAt: now.AddSeconds(1));

        await controller.CancelAsync(Url);
        Assert.Equal([$"cli session renew --remote --cancel --server {Url} --json"], Renews);

        // Status still has pending after Cancel returned 69; at +60s whoami resumes it.
        now = now.AddSeconds(2);
        controller.Evaluate([pendingServer], readStartedAt: now);
        Assert.Empty(Whoamis);

        now = now.AddSeconds(60);
        controller.Tick();
        await Until(() => Whoamis.Count == 1 && !controller.IsResuming(Url));
        Assert.Single(Renews);

        // Settled as approved after whoami.
        var approved = Servers(FakeCli.Server(Url, expiresIn: 10, credentialId: "crd_new", remoteRenewal: State(lastOutcome: "approved")))[0];
        controller.Evaluate([approved], readStartedAt: now.AddSeconds(1));
        Assert.Equal("Renewed from another device", controller.Row(approved, now.AddSeconds(1)).OutcomeText);
    }

    [Fact]
    public async Task DisableFailingDuringATickSkipsWithoutTearingDownSchedule()
    {
        fake.Set(new() { ["FAKE_RENEW"] = "unreachable", ["FAKE_REQUEST_ID"] = "rr_1" });
        var (controller, _) = await Controller();
        var pending = PendingJson("rr_1", now.AddSeconds(-5), now.AddMinutes(10));
        var pendingServer = Expiring(State(pending: pending));
        controller.Evaluate([pendingServer], readStartedAt: now);
        await Until(() => !controller.IsRunning(Url));

        // Start a slow Disable that will fail with 69.
        fake.Set(new() { ["FAKE_DISABLE_RC"] = "69", ["FAKE_DISABLE_SLEEP"] = "1" });
        var disabling = controller.SetEnrolledAsync(Url, false);
        Assert.Contains(Url, controller.Toggling);

        // Tick at +60s while Disable is running: MUST skip (no whoami yet) and NOT tear down schedule.
        now = now.AddSeconds(60);
        controller.Tick();
        Assert.Empty(Whoamis);

        await disabling;
        Assert.DoesNotContain(Url, controller.Toggling);

        // Next tick after Disable failed: schedule is intact, so whoami runs now.
        now = now.AddSeconds(1);
        controller.Tick();
        await Until(() => Whoamis.Count == 1 && !controller.IsResuming(Url));
    }

    [Fact]
    public async Task Unreachable69WithNullUrlRemembersPendingSeenDuringWaitThenShowsDenied()
    {
        fake.Set(new() { ["FAKE_RENEW"] = "unreachable-no-url", ["FAKE_RENEW_SLEEP"] = "1" });
        var (controller, _) = await Controller();
        var pending = PendingJson("rr_seen", now, now.AddMinutes(10));

        // Start --wait before status has pending.
        controller.Evaluate([Expiring()], readStartedAt: now);
        Assert.True(controller.IsRunning(Url));

        // While --wait is running, status --json reports the pending request (id + url).
        now = now.AddSeconds(1);
        controller.Evaluate([Expiring(State(pending: pending))], readStartedAt: now);

        // --wait finishes 69 with requestId:null, url:null.
        await Until(() => !controller.IsRunning(Url));

        // Even with pending temporarily absent from status, the remembered URL + Cancel stay on the row.
        var after69 = controller.Row(Expiring(), now);
        Assert.Equal("The server cannot be reached; the request is kept", after69.OutcomeText);
        Assert.Equal($"{Url}/me/renewals/rr_seen", after69.WaitingUrl);
        Assert.True(after69.CanCancel);

        // A denial recorded elsewhere arrives on a fresh status read -> row shows denied.
        var denied = Expiring(State(lastOutcome: "denied"));
        controller.Evaluate([denied], readStartedAt: now.AddSeconds(2));
        var row = controller.Row(denied, now.AddSeconds(2));
        Assert.Equal("Renewal denied on the other device", row.OutcomeText);
        Assert.True(row.OutcomeIsError);
        Assert.Null(row.WaitingUrl);
        Assert.False(row.CanCancel);
    }

    [Fact]
    public async Task CancelIsNotBlockedByRunningWhoami()
    {
        fake.Set(new() { ["FAKE_WHOAMI_SLEEP"] = "600", ["FAKE_CANCEL"] = "cancelled" });
        var (controller, seen) = await Controller();
        var pending = PendingJson("rr_hang", now.AddSeconds(-5), now.AddMinutes(10));
        controller.Evaluate([Expiring(State(enrolled: true, disabled: true, pending: pending))], readStartedAt: now);
        await Until(() => controller.IsResuming(Url) && Whoamis.Count == 1);

        // Cancel stops the hanging whoami first and finishes promptly.
        var cancelTask = controller.CancelAsync(Url);
        var finished = await Task.WhenAny(cancelTask, Task.Delay(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        Assert.Same(cancelTask, finished);
        await cancelTask;
        Assert.False(controller.IsResuming(Url));
        Assert.Equal("cancelled", Assert.Single(seen.Finished).Result.Outcome);
    }

    [Fact]
    public async Task FinalPreExpiryAttemptCountsOnlyWhenActuallyMadeAndStopsAtExpiry()
    {
        fake.Set(new() { ["FAKE_RENEW"] = "unreachable", ["FAKE_REQUEST_ID"] = "rr_exp" });
        var (controller, _) = await Controller();
        var expiresAt = now.AddMinutes(10);
        var pending = PendingJson("rr_exp", now, expiresAt);
        var pendingServer = Expiring(State(pending: pending));
        controller.Evaluate([pendingServer], readStartedAt: now);
        await Until(() => !controller.IsRunning(Url));

        // 1st at +1m, 2nd at +3m, 3rd at +7m -> +7m + 8m = +15m >= +10m, so final pre-expiry scheduled at +9m45s.
        now = now.AddMinutes(1);
        controller.Tick();
        await Until(() => Whoamis.Count == 1 && !controller.IsResuming(Url));

        now = now.AddMinutes(2);
        controller.Tick();
        await Until(() => Whoamis.Count == 2 && !controller.IsResuming(Url));

        now = now.AddMinutes(4);
        controller.Tick();
        await Until(() => Whoamis.Count == 3 && !controller.IsResuming(Url));

        // At +9m45s (final pre-expiry slot), Disable is running so the tick SKIPS.
        fake.Set(new() { ["FAKE_DISABLE_RC"] = "69", ["FAKE_DISABLE_SLEEP"] = "1" });
        var disabling = controller.SetEnrolledAsync(Url, false);
        now = expiresAt - RemoteRenewalController.PreExpiryLead;
        controller.Tick();
        Assert.Equal(3, Whoamis.Count); // Skipped: must NOT count as made.

        await disabling;

        // Still before expiry (+9m58s): final pre-expiry attempt is ACTUALLY made now.
        now = expiresAt - TimeSpan.FromSeconds(2);
        controller.Tick();
        await Until(() => Whoamis.Count == 4 && !controller.IsResuming(Url));

        // Another tick before expiry (+9m59s): already made, must not run a 5th time.
        now = expiresAt - TimeSpan.FromSeconds(1);
        controller.Tick();
        Assert.Equal(4, Whoamis.Count);

        // At/after expiry: stops.
        now = expiresAt.AddSeconds(1);
        controller.Tick();
        Assert.Equal(4, Whoamis.Count);
    }

    [Fact]
    public async Task StartUpNeverRunsRenewAfter69OrForDisabledServer()
    {
        fake.Set(new() { ["FAKE_RENEW"] = "unreachable", ["FAKE_REQUEST_ID"] = "rr_1" });
        var invocation = fake.Invocation();
        var controller = new RemoteRenewalController(() => invocation, () => now);
        await controller.CheckCapabilityAsync(new ReleaseVersion(0, 58, 0));

        // Manual AskOnPhone ends 69 before the first Evaluate (startup).
        controller.AskOnPhone(Expiring());
        await Until(() => !controller.IsRunning(Url));
        Assert.Single(Renews);

        var pending = PendingJson("rr_1", now.AddSeconds(-5), now.AddMinutes(10));
        // Startup Evaluate sees pending after 69: MUST NOT start a second renew --remote.
        controller.Evaluate([Expiring(State(pending: pending))], readStartedAt: now);
        Assert.Single(Renews);
    }

    [Fact]
    public async Task UserActionsStopRunningWhoamiFirstAndKeepSchedule()
    {
        // 1. Disable stops a hanging whoami first (kill + wait), then runs disable.
        // Because Disable fails 69, pending stays open so gate release immediately resumes whoami.
        fake.Set(new() { ["FAKE_WHOAMI_SLEEP"] = "600", ["FAKE_DISABLE_RC"] = "69" });
        var invocation = fake.Invocation();
        var controller = new RemoteRenewalController(() => invocation, () => now);
        await controller.CheckCapabilityAsync(new ReleaseVersion(0, 58, 0));

        var pending = PendingJson("rr_one", now.AddSeconds(-5), now.AddMinutes(10));
        var disabledPending = Expiring(State(enrolled: true, disabled: true, pending: pending));
        controller.Evaluate([disabledPending], readStartedAt: now);
        await Until(() => controller.IsResuming(Url) && Whoamis.Count == 1);

        var disableTask = controller.SetEnrolledAsync(Url, false);
        var finished = await Task.WhenAny(disableTask, Task.Delay(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        Assert.Same(disableTask, finished);
        await disableTask;
        Assert.Contains($"cli session remote-renewal disable --server {Url}", fake.Calls);
        await Until(() => controller.IsResuming(Url) && Whoamis.Count == 2);

        // 2. Enable also stops a hanging whoami first, then resumes on gate release.
        fake.Set(new() { ["FAKE_WHOAMI_SLEEP"] = "600", ["FAKE_ENABLE"] = "disabled" });
        var enableTask = controller.SetEnrolledAsync(Url, true);
        finished = await Task.WhenAny(enableTask, Task.Delay(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        Assert.Same(enableTask, finished);
        await enableTask;
        await Until(() => controller.IsResuming(Url) && Whoamis.Count == 3);

        // 3. Clean up now stops a hanging whoami first, then resumes on gate release.
        fake.Set(new() { ["FAKE_WHOAMI_SLEEP"] = "600" });
        var cleanupTask = controller.CleanUpAsync();
        finished = await Task.WhenAny(cleanupTask, Task.Delay(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        Assert.Same(cleanupTask, finished);
        await cleanupTask;
        Assert.Contains("cli session cleanup --json", fake.Calls);
        await Until(() => controller.IsResuming(Url) && Whoamis.Count == 4);

        // 4. External Renew/Logout (AcquireServerAsync) stops hanging whoami and skips while held without losing schedule.
        var leaseTask = controller.AcquireServerAsync(Url);
        finished = await Task.WhenAny(leaseTask, Task.Delay(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        Assert.Same(leaseTask, finished);
        var lease = await leaseTask;
        Assert.False(controller.IsResuming(Url));
        Assert.True(controller.Row(disabledPending, now).Working);
        controller.Tick();
        Assert.Equal(4, Whoamis.Count); // Skipped while held.
        fake.Set(new() { ["FAKE_WHOAMI_SLEEP"] = "0" });
        lease.Dispose();
        await Until(() => Whoamis.Count == 5 && !controller.IsResuming(Url));
        controller.StopAll();
    }

    [Fact]
    public async Task AskOnPhoneStopsRunningWhoamiBeforeStartingWait()
    {
        fake.Set(new() { ["FAKE_RENEW"] = "unreachable", ["FAKE_REQUEST_ID"] = "rr_ask" });
        var (controller, _) = await Controller();
        var pending = PendingJson("rr_ask", now.AddSeconds(-5), now.AddMinutes(10));
        var server = Expiring(State(pending: pending));
        controller.Evaluate([server], readStartedAt: now);
        await Until(() => !controller.IsRunning(Url));

        // Start a hanging whoami at +60s.
        fake.Set(new() { ["FAKE_WHOAMI_SLEEP"] = "600", ["FAKE_RENEW"] = "approve" });
        now = now.AddSeconds(60);
        controller.Tick();
        await Until(() => controller.IsResuming(Url) && Whoamis.Count == 1);

        // Ask on phone kills + waits for whoami, then starts session renew --remote --wait.
        controller.AskOnPhone(server);
        await Until(() => !controller.IsResuming(Url) && !controller.IsRunning(Url) && Renews.Count == 2);
        Assert.False(controller.IsResuming(Url));
        Assert.Equal(2, Renews.Count);
    }

    [Fact]
    public async Task DisableEnableAndCleanUpStopRunningWaitChildFirst()
    {
        // 1. Disable stops a hanging --wait child before running remote-renewal disable.
        fake.Set(new() { ["FAKE_RENEW"] = "hang" });
        var (controller, seen) = await Controller();
        controller.Evaluate([Expiring()], readStartedAt: now);
        await Until(() => controller.IsRunning(Url) && Renews.Count == 1);

        var disableTask = controller.SetEnrolledAsync(Url, false);
        var finished = await Task.WhenAny(disableTask, Task.Delay(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        Assert.Same(disableTask, finished);
        await disableTask;
        Assert.False(controller.IsRunning(Url));
        Assert.Empty(seen.Finished);
        Assert.Contains($"cli session remote-renewal disable --server {Url}", fake.Calls);

        // 2. Enable stops a hanging --wait child before running remote-renewal enable.
        fake.Set(new() { ["FAKE_RENEW"] = "hang", ["FAKE_ENABLE"] = "disabled" });
        controller.AskOnPhone(Expiring(State(lastOutcome: "denied")));
        await Until(() => controller.IsRunning(Url) && Renews.Count == 2);

        var enableTask = controller.SetEnrolledAsync(Url, true);
        finished = await Task.WhenAny(enableTask, Task.Delay(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        Assert.Same(enableTask, finished);
        await enableTask;
        Assert.False(controller.IsRunning(Url));
        Assert.Empty(seen.Finished);
        Assert.Contains($"cli session remote-renewal enable --server {Url} --no-wait --json", fake.Calls);

        // 3. CleanUpAsync stops a hanging --wait child before running session cleanup.
        fake.Set(new() { ["FAKE_RENEW"] = "hang" });
        controller.AskOnPhone(Expiring(State(lastOutcome: "denied")));
        await Until(() => controller.IsRunning(Url) && Renews.Count == 3);

        var cleanupTask = controller.CleanUpAsync();
        finished = await Task.WhenAny(cleanupTask, Task.Delay(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        Assert.Same(cleanupTask, finished);
        await cleanupTask;
        Assert.False(controller.IsRunning(Url));
        Assert.Empty(seen.Finished);
        Assert.Contains("cli session cleanup --json", fake.Calls);
    }

    [Fact]
    public async Task WaitEnding75With10SecondsLeftSchedulesWhoamiBeforeExpiry()
    {
        fake.Set(new() { ["FAKE_RENEW"] = "pending", ["FAKE_REQUEST_ID"] = "rr_10s" });
        var (controller, _) = await Controller();
        var expiresAt = now.AddSeconds(10);
        var pending = PendingJson("rr_10s", now.AddMinutes(-9), expiresAt);
        var server = Expiring(State(pending: pending));

        controller.Evaluate([server], readStartedAt: now);
        await Until(() => !controller.IsRunning(Url));
        Assert.Single(Renews);
        Assert.Empty(Whoamis);

        // Evaluate sees pending with 10s left -> scheduled at min(now+60s, expiresAt-5s) = now+5s.
        controller.Evaluate([server], readStartedAt: now);
        Assert.Empty(Whoamis);

        now = now.AddSeconds(4);
        controller.Tick();
        Assert.Empty(Whoamis);

        now = now.AddSeconds(1); // expiresAt - 5s: final pre-expiry whoami MUST run.
        controller.Tick();
        await Until(() => Whoamis.Count == 1 && !controller.IsResuming(Url));
        Assert.Single(Renews);

        // Already made before expiry: no second whoami.
        now = now.AddSeconds(3);
        controller.Tick();
        Assert.Single(Whoamis);
    }

    [Fact]
    public async Task FailedCancel69DoesNotPushFinalPreExpiryCheckPastExpiry()
    {
        fake.Set(new() { ["FAKE_RENEW"] = "unreachable", ["FAKE_REQUEST_ID"] = "rr_c69" });
        var (controller, _) = await Controller();
        var expiresAt = now.AddMinutes(10);
        var pending = PendingJson("rr_c69", now, expiresAt);
        var server = Expiring(State(pending: pending));

        controller.Evaluate([server], readStartedAt: now);
        await Until(() => !controller.IsRunning(Url));

        // 3 whoamis at +1m, +3m, +7m -> final pre-expiry scheduled at expiresAt - 5s (+9m55s).
        now = now.AddMinutes(1);
        controller.Tick();
        await Until(() => Whoamis.Count == 1 && !controller.IsResuming(Url));
        now = now.AddMinutes(2);
        controller.Tick();
        await Until(() => Whoamis.Count == 2 && !controller.IsResuming(Url));
        now = now.AddMinutes(4);
        controller.Tick();
        await Until(() => Whoamis.Count == 3 && !controller.IsResuming(Url));

        // At +9m30s (30s before expiry), Cancel fails with 69 (unreachable).
        // It must NOT push the scheduled final check 60s out past expiry.
        fake.Set(new() { ["FAKE_CANCEL"] = "unreachable", ["FAKE_REQUEST_ID"] = "rr_c69" });
        now = expiresAt - TimeSpan.FromSeconds(30);
        await controller.CancelAsync(Url);

        // At expiresAt - 5s, the final pre-expiry whoami still fires.
        now = expiresAt - RemoteRenewalController.PreExpiryLead;
        controller.Tick();
        await Until(() => Whoamis.Count == 4 && !controller.IsResuming(Url));
    }

    [Fact]
    public async Task ReplacementPendingRequestDoesNotInheritPreviousRequests69Explanation()
    {
        fake.Set(new() { ["FAKE_RENEW"] = "unreachable", ["FAKE_REQUEST_ID"] = "rr_a" });
        var (controller, _) = await Controller();
        var pendingA = PendingJson("rr_a", now.AddSeconds(-10), now.AddMinutes(10));
        controller.Evaluate([Expiring(State(pending: pendingA))], readStartedAt: now);
        await Until(() => !controller.IsRunning(Url));

        // Row for A shows A's 69 explanation and A's link.
        var rowA = controller.Row(Expiring(State(pending: pendingA)), now);
        Assert.False(rowA.Waiting);
        Assert.Equal("The server cannot be reached; the request is kept", rowA.OutcomeText);
        Assert.Equal($"{Url}/me/renewals/rr_a", rowA.WaitingUrl);

        // Another CLI cancels A and creates replacement request B (even with requestedAt <= now).
        var pendingB = PendingJson("rr_b", now.AddSeconds(-1), now.AddMinutes(10));
        var serverB = Expiring(State(pending: pendingB));
        var rowB = controller.Row(serverB, now);
        Assert.True(rowB.Waiting);
        Assert.Equal($"{Url}/me/renewals/rr_b", rowB.WaitingUrl);
        Assert.Null(rowB.OutcomeText);

        // Evaluate prunes A's 69 explanation (and B is eligible for its own resume after 60s).
        controller.Evaluate([serverB], readStartedAt: now);
        Assert.Null(controller.LastResult(serverB));
        Assert.True(controller.Row(serverB, now).Waiting);
        Assert.Null(controller.Row(serverB, now).OutcomeText);
    }

    [Fact]
    public async Task DelayedOfflineRefreshAfterVerifyDoesNotPruneNewProbe()
    {
        var oldStatus = FakeCli.Status(FakeCli.Server(Url, expiresIn: 1, expiring: true, credentialId: "crd_old"));
        var newServerJson = $"{{\"server\":\"{Url}\",\"name\":null,\"issuedAt\":\"2026-12-05T10:00:00.000Z\"," +
                            $"\"expiresAt\":\"2099-01-01T12:00:00.000Z\",\"credentialId\":\"crd_new\"," +
                            $"\"expired\":false,\"expiring\":false,\"probe\":{{\"state\":\"valid\",\"detail\":null}}}}";
        var probeStatus = FakeCli.Status(newServerJson);
        var newStatus = FakeCli.Status(FakeCli.Server(Url, expiresIn: 10, expiring: false, credentialId: "crd_new"));

        fake.SetStatus(oldStatus);
        fake.SetProbe(probeStatus);
        fake.Set(new() { ["FAKE_STATUS_SLEEP"] = "1" });
        var store = new SessionStore(new Preferences(cliPath: FakeCli.ScriptPath), fake.System(), clock: () => now);

        // Start a delayed offline refresh that snapshots crd_old.
        var delayedRefresh = store.RefreshAsync();
        await Until(() => fake.Calls.Contains("cli status --json"));

        // Verify runs while the offline refresh is in flight, installs & probes crd_new, and finishes first.
        now = now.AddMilliseconds(50);
        await store.VerifyAsync();
        Assert.Single(store.AllServers);
        Assert.Equal("crd_new", store.AllServers[0].CredentialId);
        Assert.Equal(ProbeState.Valid, store.ProbeFor(store.AllServers[0])?.State);

        // Now the delayed offline refresh finishes with crd_old: MUST be dropped so crd_new and its probe stay intact.
        await delayedRefresh;
        Assert.Equal("crd_new", store.AllServers[0].CredentialId);
        Assert.Equal(ProbeState.Valid, store.ProbeFor(store.AllServers[0])?.State);

        // A later refresh reads crd_new and keeps the Verify probe result.
        fake.SetStatus(newStatus);
        fake.Set(new());
        now = now.AddSeconds(2);
        await store.RefreshAsync();
        Assert.Equal("crd_new", store.AllServers[0].CredentialId);
        Assert.Equal(ProbeState.Valid, store.ProbeFor(store.AllServers[0])?.State);
    }

    // Review round 2 exact-sequence tests

    [Fact]
    public async Task Round2_1_AskOnPhoneHandingOffFromWhoamiWhileDisableClickedCompletesWithoutHang()
    {
        fake.Set(new() { ["FAKE_RENEW"] = "unreachable", ["FAKE_REQUEST_ID"] = "rr_ho" });
        var (controller, _) = await Controller();
        var pending = PendingJson("rr_ho", now.AddSeconds(-5), now.AddMinutes(10));
        var server = Expiring(State(pending: pending));
        controller.Evaluate([server], readStartedAt: now);
        await Until(() => !controller.IsRunning(Url));

        // Start a hanging whoami at +60s.
        fake.Set(new() { ["FAKE_WHOAMI_SLEEP"] = "600", ["FAKE_RENEW"] = "hang", ["FAKE_DISABLE_RC"] = "0" });
        now = now.AddSeconds(60);
        controller.Tick();
        await Until(() => controller.IsResuming(Url) && Whoamis.Count == 1);

        // Ask on phone begins handing off from whoami while Disable is clicked immediately.
        controller.AskOnPhone(server);
        var disableTask = controller.SetEnrolledAsync(Url, false);
        var finished = await Task.WhenAny(disableTask, Task.Delay(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        Assert.Same(disableTask, finished);
        await disableTask;
        Assert.False(controller.IsResuming(Url));
        Assert.False(controller.IsRunning(Url));
        Assert.Contains($"cli session remote-renewal disable --server {Url}", fake.Calls);
    }

    [Fact]
    public async Task Round2_2_WaitEnding75With10SecondsLeftAndTickAtExpiryMinus6sStillRunsFinalWhoamiBeforeExpiry()
    {
        // Uses the real wall-clock clock and real one-shot pre-expiry timer so we prove
        // the dedicated timer fires inside [expiresAt - 5s, expiresAt) without a tick landing there.
        fake.Set(new() { ["FAKE_RENEW"] = "pending", ["FAKE_REQUEST_ID"] = "rr_timer" });
        var invocation = fake.Invocation();
        var controller = new RemoteRenewalController(() => invocation);
        await controller.CheckCapabilityAsync(new ReleaseVersion(0, 58, 0));

        var expiresAt = DateTimeOffset.UtcNow.AddSeconds(7);
        var pending = PendingJson("rr_timer", DateTimeOffset.UtcNow.AddMinutes(-9), expiresAt);
        var server = Expiring(State(pending: pending));

        controller.Evaluate([server], readStartedAt: DateTimeOffset.UtcNow);
        await Until(() => !controller.IsRunning(Url));
        Assert.Single(Renews);
        Assert.Empty(Whoamis);

        // Status read sees pending with ~7s left and arms the dedicated one-shot timer for expiresAt - 5s.
        controller.Evaluate([server], readStartedAt: DateTimeOffset.UtcNow);

        // Simulate a tray tick at expiry - 6s (too early for the 5s window); do NOT tick again.
        controller.Tick();
        Assert.Empty(Whoamis);

        // Dedicated one-shot timer fires at expiresAt - 5s (~2s later), strictly before expiresAt.
        await Until(() => Whoamis.Count == 1 && !controller.IsResuming(Url));
        Assert.True(DateTimeOffset.UtcNow < expiresAt);
        Assert.Single(Renews);
        controller.StopAll();
    }

    [Fact]
    public async Task Round2_3_DisableKillsActiveWaitThenReturns69NextReadResumesViaWhoami()
    {
        fake.Set(new() { ["FAKE_RENEW"] = "hang", ["FAKE_DISABLE_RC"] = "69" });
        var (controller, seen) = await Controller();
        var pending = PendingJson("rr_dk", now.AddSeconds(-5), now.AddMinutes(10));
        var server = Expiring(State(pending: pending));

        // Startup --wait is running and active.
        controller.Evaluate([server], readStartedAt: now);
        await Until(() => controller.IsRunning(Url) && Renews.Count == 1);

        // Disable kills the active --wait (no 69/75 RenewalResult recorded), then Disable itself fails 69.
        await controller.SetEnrolledAsync(Url, false);
        Assert.False(controller.IsRunning(Url));
        Assert.Empty(seen.Finished);
        Assert.Null(controller.LastResult(server));

        // Next status read still has pending (and disabled:false because Disable failed).
        // Level-triggered whoami eligibility does NOT require a prior 69/75 result.
        controller.Evaluate([server], readStartedAt: now.AddSeconds(1));
        now = now.AddSeconds(61);
        controller.Tick();
        await Until(() => Whoamis.Count == 1 && !controller.IsResuming(Url));
        Assert.Single(Renews);
    }

    [Fact]
    public async Task Round2_4_SlowDisablePreventsCancelUntilDisableFinished()
    {
        fake.Set(new() { ["FAKE_DISABLE_SLEEP"] = "1", ["FAKE_DISABLE_RC"] = "0", ["FAKE_CANCEL"] = "cancelled" });
        var (controller, _) = await Controller();
        var pending = PendingJson("rr_ser", now.AddSeconds(-5), now.AddMinutes(10));
        var server = Expiring(State(pending: pending));
        // Skip startup wait with an initial healthy read, then show pending.
        controller.Evaluate([Servers(FakeCli.Server(Url, expiresIn: 10))[0]], readStartedAt: now);
        controller.Evaluate([server], readStartedAt: now.AddSeconds(1));

        // Start slow Disable; verify Working disables Cancel/Toggle/AskOnPhone.
        var disableTask = controller.SetEnrolledAsync(Url, false);
        await Until(() => fake.Events.Contains($"start session remote-renewal disable --server {Url}"));
        var row = controller.Row(server, now.AddSeconds(1));
        Assert.True(row.Working);
        Assert.False(row.CanCancel);
        Assert.False(row.ToggleEnabled);
        Assert.False(row.AskOnPhoneEnabled);

        // Even if CancelAsync is invoked directly while Disable holds the server, it queues on the semaphore.
        var cancelTask = controller.CancelAsync(Url);
        await Task.Delay(200, TestContext.Current.CancellationToken);
        Assert.DoesNotContain($"start session renew --remote --cancel --server {Url} --json", fake.Events);

        await Task.WhenAll(disableTask, cancelTask);
        var events = fake.Events.ToList();
        var disableEnd = events.IndexOf($"end session remote-renewal disable --server {Url}");
        var cancelStart = events.IndexOf($"start session renew --remote --cancel --server {Url} --json");
        Assert.True(disableEnd >= 0 && cancelStart > disableEnd,
                    $"Expected disable to end before cancel started; events: {string.Join(" | ", events)}");
    }

    [Fact]
    public async Task Round2_5_VerifyCompletingAfterNewerOfflinePollStillShowsProbeResult()
    {
        var liveStatus = FakeCli.Status(FakeCli.Server(Url, expiresIn: 10, expiring: false, credentialId: "crd_x"));
        var probeServerJson = $"{{\"server\":\"{Url}\",\"name\":null,\"issuedAt\":\"2026-12-05T10:00:00.000Z\"," +
                              $"\"expiresAt\":\"2099-01-01T12:00:00.000Z\",\"credentialId\":\"crd_x\"," +
                              $"\"expired\":false,\"expiring\":false,\"probe\":{{\"state\":\"valid\",\"detail\":null}}}}";
        var probeStatus = FakeCli.Status(probeServerJson);

        fake.SetStatus(liveStatus);
        fake.SetProbe(probeStatus);
        fake.Set(new() { ["FAKE_PROBE_SLEEP"] = "1" });
        var store = new SessionStore(new Preferences(cliPath: FakeCli.ScriptPath), fake.System(), clock: () => now);

        // Start a slow Verify (seq 1).
        var verifyTask = store.VerifyAsync();
        await Until(() => fake.Calls.Contains("cli status --probe --json"));

        // While Verify is in flight, a newer offline poll (seq 2) runs and finishes first.
        now = now.AddMilliseconds(50);
        await store.RefreshAsync();
        Assert.Single(store.AllServers);
        Assert.Null(store.ProbeFor(store.AllServers[0]));

        // Verify completes AFTER the newer offline poll: its probe result MUST still be shown.
        now = now.AddSeconds(1);
        await verifyTask;
        Assert.Equal("crd_x", store.AllServers[0].CredentialId);
        Assert.Equal(ProbeState.Valid, store.ProbeFor(store.AllServers[0])?.State);

        // And if the credential later changes to crd_other, the old probe does not match and is dropped.
        fake.SetStatus(FakeCli.Status(FakeCli.Server(Url, expiresIn: 10, expiring: false, credentialId: "crd_other")));
        now = now.AddSeconds(2);
        await store.RefreshAsync();
        Assert.Null(store.ProbeFor(store.AllServers[0]));
    }

    // Review round 3 blocker reproduction tests

    [Fact]
    public async Task Round3_1_BrowserToOtherDeviceHandoffKeepsLeaseThroughLogout()
    {
        // Browser sign-in acquires the server lease, hands off ownership to Other device for the same server,
        // and Logout while the device code (login --wait) is pending MUST wait until login --wait ends.
        fake.Set(new() { ["FAKE_LOGIN_GATE"] = "login.gate", ["FAKE_WAIT_GATE"] = "wait.gate" });
        var invocation = fake.Invocation();
        var renewal = new RemoteRenewalController(() => invocation, () => now);
        await renewal.CheckCapabilityAsync(new ReleaseVersion(0, 58, 0));
        var signIn = new SignInController(() => invocation, server => renewal.AcquireServerAsync(server));
        var store = new SessionStore(new Preferences(cliPath: FakeCli.ScriptPath), fake.System(), clock: () => now);

        try
        {
            // 1. Start browser renewal for Url.
            signIn.SignIn(Url);
            await Until(() => fake.Events.Contains($"start login --server {Url}"));
            Assert.True(renewal.IsWorking(Url));

            // 2. Click Other device for the same server: lease ownership transfers to device sign-in.
            var deviceTask = signIn.SignInFromAnotherDeviceAsync(Url);
            await Until(() => fake.Events.Any(e => e.StartsWith($"start login --server {Url} --wait", StringComparison.Ordinal)));
            Assert.True(renewal.IsWorking(Url));
            Assert.False(deviceTask.IsCompleted);

            // 3. Logout while device code is pending: MUST NOT acquire the server lease or run alongside login --wait.
            var logoutLeaseTask = renewal.AcquireServerAsync(Url);
            Assert.False(logoutLeaseTask.IsCompleted,
                         $"Server lease was released during browser-to-device handoff; events: {string.Join(" | ", fake.Events)}");
            var logoutTask = RunLogoutAsync(logoutLeaseTask);
            Assert.False(logoutTask.IsCompleted);
            Assert.DoesNotContain($"start logout --server {Url}", fake.Events);

            // Release login --wait so device sign-in ends and releases the transferred lease to Logout.
            fake.ReleaseGate("wait.gate");
            await Task.WhenAll(deviceTask, logoutTask).WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);

            var events = fake.Events.ToList();
            var waitEnd = events.FindIndex(e => e.StartsWith($"end login --server {Url} --wait", StringComparison.Ordinal));
            var logoutStart = events.IndexOf($"start logout --server {Url}");
            Assert.True(waitEnd >= 0 && logoutStart > waitEnd,
                        $"Expected login --wait to end before logout started; events: {string.Join(" | ", events)}");
            Assert.False(renewal.IsWorking(Url));
        }
        finally
        {
            fake.ReleaseGate("login.gate");
            fake.ReleaseGate("wait.gate");
            signIn.Cancel();
        }

        async Task RunLogoutAsync(Task<IDisposable> leaseTask)
        {
            using (await leaseTask)
            {
                await store.LogoutAsync(Url);
            }
        }
    }

    [Fact]
    public async Task Round3_2_VerifyInFlightWithApprovedRenewalSerializesBeforeDisable()
    {
        // Verify (status --probe) acquires all server gates so Disable cannot race it.
        var pending = PendingJson("rr_v", now.AddSeconds(-5), now.AddMinutes(10));
        var oldStatus = FakeCli.Status(FakeCli.Server(Url, expiresIn: 1, expiring: true, credentialId: "crd_old",
                                                      remoteRenewal: State(pending: pending)));
        var approvedProbe = FakeCli.Status(
            $"{{\"server\":\"{Url}\",\"name\":null,\"issuedAt\":\"2026-12-05T10:00:00.000Z\"," +
            $"\"expiresAt\":\"2099-01-01T12:00:00.000Z\",\"credentialId\":\"crd_new\"," +
            $"\"expired\":false,\"expiring\":false,\"probe\":{{\"state\":\"valid\",\"detail\":null}}}}");
        fake.SetStatus(oldStatus);
        fake.SetProbe(approvedProbe);
        fake.Set(new() { ["FAKE_PROBE_SLEEP"] = "1", ["FAKE_DISABLE_RC"] = "0" });

        var invocation = fake.Invocation();
        var renewal = new RemoteRenewalController(() => invocation, () => now);
        await renewal.CheckCapabilityAsync(new ReleaseVersion(0, 58, 0));
        var store = new SessionStore(new Preferences(cliPath: FakeCli.ScriptPath), fake.System(), clock: () => now,
                                     acquireAllServers: servers => renewal.AcquireAllServersAsync(servers));
        store.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SessionStore.AllServers))
                renewal.Evaluate(store.Servers, store.LastReadStarted);
        };
        await store.RefreshAsync();

        // Start Verify (status --probe, takes 1s) while an approved pending renewal exists.
        var verifyTask = store.VerifyAsync();
        await Until(() => fake.Events.Contains("start status --probe --json"));
        Assert.True(renewal.IsWorking(Url));

        // Click Disable while Verify is in flight: Disable MUST NOT run until probe finished.
        var disableTask = renewal.SetEnrolledAsync(Url, false);
        await Task.WhenAll(verifyTask, disableTask);

        var events = fake.Events.ToList();
        var probeEnd = events.IndexOf("end status --probe --json");
        var disableStart = events.IndexOf($"start session remote-renewal disable --server {Url}");
        Assert.True(probeEnd >= 0 && disableStart > probeEnd,
                    $"Expected status --probe to end before disable started; events: {string.Join(" | ", events)}");
        Assert.Equal("crd_new", store.AllServers[0].CredentialId);
        Assert.False(renewal.IsWorking(Url));
    }

    [Fact]
    public async Task Round3_3_FailedDisableAtMinus3sDuringOfflinePollStillRunsFinalWhoamiBeforeExpiry()
    {
        // Reproduces Blocker 3 at fd154c14:
        // wait returns 75 with 10s left; Disable starts at -6s and returns 69 at -3s while an offline poll is running.
        // The one-shot at -5s fired while Disable held the gate; gate release MUST re-evaluate and run whoami before expiry.
        var current = now;
        Action? armedPreExpiry = null;
        var invocation = fake.Invocation();
        var renewal = new RemoteRenewalController(
            () => invocation,
            () => current,
            (_, cb) =>
            {
                Volatile.Write(ref armedPreExpiry, cb);
                return new ActionDisposable(() => { });
            });
        await renewal.CheckCapabilityAsync(new ReleaseVersion(0, 58, 0));
        var store = new SessionStore(new Preferences(cliPath: FakeCli.ScriptPath), fake.System(), clock: () => current);
        var postWaitRefreshStarted = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        renewal.NeedsRefresh += () =>
        {
            var task = store.RefreshAsync();
            postWaitRefreshStarted.TrySetResult(task);
        };
        store.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SessionStore.AllServers))
                renewal.Evaluate(store.Servers, store.LastReadStarted);
        };

        var expiresAt = current.AddSeconds(10);
        var pending = PendingJson("rr_last", current.AddMinutes(-9), expiresAt);
        var statusWithPending = FakeCli.Status(FakeCli.Server(Url, expiresIn: 1, expiring: true, credentialId: "crd_x",
                                                              remoteRenewal: State(pending: pending)));
        fake.SetStatus(statusWithPending);
        fake.Set(new() { ["FAKE_RENEW"] = "pending", ["FAKE_REQUEST_ID"] = "rr_last" });

        try
        {
            // 1. Initial read triggers startup --wait which returns 75 with 10s left;
            // await both the initial refresh and the post-wait refresh so SessionStore is idle before Step 2.
            await store.RefreshAsync();
            var postWaitRefresh = await postWaitRefreshStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            await postWaitRefresh;
            Assert.False(renewal.IsRunning(Url));
            Assert.Equal(2, fake.Events.Count(e => e == "end status --json"));
            Assert.NotNull(Volatile.Read(ref armedPreExpiry));
            Assert.Single(Renews);
            Assert.Empty(Whoamis);

            // 2. Start a gated offline poll so it stays in flight past Disable and whoami.
            fake.Set(new()
            {
                ["FAKE_STATUS_GATE"] = "status.gate",
                ["FAKE_DISABLE_GATE"] = "disable.gate",
                ["FAKE_DISABLE_RC"] = "69",
            });
            var slowPoll = store.RefreshAsync();
            Assert.False(slowPoll.IsCompleted);
            await Until(() => fake.Events.Count(e => e == "start status --json") >= 3);

            // 3. At -6s (T+4s), Disable starts and holds the server gate.
            current = expiresAt.AddSeconds(-6);
            var disableTask = renewal.SetEnrolledAsync(Url, false);
            await Until(() => fake.Events.Contains($"start session remote-renewal disable --server {Url}"));

            // 4. At -5s (T+5s), the one-shot pre-expiry timer fires while Disable holds the gate.
            current = expiresAt.AddSeconds(-5);
            Volatile.Read(ref armedPreExpiry)!();
            Assert.Empty(Whoamis);
            Assert.False(renewal.IsResuming(Url));

            // 5. At -3s (T+7s), Disable fails with 69 and releases the gate while the slow offline poll is STILL running.
            current = expiresAt.AddSeconds(-3);
            fake.ReleaseGate("disable.gate");
            await disableTask;
            Assert.False(slowPoll.IsCompleted);

            // whoami MUST launch immediately on gate release before expiry (without waiting for the slow offline poll).
            await Until(() => Whoamis.Count == 1 && !renewal.IsResuming(Url));
            Assert.False(slowPoll.IsCompleted);

            fake.ReleaseGate("status.gate");
            await slowPoll.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);

            var events = fake.Events.ToList();
            var whoamiEnd = events.IndexOf($"end whoami --server {Url} --json");
            var slowPollEnd = events.Select((e, i) => (e, i))
                                    .Where(x => x.e == "end status --json")
                                    .Skip(2)
                                    .Select(x => x.i)
                                    .FirstOrDefault(-1);
            Assert.True(whoamiEnd >= 0 && slowPollEnd > whoamiEnd,
                        $"Expected whoami to finish before slow offline poll ended; events={string.Join(" | ", events)}");
            Assert.True(current < expiresAt);
            Assert.Single(Renews);
        }
        finally
        {
            fake.ReleaseGate("disable.gate");
            fake.ReleaseGate("status.gate");
        }
    }

    private sealed class ActionDisposable(Action onDispose) : IDisposable
    {
        public void Dispose() => onDispose();
    }
}
