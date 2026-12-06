using System.Diagnostics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using VarlatchKit;
using Windows.ApplicationModel.DataTransfer;

namespace Varlatch;

/// <summary>
/// Ties the session store to the rest of the app: settings, notifications,
/// launch at login, the tray icon, and the panel.
/// </summary>
internal sealed class AppController
{
    public static AppController Shared { get; } = new();

    private DispatcherQueue dispatcher = null!;
    private DispatcherQueueTimer? releaseTimer;
    private DispatcherQueueTimer? resumeTimer;
    private FileSystemWatcher? settingsWatcher;
    private bool quitting;

    public SettingsFile Settings { get; } = new(Path.Combine(AppPaths.StateDirectory, "settings.json"));
    public SessionStore Store { get; private set; } = null!;
    public SignInController SignIn { get; private set; } = null!;
    /// <summary>Which browser profile opens links (ADR-0073).</summary>
    public BrowserController Browser { get; private set; } = null!;
    /// <summary>Renewing a session from another device, such as a phone (ADR-0074).</summary>
    public RemoteRenewalController Renewal { get; private set; } = null!;
    public ReleaseChecker Releases { get; } = new(Path.Combine(AppPaths.StateDirectory, "update.json"));
    public Notifier Notifier { get; } = new();
    public TrayIcon Tray { get; private set; } = null!;
    public PanelWindow Panel { get; private set; } = null!;
    public LaunchAtLogin LoginItem { get; } = new(new CurrentUserRegistry(), Environment.ProcessPath!);
    private SettingsWindow? settingsWindow;
    private readonly List<string> pendingMigrationResults = [];
    private ReleaseVersion? confirmedNativeRelease;
    private bool nativeTargetChecked;
    private IDisposable? signInLease;
    private string? signInLeaseServer;
    private int signInGeneration;

    /// <summary>Servers with a logout running.</summary>
    public HashSet<string> LoggingOut { get; } = [];

    /// <summary>After anything the panel shows changed.</summary>
    public event Action? Changed;

    public bool IsInstalled => LaunchAtLogin.IsInstalled(
        Environment.ProcessPath!,
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));

    public void Launch(AppActivationArguments activation)
    {
        dispatcher = DispatcherQueue.GetForCurrentThread();
        var firstLaunch = !Settings.Flag("hasLaunched");
        Settings.SetFlag("hasLaunched", true);
        var preferences = Settings.Preferences;
        // Written out once, so the file shows every setting there is.
        Settings.Save(preferences);

        Store = new SessionStore(preferences, SystemContext.Current(), AppPaths.StateDirectory);
        SignIn = new SignInController(() => Store.ResolveCli());
        Browser = new BrowserController(() => Store.ResolveCli(), OpenWithWindows, AppPaths.StateDirectory);
        Renewal = new RemoteRenewalController(() => Store.ResolveCli());
        Panel = new PanelWindow(this);
        Tray = new TrayIcon();
        Tray.Clicked += () => TogglePanel();
        Tray.MenuRequested += ShowTrayMenu;
        Tray.SessionEnding += Quit;

        Notifier.Install(this);
        Store.ExpiryEvents += events =>
        {
            if (Store.Preferences.NotifyExpiry) Notifier.Post(events, DeviceSignIn);
        };
        Store.Changed += Announce;
        Store.PropertyChanged += (_, e) =>
        {
            // A server that is fine again, or gone, takes its expiry
            // notification with it.
            if (e.PropertyName == nameof(SessionStore.AllServers)) Notifier.WithdrawResolved(Store.AllServers);
        };
        SignIn.Changed += Announce;
        SignIn.Outcome += outcome =>
        {
            if (outcome is SignInOutcome.SignedIn) Store.Remember([outcome.Server]);
            Notifier.Post(outcome, DeviceSignIn);
        };
        SignIn.Finished += () =>
        {
            ReleaseSignInLease();
            _ = Store.RefreshAsync();
        };
        // The CLI prints the sign-in page's address; the app opens it, in
        // the browser chosen for the server being signed in to.
        SignIn.LinkFound += (server, link) => OpenLink(link, new OpenTarget.Server(server));
        Browser.Changed += Announce;
        Browser.Notice += (message, error) => Notifier.PostBrowser(message, error);
        // Remote renewal reads nothing on its own: each status read says
        // what to run (ADR-0074 Decision 9).
        Renewal.Changed += Announce;
        Renewal.Finished += (result, automatic) => Post(() => Notifier.PostRenewal(result, automatic));
        Renewal.NeedsRefresh += () => Post(() => _ = Store.RefreshAsync());
        // The request page shows up in `status --json` once the CLI has sent the request.
        Renewal.Started += server => Post(() =>
        {
            After(TimeSpan.FromSeconds(2), () => _ = Store.RefreshAsync());
            After(TimeSpan.FromSeconds(6), () => _ = Store.RefreshAsync());
        });
        Store.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SessionStore.CliVersion)) _ = Renewal.CheckCapabilityAsync(Store.CliVersion);
            else if (e.PropertyName == nameof(SessionStore.AllServers)) Renewal.Evaluate(Store.Servers, Store.LastReadStarted);
        };
        IReadOnlyList<string> browserServers = [];
        Store.PropertyChanged += (_, e) =>
        {
            // A new CLI may have `browser`, or lose it (asked once per
            // version); a server signed in to, or gone, has its own choice.
            if (e.PropertyName == nameof(SessionStore.CliVersion))
            {
                RefreshBrowser();
            }
            else if (e.PropertyName == nameof(SessionStore.AllServers))
            {
                var servers = Store.Servers.Select(s => s.Server).ToList();
                if (servers.SequenceEqual(browserServers)) return;
                browserServers = servers;
                RefreshBrowser();
            }
        };

        Releases.NewRelease += version => Notifier.PostRelease(version, Store.CliVersion, UpdateWay);
        Releases.Changed += Announce;
        ReleaseVersion? lastVersion = null;
        Store.PropertyChanged += (_, e) =>
        {
            // A newly installed CLI can make the cached release old news.
            if (e.PropertyName != nameof(SessionStore.CliVersion) || Store.CliVersion == lastVersion) return;
            var first = lastVersion is null;
            lastVersion = Store.CliVersion;
            if (!first) CheckReleases(ReleaseRules.BackgroundMaxAge);
        };

        UpdateTray();
        Store.Start();
        if (IsInstalled) LoginItem.Set(preferences.LaunchAtLogin);

        // Hourly; the rules decide whether that is a request.
        releaseTimer = dispatcher.CreateTimer();
        releaseTimer.Interval = TimeSpan.FromHours(1);
        releaseTimer.Tick += (_, _) => CheckReleases(ReleaseRules.BackgroundMaxAge);
        releaseTimer.Start();
        After(TimeSpan.FromSeconds(3), () => CheckReleases(ReleaseRules.BackgroundMaxAge));

        // Level-triggered tick for bounded `whoami` resume checks while a
        // remote renewal request stays pending.
        resumeTimer = dispatcher.CreateTimer();
        resumeTimer.Interval = TimeSpan.FromSeconds(15);
        resumeTimer.Tick += (_, _) => Renewal.Tick();
        resumeTimer.Start();

        WatchSettings();
        DebugHooks.Install(this);

        var command = Commands.FromActivation(activation);
        if (command is Command.Launch launch)
        {
            // Started at login: stay in the notification area. Started by
            // hand (from Start, or the first time): show where the app lives.
            if (!launch.AtLogin || firstLaunch) After(TimeSpan.FromSeconds(firstLaunch ? 1.5 : 0.5), () => ShowPanel());
        }
        else
        {
            After(TimeSpan.FromSeconds(0.5), () => Handle(command));
        }
    }

    /// <summary>Another launch of the app, handed over by Windows: run it here.</summary>
    public void Activated(AppActivationArguments activation) => Post(() => Handle(Commands.FromActivation(activation)));

    public void Handle(Command command)
    {
        switch (command)
        {
            case Command.Launch:
                // Opening the app again opens the panel, or Settings while the
                // icon is hidden.
                if (Tray.IsShown) ShowPanel();
                else OpenSettings();
                break;
            case Command.Open:
                ShowPanel();
                break;
            case Command.OpenSettings:
                OpenSettings();
                break;
            case Command.Refresh:
                _ = RefreshAll();
                break;
            case Command.SignInTo s:
                if (ServerAddress.Normalize(s.Server) is { } server)
                {
                    Store.Remember([server]);
                    SignInTo(server);
                    ShowPanel();
                }
                break;
            case Command.Quit:
                Quit();
                break;
            case Command.Unregister:
                LoginItem.Set(false);
                Notifier.Uninstall();
                Quit();
                break;
            case Command.Debug d:
                DebugHooks.Run(d.Name);
                break;
        }
    }

    public void Post(Action action)
    {
        if (dispatcher.HasThreadAccess) action();
        else dispatcher.TryEnqueue(() => action());
    }

    public void After(TimeSpan delay, Action action)
    {
        var timer = dispatcher.CreateTimer();
        timer.Interval = delay;
        timer.IsRepeating = false;
        timer.Tick += (_, _) => action();
        timer.Start();
    }

    private bool announceQueued;

    /// <summary>
    /// Brings the tray icon and the panel up to date, once per turn of the UI
    /// thread however many changes arrived in it: a read of the sessions
    /// changes several things at once.
    /// </summary>
    private void Announce()
    {
        if (announceQueued) return;
        announceQueued = true;
        dispatcher.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            announceQueued = false;
            UpdateTray();
            Changed?.Invoke();
        });
    }

    // Settings

    /// <summary>settings.json changed: from the Settings window, or by hand.</summary>
    public void PreferencesChanged()
    {
        var next = Settings.Preferences;
        var old = Store.Preferences;
        if (next == old) return;
        Store.Update(next);
        if (next.LaunchAtLogin != old.LaunchAtLogin && IsInstalled) LoginItem.Set(next.LaunchAtLogin);
        if (next.CheckUpdates && !old.CheckUpdates) CheckReleases(ReleaseRules.BackgroundMaxAge);
        Announce();
    }

    public void Save(Preferences preferences)
    {
        Settings.Save(preferences);
        PreferencesChanged();
    }

    private void WatchSettings()
    {
        try
        {
            Directory.CreateDirectory(AppPaths.StateDirectory);
            settingsWatcher = new FileSystemWatcher(AppPaths.StateDirectory, "settings.json")
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
                EnableRaisingEvents = true,
            };
            settingsWatcher.Changed += (_, _) => Post(PreferencesChanged);
            settingsWatcher.Renamed += (_, _) => Post(PreferencesChanged);
            settingsWatcher.Created += (_, _) => Post(PreferencesChanged);
        }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException)
        {
            Log.Write("cannot watch settings: " + e.Message);
        }
    }

    public void OpenSettings()
    {
        Panel.Hide();
        if (settingsWindow is null)
        {
            settingsWindow = new SettingsWindow(this);
            settingsWindow.Closed += (_, _) => settingsWindow = null;
        }
        settingsWindow.Present();
    }

    // The tray icon and the panel

    public bool TrayShown => Store.Preferences.ShowWhenLoggedOut || Store.Overall() != OverallState.SignedOut;

    private void UpdateTray()
    {
        if (Tray is null) return;
        Tray.SetShown(TrayShown);
        Tray.Update(Store.Overall(), ToolTip(DateTimeOffset.Now));
    }

    public void TogglePanel()
    {
        if (Panel.IsOpen || Panel.JustClosed) Panel.Hide();
        else ShowPanel();
    }

    public void ShowPanel()
    {
        Panel.ShowAt(Tray.Bounds);
        PanelOpened();
    }

    private void ShowTrayMenu(int x, int y)
    {
        Panel.Hide();
        var canVerify = Store.CliState is CliState.Ready && Store.Servers.Count > 0 && !Store.Verifying;
        var items = new List<(string, bool)?>
        {
            ("Open Varlatch", true),
            ("Verify sessions", canVerify),
            null,
            ("Settings", true),
            null,
            ("Quit Varlatch", true),
        };
        switch (Tray.ShowMenu(x, y, items, defaultIndex: 0))
        {
            case 0: ShowPanel(); break;
            case 1: Verify(); break;
            case 3: OpenSettings(); break;
            case 5: Quit(); break;
        }
    }

    /// <summary>The tooltip on the tray icon.</summary>
    public string ToolTip(DateTimeOffset now)
    {
        switch (Store.Overall(now))
        {
            case OverallState.Loading: return "Varlatch";
            case OverallState.CliMissing: return "Varlatch: the varlatch CLI was not found";
            case OverallState.Unsupported: return "Varlatch: this varlatch CLI is too old";
            case OverallState.Unavailable:
                return Store.CliState is CliState.NodeMissing
                    ? "Varlatch: Node.js 22 or newer is needed"
                    : "Varlatch: the varlatch CLI did not answer";
            case OverallState.SignedOut: return "Varlatch: not logged in";
            default:
                var lines = Store.Servers.Select(server =>
                {
                    var host = Sessions.Host(server.Server);
                    if (server.Health(now) == SessionHealth.Expired) return $"{host}: expired";
                    if (server.ExpiresAt is not { } expiresAt) return $"{host}: no expiry recorded";
                    return $"{host}: " + Sessions.Remaining(expiresAt, now);
                });
                return string.Join("\n", lines.Prepend("Varlatch"));
        }
    }

    /// <summary>The panel opened: read the CLI version and the sessions again, and maybe check for a release.</summary>
    public void PanelOpened()
    {
        _ = Opened();

        async Task Opened()
        {
            ApplyPendingMigrations();
            await RefreshAll();
            await RefreshBrowserAsync();
            CheckReleases(ReleaseRules.PanelMaxAge);
            if (Store.CliState is CliState.NodeMissing) _ = CheckNativeTargetOnceAsync();
        }
    }

    public async Task RefreshAll()
    {
        ApplyPendingMigrations();
        await Store.RefreshVersionAsync();
        await Store.RefreshAsync();
    }

    // Actions

    private void ReleaseSignInLease()
    {
        var lease = signInLease;
        signInLease = null;
        signInLeaseServer = null;
        lease?.Dispose();
    }

    /// <summary>Signs in to <paramref name="server"/> in the browser (renewing is the same). While a sign-in waits, opens its link again.</summary>
    public void SignInTo(string server)
    {
        // Clicking Renew/Log in again while a browser sign-in is already waiting for the same server re-opens its link.
        if (SignIn.State is SignInState.Browser { Server: var s, Link: { } existingLink } && s == server)
        {
            OpenLink(existingLink, new OpenTarget.Server(s));
            return;
        }
        var generation = ++signInGeneration;
        _ = Run();

        async Task Run()
        {
            if (signInLeaseServer != server)
            {
                SignIn.Cancel(quietly: true);
                ReleaseSignInLease();
                var lease = await Renewal.AcquireServerAsync(server);
                Post(() =>
                {
                    if (quitting || generation != signInGeneration)
                    {
                        lease.Dispose();
                        return;
                    }
                    signInLease = lease;
                    signInLeaseServer = server;
                    StartSignIn(server);
                });
                return;
            }
            Post(() =>
            {
                if (!quitting && generation == signInGeneration) StartSignIn(server);
            });
        }
    }

    private void StartSignIn(string server)
    {
        // The link again, in the browser chosen for the server that sign-in is for.
        var link = SignIn.SignIn(server, Store.Preferences.TtlArguments);
        if (SignIn.IsIdle) ReleaseSignInLease();
        else if (link is not null && SignIn.State is SignInState.Browser pending)
            OpenLink(link, new OpenTarget.Server(pending.Server));
    }

    /// <summary>
    /// The pending browser sign-in's link again: in its server's choice, or
    /// with <paramref name="system"/>, in the system's default browser once.
    /// </summary>
    public void OpenSignInLink(bool system = false)
    {
        if (SignIn.State is not SignInState.Browser { Link: { } link } pending) return;
        OpenLink(link, system ? OpenTarget.SystemDefault : new OpenTarget.Server(pending.Server));
    }

    /// <summary>Device sign-in (<c>login --start</c> / <c>--wait</c>) arrived in CLI 0.14.0.</summary>
    public bool DeviceSignIn => Store.CliVersion is { } v && v >= ReleaseVersion.DeviceSignIn;

    /// <summary>
    /// Signs in to <paramref name="server"/> from another device: an address and
    /// a code to approve on any device, such as a phone. Takes over a browser
    /// sign-in still waiting.
    /// </summary>
    public void SignInFromAnotherDevice(string server)
    {
        if (!DeviceSignIn) return;
        var generation = ++signInGeneration;
        _ = Run();

        async Task Run()
        {
            if (signInLeaseServer != server)
            {
                SignIn.Cancel(quietly: true);
                ReleaseSignInLease();
                var lease = await Renewal.AcquireServerAsync(server);
                if (quitting || generation != signInGeneration)
                {
                    lease.Dispose();
                    return;
                }
                signInLease = lease;
                signInLeaseServer = server;
            }
            try
            {
                await SignIn.SignInFromAnotherDeviceAsync(server, Store.Preferences.TtlArguments);
            }
            finally
            {
                if (SignIn.IsIdle) ReleaseSignInLease();
            }
        }
    }

    public void CancelSignIn()
    {
        signInGeneration++;
        SignIn.Cancel();
        ReleaseSignInLease();
    }

    public void Logout(string server)
    {
        if (!LoggingOut.Add(server)) return;
        Announce();
        _ = Run();

        async Task Run()
        {
            bool succeeded;
            string message;
            using (await Renewal.AcquireServerAsync(server))
            {
                (succeeded, message) = await Store.LogoutAsync(server);
            }
            LoggingOut.Remove(server);
            Announce();
            Notifier.PostLogout(server, message, succeeded);
        }
    }

    public void Verify() => _ = Store.VerifyAsync();

    // Remote renewal (ADR-0074)

    /// <summary><b>Ask on phone</b>: a remote renewal request of the person's own.</summary>
    public void AskOnPhone(string server)
    {
        if (Store.Servers.FirstOrDefault(s => s.Server == server) is { } status) Renewal.AskOnPhone(status);
    }

    public void CancelRenewal(string server) => _ = Renewal.CancelAsync(server);

    /// <summary>The Remote renewal switch: <c>remote-renewal enable</c> or <c>disable</c>.</summary>
    public void SetRemoteRenewal(string server, bool on) => _ = Renewal.SetEnrolledAsync(server, on);

    public void StopEnrolling(string server) => Renewal.StopEnrolling(server);

    /// <summary><b>Clean up now</b>: <c>session cleanup</c>.</summary>
    public void CleanUpRenewals() => _ = Renewal.CleanUpAsync();

    /// <summary>A request or confirmation page, in the browser chosen for the server (ADR-0073), or as links open without it.</summary>
    public void OpenRenewalPage(string server, string page) => OpenLink(page, new OpenTarget.Server(server));

    /// <summary>The server's dashboard is the server's own address, opened in the server's choice.</summary>
    public void OpenDashboard(string? server = null)
    {
        if ((server ?? Store.KnownServer) is { } address) OpenLink(address, new OpenTarget.Server(address));
    }

    /// <summary>
    /// A dashboard, sign-in or release-notes link, through <c>varlatch browser
    /// open</c> (the link on its standard input), or the app's own opener
    /// with a CLI without <c>browser</c>.
    /// </summary>
    public void OpenLink(string link, OpenTarget target) => _ = Browser.OpenAsync(link, target);

    /// <summary>A release's notes, in the default choice.</summary>
    public void OpenReleaseNotes(ReleaseVersion version) => OpenLink(ReleaseChecker.ReleaseUrl(version), OpenTarget.DefaultChoice);

    /// <summary>Any other web page (not a server's, not release notes): the default browser, as before.</summary>
    public void OpenExternal(string address)
    {
        if (BrowserController.IsWebLink(address)) OpenWithWindows(address);
    }

    /// <summary>The app's own opener for http(s) links: the default browser.</summary>
    private static void OpenWithWindows(string address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || (uri.Scheme != "https" && uri.Scheme != "http")) return;
        OpenUri(uri.AbsoluteUri);
    }

    /// <summary>Opens a URI with whatever Windows has for it: a browser, or Settings for <c>ms-settings:</c>.</summary>
    /// <remarks>
    /// A failure is logged without the URI, which can be a sign-in link with
    /// its callback's nonce, and without the exception's message, which
    /// repeats it.
    /// </remarks>
    public static void OpenUri(string uri)
    {
        try
        {
            Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            var scheme = uri.IndexOf(':') is var colon and > 0 and < 16 ? uri[..colon] : "a";
            var code = e is System.ComponentModel.Win32Exception w ? $" (error {w.NativeErrorCode})" : "";
            Log.Write($"cannot open {scheme} link: {e.GetType().Name}{code}");
        }
    }

    /// <summary>Whether the CLI has <c>browser</c> (asked once per version), then the choices again.</summary>
    public void RefreshBrowser() => _ = RefreshBrowserAsync();

    private async Task RefreshBrowserAsync()
    {
        await Browser.CheckCapabilityAsync(Store.CliVersion);
        await Browser.RefreshAsync(Store.Servers.Select(s => s.Server).ToList());
    }

    public void Copy(string text)
    {
        var package = new DataPackage();
        package.SetText(text);
        Clipboard.SetContent(package);
        // Kept after the app quits.
        Clipboard.Flush();
    }

    public void Quit()
    {
        if (quitting) return;
        quitting = true;
        // A sign-in the app started must not outlive it, nor a wait for a
        // remote renewal (its request stays with the CLI).
        SignIn?.Cancel(quietly: true);
        ReleaseSignInLease();
        Renewal?.StopAll();
        Store?.Stop();
        releaseTimer?.Stop();
        resumeTimer?.Stop();
        settingsWatcher?.Dispose();
        Panel?.Close();
        settingsWindow?.Close();
        Tray?.Dispose();
        ToastActivator.Stop();
        Application.Current.Exit();
    }

    // The CLI and its updates

    public CliInstallKind? CliInstall => Store.CliCommand is { } command ? VarlatchKit.CliInstall.Kind(command) : null;

    /// <summary>The script that installs the CLI, shipped next to the app.</summary>
    public static string InstallScript => Path.Combine(AppContext.BaseDirectory, "Scripts", "install-cli.ps1");

    /// <summary>Installs the release CLI in Terminal: it asks for the server, checks the download, and asks before installing.</summary>
    public void InstallCli()
    {
        Terminal.Run("Installing the Varlatch CLI",
                     [Terminal.PowerShell, "-NoLogo", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", InstallScript,
                      "-App", Environment.ProcessPath!]);
    }

    /// <summary>winget, when Windows has it (the App Installer).</summary>
    public static string? Winget
    {
        get
        {
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                                    "Microsoft", "WindowsApps", "winget.exe");
            return File.Exists(path) ? path : null;
        }
    }

    public const string NodePackage = "OpenJS.NodeJS.LTS";

    /// <summary>Installs Node.js LTS with winget, in Terminal.</summary>
    public void InstallNode()
    {
        if (Winget is not { } winget)
        {
            OpenExternal("https://nodejs.org/en/download");
            return;
        }
        Terminal.Run("Installing Node.js with winget",
                     [winget, "install", "--id", NodePackage, "--exact", "--source", "winget",
                      "--accept-source-agreements", "--accept-package-agreements"]);
        // Picked up once it is there: winget changes the PATH in the registry.
        After(TimeSpan.FromSeconds(30), () => _ = RefreshAll());
    }

    /// <summary>Checks for a newer CLI release, with "check for new CLI releases" on.</summary>
    public void CheckReleases(TimeSpan maxAge, bool force = false)
    {
        if (!Store.Preferences.CheckUpdates) return;
        _ = Releases.CheckAsync(Store.CliVersion, maxAge, force);
    }

    /// <summary>A newer CLI release, with release checks on.</summary>
    public ReleaseVersion? AvailableRelease => Store.Preferences.CheckUpdates ? Releases.Available(Store.CliVersion) : null;

    /// <summary>
    /// One-shot check from the panel when Node.js is missing or too old:
    /// resolves the latest release and confirms its SHA256SUMS lists the
    /// native Windows asset for this PC's architecture before offering Update the CLI.
    /// </summary>
    public async Task CheckNativeTargetOnceAsync()
    {
        if (nativeTargetChecked) return;
        nativeTargetChecked = true;
        var candidate = ReleaseVersion.Parse(Releases.Cache.Latest);
        if (candidate is null || candidate < ReleaseVersion.NativeCli)
        {
            var tag = await ReleaseChecker.LatestTagAsync();
            candidate = ReleaseVersion.Parse(tag);
        }
        if (candidate is not { } version || version < ReleaseVersion.NativeCli) return;
        var hasAsset = await CliUpdate.CheckNativeAssetAsync(version, System.Runtime.InteropServices.RuntimeInformation.OSArchitecture);
        if (hasAsset)
        {
            confirmedNativeRelease = version;
            Announce();
        }
    }

    /// <summary>A native release (&gt;= 0.50.0) confirmed in SHA256SUMS for this architecture and eligible for <paramref name="node"/>.</summary>
    public ReleaseVersion? NativeUpdateTargetWithoutNode(CliState.NodeMissing node) =>
        CliUpdate.NativeTargetWithoutNode(node.Path, node.Script, Store.CliVersion, confirmedNativeRelease, confirmedNativeRelease is not null);

    public CliUpdateWay UpdateWay => CliUpdate.Way(CliInstall, Store.CliCommand, Store.CliVersion);

    /// <summary>Whether the app can update the CLI in Terminal.</summary>
    public bool UpdatesInTerminal => UpdateWay is CliUpdateWay.SelfUpdate or CliUpdateWay.Installer;

    /// <summary>
    /// Updates the CLI in Terminal with its own self-update, or the install
    /// script, which show what they checked and ask before replacing
    /// anything. A CLI in a folder this user cannot write to updates from an
    /// administrator PowerShell.
    /// </summary>
    public void UpdateCli(ReleaseVersion version)
    {
        if (!UpdatesInTerminal || Store.CliCommand is not { } command)
        {
            OpenReleaseNotes(version);
            return;
        }
        IReadOnlyList<string> run;
        if (UpdateWay == CliUpdateWay.Installer)
        {
            var resultFile = NewMigrationResultFile();
            run = CliUpdate.Installer(Terminal.PowerShell, InstallScript, command.CodePath, version, command.Executable, resultFile);
        }
        else
        {
            run = [command.Executable, .. command.Prefix, "self-update", version.ToString()];
        }
        RunUpdate(run, command.CodePath);
    }

    /// <summary>
    /// Updates an eligible <c>varlatch.cjs</c> that has no Node.js to run it
    /// to a confirmed native release, in Terminal.
    /// </summary>
    public void UpdateCliWithoutNode(CliState.NodeMissing node, ReleaseVersion target)
    {
        if (NativeUpdateTargetWithoutNode(node) is null) return;
        var resultFile = NewMigrationResultFile();
        RunUpdate(CliUpdate.Installer(Terminal.PowerShell, InstallScript, node.Script, target, node: null, resultFile: resultFile), node.Script);
    }

    private string NewMigrationResultFile()
    {
        Directory.CreateDirectory(AppPaths.StateDirectory);
        var path = Path.Combine(AppPaths.StateDirectory, $"migration-{Guid.NewGuid():N}.json");
        pendingMigrationResults.Add(path);
        return path;
    }

    private void ApplyPendingMigrations()
    {
        if (pendingMigrationResults.Count == 0) return;
        var merged = false;
        for (var i = pendingMigrationResults.Count - 1; i >= 0; i--)
        {
            if (CliUpdate.TryMergeMigrationResult(pendingMigrationResults[i], Settings))
            {
                pendingMigrationResults.RemoveAt(i);
                merged = true;
            }
        }
        if (merged) PreferencesChanged();
    }

    private void RunUpdate(IReadOnlyList<string> command, string path)
    {
        Terminal.Run("Updating the Varlatch CLI", command, elevated: !VarlatchKit.CliInstall.DirectoryWritable(path));
        After(TimeSpan.FromSeconds(10), () => _ = RefreshAll());
        After(TimeSpan.FromSeconds(25), () => _ = RefreshAll());
    }
}
