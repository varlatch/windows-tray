namespace VarlatchKit;

/// <summary>What became of a link.</summary>
public enum OpenOutcome
{
    /// <summary>Opened by the CLI in the chosen browser or the system's.</summary>
    Opened,
    /// <summary>Opened by the CLI in the system's browser, because the chosen one could not be used.</summary>
    Fallback,
    /// <summary>Nothing opened it.</summary>
    Failed,
    /// <summary>Opened with the app's own opener, without the CLI: a CLI without <c>browser</c>, or one that gave no answer.</summary>
    SystemOpener,
    /// <summary>Not an http: or https: link.</summary>
    Refused,
}

/// <summary>
/// Opens links in the browser profile chosen in the CLI, and changes that
/// choice (Varlatch ADR-0073). With a CLI that has no <c>browser</c> command
/// (an older release, or none installed yet), the choice is hidden and links
/// open with the app's own opener, as before.
/// </summary>
/// <remarks>
/// A link goes to <c>varlatch browser open --url-stdin</c> on its standard
/// input, never as an argument: a sign-in link holds its callback's nonce.
/// The app keeps it in memory only, and never logs it.
///
/// Made and used on the UI thread, like <see cref="SessionStore"/>.
/// </remarks>
public sealed class BrowserController : ObservableObject
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    private readonly Func<CliInvocation?> cli;
    private readonly string? hiddenPath;
    private bool capable;
    private BrowserState state = BrowserState.Empty;
    private HiddenProfiles hidden;
    private bool storing;

    /// <summary>Whether <c>browser</c> is there, per CLI path and version: asked once each.</summary>
    private readonly Dictionary<string, bool> capabilities = [];
    /// <summary>A question already asked and not answered yet, per key.</summary>
    private readonly Dictionary<string, Task<bool?>> asking = [];
    private string? capabilityKey;
    private IReadOnlyList<string> listedServers = [];
    private bool reading;
    private bool readQueued;

    /// <param name="stateDirectory">Where the hidden profiles are kept; null keeps them in memory only.</param>
    /// <param name="systemOpener">The app's own opener, for a CLI without <c>browser</c>.</param>
    public BrowserController(Func<CliInvocation?> cli, Action<string> systemOpener, string? stateDirectory = null)
    {
        this.cli = cli;
        SystemOpener = systemOpener;
        hiddenPath = stateDirectory is null ? null : Path.Combine(stateDirectory, "hidden-profiles.json");
        hidden = hiddenPath is null ? new HiddenProfiles() : HiddenProfiles.Load(hiddenPath);
    }

    /// <summary>The app's own opener: a CLI without <c>browser</c>, or one that gave no answer.</summary>
    public Action<string> SystemOpener { get; set; }

    /// <summary>A message to show, such as a fallback or a refused change, and whether it is an error. Never holds a link.</summary>
    public event Action<string, bool>? Notice;

    /// <summary>The CLI has <c>browser open --url-stdin</c>.</summary>
    public bool Capable { get => capable; private set => Set(ref capable, value); }

    public BrowserState State { get => state; private set => Set(ref state, value); }

    public HiddenProfiles Hidden { get => hidden; private set => Set(ref hidden, value); }

    /// <summary>A <c>browser set</c> or <c>unset</c> under way.</summary>
    public bool Storing { get => storing; private set => Set(ref storing, value); }

    // Whether the CLI has `browser`

    /// <summary>
    /// Asks the CLI whether it has <c>browser open --url-stdin</c>, once per
    /// CLI path and version (<c>varlatch help browser</c>, whose help says so
    /// even where the command itself is refused). Without a version (no CLI,
    /// or one that did not answer), the choice is hidden.
    /// </summary>
    public async Task CheckCapabilityAsync(ReleaseVersion? version)
    {
        if (version is not { } v || cli() is not { } invocation)
        {
            capabilityKey = null;
            SetCapable(false);
            return;
        }
        var key = invocation.Command.Path + "\n" + v;
        capabilityKey = key;
        if (capabilities.TryGetValue(key, out var known))
        {
            SetCapable(known);
            return;
        }
        if (!asking.TryGetValue(key, out var task))
        {
            asking[key] = task = Ask(invocation);
        }
        var answer = await task;
        asking.Remove(key);
        if (answer is { } a) capabilities[key] = a;
        if (capabilityKey != key) return;
        SetCapable(answer ?? false);

        static async Task<bool?> Ask(CliInvocation invocation)
        {
            var result = await invocation.RunAsync(["help", "browser"], Timeout);
            // A timeout or a failed start is not an answer: asked again next time.
            if (result.LaunchError is not null || result.TimedOut) return null;
            return HelpHasBrowserOpen(result.Stdout + "\n" + result.Stderr);
        }
    }

    public static bool HelpHasBrowserOpen(string help) =>
        help.Split(['\r', '\n']).Any(l => l.Contains("varlatch browser open", StringComparison.Ordinal)
                                          && l.Contains("--url-stdin", StringComparison.Ordinal));

    private void SetCapable(bool value)
    {
        Capable = value;
        if (!value) State = BrowserState.Empty;
    }

    // Reading the choices

    /// <summary>
    /// Reads the installations, the default choice and each listed server's
    /// choice again. Never two at once: one asked for while another runs
    /// happens right after it.
    /// </summary>
    public async Task RefreshAsync(IReadOnlyList<string> servers)
    {
        listedServers = servers;
        if (!Capable) return;
        if (reading)
        {
            readQueued = true;
            return;
        }
        reading = true;
        try
        {
            do
            {
                readQueued = false;
                await Read();
            } while (readQueued);
        }
        finally
        {
            reading = false;
        }
    }

    private async Task Read()
    {
        if (!Capable || cli() is not { } invocation) return;
        var servers = listedServers;
        var list = invocation.RunAsync(["browser", "list", "--json"], Timeout);
        var shownDefault = invocation.RunAsync(["browser", "show", "--default", "--json"], Timeout);
        var shown = servers.Distinct().Select(async server =>
        {
            var r = await invocation.RunAsync(["browser", "show", "--server", server, "--json"], Timeout);
            return (server, choice: r.Succeeded ? BrowserChoice.Parse(r.Stdout) : null);
        }).ToList();
        var listed = await list;
        var def = await shownDefault;
        var choices = new Dictionary<string, BrowserChoice>();
        foreach (var (server, choice) in await Task.WhenAll(shown))
            if (choice is not null) choices[server] = choice;

        IReadOnlyList<BrowserInstallation> installations = [];
        // Only a list that succeeded may drop hidden pairs.
        if (listed.Succeeded && BrowserList.Parse(listed.Stdout) is { } parsed)
        {
            installations = parsed;
            SetHidden(Hidden.Prune(parsed));
        }
        var next = new BrowserState(installations, def.Succeeded ? BrowserChoice.Parse(def.Stdout) : null, choices);
        if (Capable) State = next;
    }

    // Changing the choice

    /// <summary>Stores a pick from the picker with <c>browser set</c> or <c>unset</c>.</summary>
    public async Task ChooseAsync(BrowserPick pick, BrowserTarget target)
    {
        if (BrowserStoring.Arguments(pick, target, State.Own(target)) is { } args) await Store(args);
    }

    /// <summary>The app-window switch.</summary>
    public async Task SetAppAsync(bool on, BrowserTarget target)
    {
        if (BrowserStoring.AppArguments(on, target, State.Own(target)) is { } args) await Store(args);
    }

    private async Task Store(IReadOnlyList<string> args)
    {
        if (!Capable || cli() is not { } invocation)
        {
            Notice?.Invoke("Choosing a browser needs a newer Varlatch CLI.", true);
            return;
        }
        Storing = true;
        var result = await invocation.RunAsync(args, Timeout);
        Storing = false;
        if (!result.Succeeded)
        {
            var detail = result.LastErrorLines();
            Notice?.Invoke("Could not change the browser: " + (detail.Length == 0 ? "the CLI refused." : detail), true);
        }
        await RefreshAsync(listedServers);
    }

    // Hidden profiles

    public void Hide(ProfilePair pair) => SetHidden(Hidden.Hide(pair));

    public void Unhide(ProfilePair pair) => SetHidden(Hidden.Unhide(pair));

    private void SetHidden(HiddenProfiles next)
    {
        if (next == Hidden) return;
        Hidden = next;
        if (hiddenPath is not null) next.Save(hiddenPath);
    }

    // Opening links

    /// <summary>An absolute http: or https: link with nothing that would end its line on standard input.</summary>
    public static bool IsWebLink(string link) =>
        !link.Any(char.IsControl)
        && Uri.TryCreate(link, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);

    /// <summary>
    /// Opens an http: or https: link in the target's choice. The link goes to
    /// the CLI on its standard input. A CLI without <c>browser</c>, or one
    /// that gives no answer, gets the app's own opener, as before.
    /// </summary>
    public async Task<OpenOutcome> OpenAsync(string link, OpenTarget target)
    {
        if (!IsWebLink(link)) return OpenOutcome.Refused;
        if (!Capable || cli() is not { } invocation)
        {
            SystemOpener(link);
            return OpenOutcome.SystemOpener;
        }
        var result = await invocation.RunAsync(["browser", "open", .. target.Selector, "--url-stdin", "--json"], Timeout,
                                               input: link + "\n");
        switch (BrowserOpenResult.Parse(result.Stdout))
        {
            case { Opened: BrowserOpenResult.Outcome.Chosen or BrowserOpenResult.Outcome.System }:
                return OpenOutcome.Opened;
            case { Opened: BrowserOpenResult.Outcome.Fallback } r:
                var fix = target is OpenTarget.Default ? "the picture at the top" : "the server's picture";
                Notice?.Invoke($"Opened in the default browser instead: {BrowserOpenResult.Describe(r.Reason)}. " +
                               $"Choose again from {fix} in the Varlatch panel.", false);
                return OpenOutcome.Fallback;
            case { Opened: BrowserOpenResult.Outcome.None }:
                Notice?.Invoke("The link could not be opened: the default browser did not start.", true);
                return OpenOutcome.Failed;
            default:
                // No answer (a link the CLI does not open, say): as before.
                SystemOpener(link);
                return OpenOutcome.SystemOpener;
        }
    }
}
