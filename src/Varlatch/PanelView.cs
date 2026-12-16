using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using VarlatchKit;
using Windows.System;
using static Varlatch.Ui;

namespace Varlatch;

/// <summary>
/// The panel above the tray icon: one row per session with a live countdown
/// and its actions, or what stands in the way. The only network requests
/// are the ones these buttons start.
/// </summary>
internal sealed class PanelView
{
    public const double Width = 360;

    private readonly AppController app;

    private readonly Button verify;
    private readonly Button dashboard;
    private readonly StackPanel body = new() { Padding = new Thickness(0, 6, 0, 6) };
    private readonly TextBlock version = Caption("");
    private readonly TextBlock versionUpdate = Text("", "VarlatchExpiringText");
    private readonly TextBlock verifyError = new() { Style = Style("VarlatchErrorText"), Margin = new Thickness(16, 2, 16, 4), IsTextSelectionEnabled = true };
    private readonly Dictionary<string, SessionRow> rows = [];
    private readonly Dictionary<string, UIElement> loggedOutRows = [];
    private (bool Idle, bool Device) loggedOutActions;
    private readonly Dictionary<string, UIElement> messages = [];
    private readonly PendingSignInCard pending;
    private readonly ConnectForm connect;
    private readonly Border trayHint;
    private Button? addServer;
    private bool connecting;
    /// <summary>The default choice's avatar, in the header (ADR-0073).</summary>
    private readonly BrowserChoiceButton defaultAvatar;
    private readonly BrowserPicker picker;
    /// <summary>The browser picker shown: under a server's row, or the default's under the header.</summary>
    private BrowserTarget? pickerTarget;

    public Grid Root { get; }

    public PanelView(AppController app)
    {
        this.app = app;
        pending = new PendingSignInCard(app);
        connect = new ConnectForm(app, () =>
        {
            connecting = false;
            Render();
        });
        trayHint = TrayHint();
        defaultAvatar = new BrowserChoiceButton(() => TogglePicker(BrowserTarget.DefaultChoice));
        picker = new BrowserPicker(app, () =>
        {
            pickerTarget = null;
            Render();
        });

        Root = new Grid { Width = Width };
        Root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        Root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // Header: the mark, the name, and with sessions, Verify and Dashboard.
        var header = new Grid { Padding = new Thickness(16, 12, 12, 12), ColumnSpacing = 8 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var mark = new BitmapIcon
        {
            UriSource = new Uri("ms-appx:///Assets/TrayMark.png"),
            ShowAsMonochrome = true,
            Style = Style("VarlatchSecondaryIcon"),
            Width = 18,
            Height = 16,
            VerticalAlignment = VerticalAlignment.Center,
        };
        header.Children.Add(mark);
        var name = Title("Varlatch");
        name.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(name, 1);
        header.Children.Add(name);
        verify = Button("Verify", app.Verify, tip: "Check each stored credential with its server");
        dashboard = Button("Dashboard", () => app.OpenDashboard());
        // The default choice: release notes, and servers without a choice of their own.
        var headerButtons = Buttons(true, defaultAvatar.Root, verify, dashboard);
        Grid.SetColumn(headerButtons, 2);
        header.Children.Add(headerButtons);
        Root.Children.Add(header);

        var top = Divider();
        Grid.SetRow(top, 1);
        Root.Children.Add(top);

        var scroll = new ScrollViewer
        {
            Content = body,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        Grid.SetRow(scroll, 2);
        Root.Children.Add(scroll);

        var bottom = Divider();
        Grid.SetRow(bottom, 3);
        Root.Children.Add(bottom);

        // Footer: the app and CLI versions (and a newer CLI), Settings, and Quit.
        var footer = new Grid { Padding = new Thickness(16, 6, 8, 6) };
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var versions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        version.TextWrapping = TextWrapping.NoWrap;
        versionUpdate.TextWrapping = TextWrapping.NoWrap;
        versions.Children.Add(version);
        versions.Children.Add(versionUpdate);
        footer.Children.Add(versions);
        var footerButtons = Buttons(true,
            IconButton(Glyphs.Settings, "Settings", app.OpenSettings),
            IconButton(Glyphs.Power, "Quit Varlatch", app.Quit));
        footerButtons.Spacing = 2;
        Grid.SetColumn(footerButtons, 1);
        footer.Children.Add(footerButtons);
        Grid.SetRow(footer, 4);
        Root.Children.Add(footer);

    }

    /// <summary>Puts the focus in the address form, when it shows.</summary>
    public bool FocusForm() => connect.Root.Parent is not null && connect.Focus();

    /// <summary>The panel closed: the address form goes with it.</summary>
    public void Closed()
    {
        connecting = false;
        pickerTarget = null;
    }

    /// <summary>Opens the picker for <paramref name="target"/>, or closes it when it is the one open.</summary>
    private void TogglePicker(BrowserTarget target)
    {
        if (pickerTarget == target)
        {
            pickerTarget = null;
        }
        else
        {
            pickerTarget = target;
            picker.Open(target);
        }
        Render();
    }

    public void Render()
    {
        var store = app.Store;
        var signIn = app.SignIn;
        var now = DateTimeOffset.Now;

        var withSessions = store.CliState is CliState.Ready && store.Servers.Count > 0;
        verify.Visibility = dashboard.Visibility = withSessions ? Visibility.Visible : Visibility.Collapsed;
        verify.IsEnabled = !store.Verifying;
        verify.Content = store.Verifying ? VerifyingContent() : "Verify";
        ToolTipService.SetToolTip(dashboard, $"Open {(store.KnownServer is { } known ? Sessions.Host(known) : "the server")} in your browser");
        var browser = app.Browser;
        if (!browser.Capable
            || (pickerTarget is BrowserTarget.Server open && store.CliState is CliState.Ready && !store.Servers.Any(s => s.Server == open.Url)))
        {
            pickerTarget = null;
        }
        defaultAvatar.Root.Visibility = browser.Capable ? Visibility.Visible : Visibility.Collapsed;
        if (browser.Capable) defaultAvatar.Update(browser.State, BrowserTarget.DefaultChoice, pickerTarget is BrowserTarget.Default);

        var children = new List<UIElement>();
        if (pickerTarget is BrowserTarget.Default)
        {
            picker.Render();
            children.Add(picker.Root);
        }
        if (store.VerifyError is { } error)
        {
            verifyError.Text = error;
            children.Add(verifyError);
        }
        if (ShowTrayHint) children.Add(trayHint);
        if (!signIn.IsIdle)
        {
            pending.Update(signIn.State, now);
            children.Add(pending.Root);
        }
        children.AddRange(Content(now));
        if (app.AvailableRelease is { } release)
        {
            children.Add(Cached($"release-divider", () => Divider(16, 4)));
            children.Add(Cached($"release:{release}:{app.UpdateWay}", () => UpdateView(release)));
        }
        SetChildren(body, children);

        if (store.CliVersion is { } cli)
        {
            version.Text = $"App {SettingsWindow.ShortVersion} · CLI {cli}";
            versionUpdate.Text = app.AvailableRelease is { } newer ? $" · {newer} available" : "";
        }
        else
        {
            version.Text = $"App {SettingsWindow.ShortVersion}" + (store.NodeVersion is null ? "" : $" · Node.js {store.NodeVersion}");
            versionUpdate.Text = "";
        }
    }

    private object? verifyingContent;

    private object VerifyingContent()
    {
        if (verifyingContent is not null) return verifyingContent;
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        content.Children.Add(Spinner(12));
        content.Children.Add(new TextBlock { Text = "Verifying" });
        return verifyingContent = content;
    }

    private UIElement Cached(string key, Func<UIElement> make)
    {
        if (!messages.TryGetValue(key, out var element)) messages[key] = element = make();
        return element;
    }

    private IEnumerable<UIElement> Content(DateTimeOffset now)
    {
        var store = app.Store;
        switch (store.CliState)
        {
            case CliState.Unknown:
                yield return Cached("loading", () => Loading());
                yield break;
            case CliState.Missing missing:
                yield return Cached("missing:" + string.Join("|", missing.Searched), () => InstallCliView(missing.Searched));
                yield break;
            case CliState.PathUnusable unusable:
                yield return Cached("unusable:" + unusable.Path, () => Message(Glyphs.Terminal, "The CLI set in Settings cannot run",
                    Abbreviated(unusable.Path), error: true, Button("Settings", app.OpenSettings)));
                yield break;
            case CliState.NodeMissing node:
                var nativeTarget = app.NativeUpdateTargetWithoutNode(node);
                yield return Cached($"node:{node.Path}:{node.Script}:{node.Found}:{nativeTarget}", () => NodeView(node, nativeTarget));
                yield break;
            case CliState.Unsupported:
                yield return Cached("unsupported", () => Message(Glyphs.Warning, "This varlatch CLI is too old",
                    "It has no status command. Update the CLI to use it here.", error: true));
                yield break;
            case CliState.Unavailable unavailable:
                yield return Cached("unavailable:" + unavailable.Detail, () => Message(Glyphs.Warning, "The varlatch CLI did not answer",
                    unavailable.Detail, error: true));
                yield break;
        }

        // Ready.
        var servers = store.Servers;
        foreach (var server in servers)
        {
            if (!rows.TryGetValue(server.Server, out var row))
                rows[server.Server] = row = new SessionRow(app, url => TogglePicker(new BrowserTarget.Server(url)));
            var target = new BrowserTarget.Server(server.Server);
            row.Update(server, store.ProbeFor(server), now, pickerOpen: pickerTarget == target);
            yield return row.Root;
            if (pickerTarget == target)
            {
                picker.Render();
                yield return picker.Root;
            }
        }
        foreach (var gone in rows.Keys.Except(servers.Select(s => s.Server)).ToList()) rows.Remove(gone);

        var loggedOut = store.LoggedOutServers;
        var actions = (app.SignIn.IsIdle, app.DeviceSignIn);
        if (loggedOutActions != actions)
        {
            loggedOutRows.Clear();
            loggedOutActions = actions;
        }
        foreach (var gone in loggedOutRows.Keys.Except(loggedOut).ToList()) loggedOutRows.Remove(gone);
        foreach (var address in loggedOut)
        {
            if (!loggedOutRows.TryGetValue(address, out var row))
                loggedOutRows[address] = row = LoggedOutRow(address);
            yield return row;
        }

        var hasRows = servers.Count > 0 || loggedOut.Count > 0;
        if (app.SignIn.IsIdle && (connecting || !hasRows))
        {
            connect.Update(cancellable: hasRows, another: hasRows);
            yield return connect.Root;
        }
        else if (hasRows && app.SignIn.IsIdle)
        {
            addServer ??= AddServerButton();
            yield return addServer;
        }
    }

    private Button AddServerButton()
    {
        var button = LinkButton(Glyphs.Add, "Add server", () =>
        {
            connecting = true;
            Render();
        }, tip: "Sign in to another Varlatch server");
        button.HorizontalAlignment = HorizontalAlignment.Right;
        button.Margin = new Thickness(0, 0, 10, 0);
        return button;
    }

    private UIElement LoggedOutRow(string address)
    {
        var row = new StackPanel { Spacing = 4, Margin = new Thickness(16, 6, 16, 6) };
        var label = Caption($"{Sessions.Host(address)} · Logged out");
        ToolTipService.SetToolTip(label, address);
        row.Children.Add(label);
        if (!app.SignIn.IsIdle) return row;

        var buttons = Buttons(false);
        var menu = new MenuFlyout();
        void Add(string text, Action action)
        {
            buttons.Children.Add(Button(text, action));
            var item = new MenuFlyoutItem { Text = text };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }

        Add("Log in", () => app.SignInTo(address));
        if (app.DeviceSignIn) Add("Other device", () => app.SignInFromAnotherDevice(address));
        Add("Forget", () => app.Store.Forget(address));
        row.Children.Add(buttons);
        row.ContextFlyout = menu;
        return row;
    }

    private static UIElement Loading()
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Margin = new Thickness(16, 10, 16, 10) };
        row.Children.Add(Spinner());
        row.Children.Add(Text("Reading sessions…"));
        return row;
    }

    /// <summary>A short explanation in place of the sessions, with room for buttons.</summary>
    public static Grid Message(string glyph, string title, string? detail, bool error, params UIElement[] actions)
    {
        var grid = new Grid { Padding = new Thickness(16, 8, 16, 8), ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(20) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var icon = Glyph(glyph, 16, error ? "VarlatchErrorGlyph" : "VarlatchSecondaryGlyph");
        icon.VerticalAlignment = VerticalAlignment.Top;
        icon.Margin = new Thickness(0, 2, 0, 0);
        grid.Children.Add(icon);
        var stack = new StackPanel { Spacing = 4 };
        var heading = Text(title);
        heading.FontWeight = SemiBold;
        stack.Children.Add(heading);
        if (detail is not null) stack.Children.Add(Caption(detail, error, select: true));
        if (actions.Length > 0)
        {
            var row = Buttons(false, actions);
            row.Margin = new Thickness(0, 4, 0, 0);
            stack.Children.Add(row);
        }
        Grid.SetColumn(stack, 1);
        grid.Children.Add(stack);
        return grid;
    }

    /// <summary>No CLI where the app looks: what it is for, and installing it.</summary>
    private UIElement InstallCliView(IReadOnlyList<string> searched)
    {
        var view = Message(Glyphs.Terminal, "The varlatch CLI is not installed",
            "Varlatch for Windows shows and renews the sessions of the varlatch CLI. Install it in Terminal: it asks for " +
            "your server's address to install the CLI version your server runs, and checks the download before installing it.",
            false,
            Button("Install in Terminal", app.InstallCli, accent: true),
            Button("Learn more", () => app.OpenExternal("https://github.com/varlatch/varlatch/blob/main/docs/getting-started.md")));
        var stack = (StackPanel)view.Children[1];
        var looked = Caption("Looked for it in " + List(searched.Select(Abbreviated).ToList())
                             + ". Installed somewhere else? Set its path in Settings.");
        looked.Margin = new Thickness(0, 4, 0, 0);
        stack.Children.Add(looked);
        return view;
    }

    private UIElement NodeView(CliState.NodeMissing node, ReleaseVersion? nativeTarget)
    {
        var title = node.Found is { } found ? $"Node.js {found} is too old" : "Node.js is not installed";
        var wingetText = AppController.Winget is null ? "." : $", which winget installs as {AppController.NodePackage}.";
        var install = AppController.Winget is null
            ? Button("Get Node.js", app.InstallNode, accent: true)
            : Button("Install in Terminal", app.InstallNode, accent: true);
        if (nativeTarget is { } target)
        {
            var detail = $"This varlatch CLI runs on Node.js 22 or newer{wingetText} Varlatch {target} does not need Node.js.";
            return Message(Glyphs.Code, title, detail, false, install, Button("Update the CLI", () => app.UpdateCliWithoutNode(node, target)));
        }
        return Message(Glyphs.Code, title, $"The varlatch CLI runs on Node.js 22 or newer{wingetText}", false, install);
    }

    /// <summary>A newer CLI release (with release checks on): how to update this CLI.</summary>
    private UIElement UpdateView(ReleaseVersion release)
    {
        var detail = app.UpdateWay switch
        {
            CliUpdateWay.SelfUpdate => "Update: run varlatch self-update, which checks the download and asks before replacing anything.",
            CliUpdateWay.Installer => "Update in Terminal checks the download and asks before replacing anything.",
            CliUpdateWay.Winget => "Update: run winget upgrade varlatch.",
            _ => "Update it the way you installed it.",
        };
        var buttons = new List<UIElement> { Button("Release notes", () => app.OpenReleaseNotes(release)) };
        if (app.UpdatesInTerminal) buttons.Add(Button("Update in Terminal", () => app.UpdateCli(release)));
        var view = Message(Glyphs.Download, $"CLI {release} is available", detail, false, buttons.ToArray());
        ((FontIcon)view.Children[0]).Style = Style("VarlatchExpiringGlyph");
        return view;
    }

    /// <summary>
    /// Windows 11 puts a new app's icon in the overflow menu (^) and an app
    /// cannot pin itself, so the panel says how, until it is pinned or the
    /// hint is dismissed.
    /// </summary>
    private bool ShowTrayHint =>
        !app.Settings.Flag("trayHintDismissed")
        && TrayIconVisibility.IsPromoted(new CurrentUserRegistry(), Environment.ProcessPath!) == false;

    private Border TrayHint()
    {
        var view = Message(Glyphs.Pin, "Keep Varlatch in view",
            "Windows put its icon in the ^ menu by the clock. Drag it onto the taskbar, or turn it on under Other system tray icons in the taskbar settings.",
            false,
            Button("Taskbar settings", () => AppController.OpenUri("ms-settings:taskbar")),
            Button("Got it", () =>
            {
                app.Settings.SetFlag("trayHintDismissed", true);
                Render();
            }));
        view.Padding = new Thickness(0);
        return new Border { Style = Style("VarlatchCard"), Margin = new Thickness(10, 4, 10, 6), Child = view };
    }

    /// <summary>"%LOCALAPPDATA%\…" for a path under it.</summary>
    public static string Abbreviated(string path)
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return path.StartsWith(local + "\\", StringComparison.OrdinalIgnoreCase) ? "%LOCALAPPDATA%" + path[local.Length..] : path;
    }

    /// <summary>"a, b, and c".</summary>
    public static string List(IReadOnlyList<string> items) => items.Count switch
    {
        0 => "",
        1 => items[0],
        2 => $"{items[0]} and {items[1]}",
        _ => string.Join(", ", items.Take(items.Count - 1)) + ", and " + items[^1],
    };
}

/// <summary>One stored credential: its server, how long it has left, and what can be done with it.</summary>
internal sealed class SessionRow
{
    private readonly AppController app;
    private readonly Microsoft.UI.Xaml.Shapes.Ellipse dot = Dot("VarlatchOkDot");
    private readonly TextBlock host = Title("");
    private readonly TextBlock detail = Caption("");
    private readonly TextBlock probe = Caption("");
    private readonly Button renew;
    /// <summary>A remote renewal request of the person's own, after an outcome (ADR-0074).</summary>
    private readonly Button askOnPhone;
    private readonly Button more;
    private readonly RenewalLines renewal;
    private readonly ProgressRing busy = Spinner();
    private readonly StackPanel actions;
    /// <summary>The avatar of the browser profile its links open in, which opens the picker.</summary>
    private readonly BrowserChoiceButton avatar;
    private ServerStatus server = new("");

    public Grid Root { get; } = new() { Padding = new Thickness(16, 6, 10, 6), ColumnSpacing = 10, Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent) };

    public SessionRow(AppController app, Action<string> togglePicker)
    {
        this.app = app;
        avatar = new BrowserChoiceButton(() => togglePicker(server.Server));
        Root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        dot.VerticalAlignment = VerticalAlignment.Center;
        Root.Children.Add(dot);

        var text = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(host);
        var line = new StackPanel { Orientation = Orientation.Horizontal };
        detail.TextWrapping = probe.TextWrapping = TextWrapping.NoWrap;
        line.Children.Add(detail);
        line.Children.Add(probe);
        text.Children.Add(line);
        renewal = new RenewalLines(app, () => server.Server);
        text.Children.Add(renewal.Root);
        Grid.SetColumn(text, 1);
        Root.Children.Add(text);

        // Renewing is signing in again: the CLI revokes the old credential
        // only once the new one is saved.
        renew = Button("Renew", () => app.SignInTo(server.Server));
        askOnPhone = Button("Ask on phone", () => app.AskOnPhone(server.Server),
                            tip: "Ask for more time on another device, such as your phone");
        more = IconButton(Glyphs.More, "More", () => { });
        more.Flyout = Menu();
        Root.ContextFlyout = Menu();
        actions = Buttons(true, askOnPhone, renew, avatar.Root, more, busy);
        actions.Spacing = 4;
        actions.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(actions, 2);
        Root.Children.Add(actions);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAccessibilityView(dot, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
    }

    public void Update(ServerStatus status, Probe? result, DateTimeOffset now, bool pickerOpen = false)
    {
        server = status;
        var browser = app.Browser;
        avatar.Root.Visibility = browser.Capable ? Visibility.Visible : Visibility.Collapsed;
        if (browser.Capable) avatar.Update(browser.State, new BrowserTarget.Server(status.Server), pickerOpen);
        var health = status.Health(now);
        host.Text = Sessions.Host(status.Server);
        ToolTipService.SetToolTip(host, status.Server);
        detail.Text = Sessions.Detail(status, now);
        var (dotStyle, textStyle) = health switch
        {
            SessionHealth.Ok => ("VarlatchOkDot", "VarlatchCaptionText"),
            SessionHealth.Expiring => ("VarlatchExpiringDot", "VarlatchExpiringText"),
            _ => ("VarlatchErrorDot", "VarlatchErrorText"),
        };
        dot.Style = Style(dotStyle);
        detail.Style = Style(textStyle);
        detail.TextWrapping = TextWrapping.NoWrap;
        if (result is not null)
        {
            probe.Text = " · " + Sessions.ProbeText(result);
            probe.Style = Style(result.State == ProbeState.Valid ? "VarlatchCaptionText" : "VarlatchErrorText");
            probe.TextWrapping = TextWrapping.NoWrap;
        }
        else
        {
            probe.Text = "";
        }

        var loggingOut = app.LoggingOut.Contains(status.Server);
        busy.Visibility = loggingOut ? Visibility.Visible : Visibility.Collapsed;
        busy.IsActive = loggingOut;
        more.Visibility = loggingOut ? Visibility.Collapsed : Visibility.Visible;
        renew.Visibility = !loggingOut && app.SignIn.IsIdle ? Visibility.Visible : Visibility.Collapsed;
        renew.Content = health == SessionHealth.Expired ? "Log in" : "Renew";
        ToolTipService.SetToolTip(renew, health == SessionHealth.Expired ? null : "Sign in again for a fresh session");

        var remote = app.Renewal.Row(status, now);
        renewal.Update(remote, now);
        askOnPhone.Visibility = !loggingOut && remote.ShowAskOnPhone ? Visibility.Visible : Visibility.Collapsed;
        askOnPhone.IsEnabled = remote.AskOnPhoneEnabled;
        ToolTipService.SetToolTip(askOnPhone, remote.AskOnPhoneNote ?? "Ask for more time on another device, such as your phone");
        var spoken = remote.Waiting ? ", " + RenewalText.Waiting
            : remote.OutcomeText is { } said ? ", " + said
            : remote.DisabledNote is { } disabled ? ", " + disabled : "";
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(Root, $"{host.Text}, {detail.Text}{probe.Text}{spoken}");
    }

    /// <summary>Made again each time it opens, so it matches what can be done now.</summary>
    private MenuFlyout Menu()
    {
        var menu = new MenuFlyout();
        menu.Opening += (_, _) =>
        {
            menu.Items.Clear();
            if (app.DeviceSignIn && app.SignIn.IsIdle)
            {
                menu.Items.Add(Item("Sign in from another device", () => app.SignInFromAnotherDevice(server.Server)));
                menu.Items.Add(new MenuFlyoutSeparator());
            }
            menu.Items.Add(Item("Open dashboard", () => app.OpenDashboard(server.Server)));
            menu.Items.Add(Item("Copy address", () => app.Copy(server.Server)));
            var remote = app.Renewal.Row(server, DateTimeOffset.Now);
            if (remote.ShowToggle)
            {
                // Remote renewal: on/off (ADR-0074). Turning it on asks for a
                // confirmation with a passkey on the phone.
                var on = remote.ToggleOn;
                var toggle = new ToggleMenuFlyoutItem
                {
                    Text = on ? "Remote renewal: on" : "Remote renewal: off",
                    IsChecked = on,
                    IsEnabled = remote.ToggleEnabled,
                };
                ToolTipService.SetToolTip(toggle, remote.Disabled
                    ? RenewalText.Disabled
                    : on
                        ? "Stop this session's requests from another device"
                        : "Let this session ask for more time from your phone");
                toggle.Click += (_, _) => app.SetRemoteRenewal(server.Server, !on);
                menu.Items.Add(new MenuFlyoutSeparator());
                menu.Items.Add(toggle);
            }
            menu.Items.Add(new MenuFlyoutSeparator());
            menu.Items.Add(Item("Log out", () => app.Logout(server.Server)));
        };
        return menu;
    }

    private static MenuFlyoutItem Item(string text, Action click)
    {
        var item = new MenuFlyoutItem { Text = text };
        item.Click += (_, _) => click();
        return item;
    }
}

/// <summary>
/// A row's remote renewal lines (ADR-0074): a request waiting for approval
/// (a click opens its page in the server's browser choice) with Cancel; the
/// last outcome; the enrollment's confirmation; an earlier chain still being
/// ended, with Clean up now. Made once, shown and hidden as things change.
/// </summary>
internal sealed class RenewalLines
{
    private readonly AppController app;
    private readonly Func<string> server;
    private readonly StackPanel waiting = new() { Orientation = Orientation.Horizontal, Spacing = 4 };
    private readonly HyperlinkButton waitingLink;
    private readonly TextBlock waitingText = Caption(RenewalText.Waiting);
    private readonly HyperlinkButton cancel;
    private readonly ProgressRing cancelling = Spinner(12);
    private readonly Grid outcomeLine = new() { ColumnSpacing = 4 };
    private readonly TextBlock outcome = Caption("");
    /// <summary>Opens the request page for a request a run left waiting in the CLI's journal.</summary>
    private readonly HyperlinkButton openRequest;
    /// <summary>Cancel for a request a run left waiting in the CLI's journal.</summary>
    private readonly HyperlinkButton cancelLeft;
    private readonly StackPanel confirm = new() { Orientation = Orientation.Horizontal, Spacing = 4 };
    private readonly HyperlinkButton confirmLink;
    private readonly HyperlinkButton stop;
    private readonly TextBlock disabledNote = Caption("");
    private readonly TextBlock toggleMessage = Caption("", error: true);
    private readonly StackPanel chain = new() { Orientation = Orientation.Horizontal, Spacing = 4 };
    private readonly HyperlinkButton cleanUp;
    private readonly ProgressRing cleaning = Spinner(12);
    private readonly TextBlock cleanupMessage = Caption("", error: true);
    private string? waitingUrl;
    private string? confirmUrl;

    public StackPanel Root { get; } = new() { Spacing = 1 };

    public RenewalLines(AppController app, Func<string> server)
    {
        this.app = app;
        this.server = server;
        waitingLink = Link(RenewalText.Waiting, () =>
        {
            if (waitingUrl is { } page) app.OpenRenewalPage(server(), page);
        }, "Open the request page");
        cancel = Link("Cancel", () => app.CancelRenewal(server()), "Cancel the request");
        waiting.Children.Add(Spinner(12));
        waiting.Children.Add(waitingLink);
        waiting.Children.Add(waitingText);
        waiting.Children.Add(cancel);
        waiting.Children.Add(cancelling);
        Root.Children.Add(waiting);

        outcome.TextWrapping = TextWrapping.Wrap;
        outcome.VerticalAlignment = VerticalAlignment.Center;
        openRequest = Link("Open request", () =>
        {
            if (waitingUrl is { } page) app.OpenRenewalPage(server(), page);
        }, "Open the request page");
        cancelLeft = Link("Cancel", () => app.CancelRenewal(server()), "Cancel the request still waiting");
        var outcomeActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        outcomeActions.Children.Add(openRequest);
        outcomeActions.Children.Add(cancelLeft);
        outcomeLine.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        outcomeLine.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        outcomeLine.Children.Add(outcome);
        Grid.SetColumn(outcomeActions, 1);
        outcomeLine.Children.Add(outcomeActions);
        Root.Children.Add(outcomeLine);

        confirmLink = Link(RenewalText.ConfirmEnrollment, () =>
        {
            if (confirmUrl is { } page) app.OpenRenewalPage(server(), page);
        }, "Open the confirmation page here; or confirm it on your phone");
        stop = Link("Stop", () => app.StopEnrolling(server()), "Stop waiting; turning it on again resumes it");
        confirm.Children.Add(Spinner(12));
        confirm.Children.Add(confirmLink);
        confirm.Children.Add(stop);
        Root.Children.Add(confirm);
        disabledNote.TextWrapping = TextWrapping.Wrap;
        Root.Children.Add(disabledNote);
        toggleMessage.TextWrapping = TextWrapping.Wrap;
        Root.Children.Add(toggleMessage);

        var chainText = Caption(RenewalText.ChainEndPending);
        chainText.TextWrapping = TextWrapping.Wrap;
        chainText.VerticalAlignment = VerticalAlignment.Center;
        cleanUp = Link("Clean up now", app.CleanUpRenewals, "Try ending this machine's earlier sessions on the server now");
        chain.Children.Add(chainText);
        chain.Children.Add(cleanUp);
        chain.Children.Add(cleaning);
        Root.Children.Add(chain);
        cleanupMessage.TextWrapping = TextWrapping.Wrap;
        Root.Children.Add(cleanupMessage);
    }

    private static HyperlinkButton Link(string text, Action click, string tip)
    {
        var link = new HyperlinkButton
        {
            Content = new TextBlock { Text = text, FontSize = 12, TextWrapping = TextWrapping.Wrap },
            Padding = new Thickness(2, 0, 2, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        link.Click += (_, _) => click();
        ToolTipService.SetToolTip(link, tip);
        return link;
    }

    private static Visibility Shown(bool shown) => shown ? Visibility.Visible : Visibility.Collapsed;

    public void Update(RenewalRow row, DateTimeOffset now)
    {
        Root.Visibility = Shown(row.Visible);
        if (!row.Visible) return;

        waitingUrl = row.WaitingUrl;
        waiting.Visibility = Shown(row.Waiting || row.Cancelling);
        waitingLink.Visibility = Shown(waitingUrl is not null);
        waitingText.Visibility = Shown(waitingUrl is null);
        cancel.Visibility = Shown(row.CanCancel);
        cancelling.Visibility = Shown(row.Cancelling);
        cancelling.IsActive = row.Cancelling;

        var showOpenRequest = !row.Waiting && !row.Cancelling && waitingUrl is not null;
        var showCancelLeft = row.CanCancel && !row.Waiting;
        outcome.Text = row.OutcomeText is { } said
            ? said + (row.AskOnPhoneNote is { } note ? ". " + note : "")
            : "";
        outcome.Style = Style(row.OutcomeIsError ? "VarlatchErrorText" : "VarlatchCaptionText");
        outcome.TextWrapping = TextWrapping.Wrap;
        outcome.Visibility = Shown(row.OutcomeText is not null);
        openRequest.Visibility = Shown(showOpenRequest);
        cancelLeft.Visibility = Shown(showCancelLeft);
        outcomeLine.Visibility = Shown(row.OutcomeText is not null || showOpenRequest || showCancelLeft);

        confirmUrl = row.ConfirmUrl;
        confirm.Visibility = Shown(row.ToggleBusy && confirmUrl is not null);
        ((TextBlock)confirmLink.Content).Text = RenewalText.ConfirmEnrollment
            + (row.ConfirmExpiresAt is { } at && at > now ? $" (expires in {Math.Max(1, (int)(at - now).TotalMinutes)}m)" : "");
        var showDisabled = row.DisabledNote is not null && row.DisabledNote != row.OutcomeText;
        disabledNote.Text = showDisabled ? row.DisabledNote! : "";
        disabledNote.Visibility = Shown(showDisabled);
        var showToggleMessage = row.ToggleMessage is not null && row.ToggleMessage != row.DisabledNote;
        toggleMessage.Text = showToggleMessage ? row.ToggleMessage! : "";
        toggleMessage.Visibility = Shown(showToggleMessage);

        chain.Visibility = Shown(row.ChainEndPending);
        cleanUp.Visibility = Shown(row.CanCleanUp);
        cleaning.Visibility = Shown(row.CleaningUp);
        cleaning.IsActive = row.CleaningUp;
        cleanupMessage.Text = row.CleanupMessage ?? "";
        cleanupMessage.Visibility = Shown(row.CleanupMessage is not null);
    }
}

/// <summary>
/// A sign-in under way. In the browser: the link, for when the page opened
/// in the wrong browser (or not at all), and another device instead. From
/// another device: the address, the code to type there, and a QR code of
/// the address for a phone's camera.
/// </summary>
internal sealed class PendingSignInCard
{
    private readonly AppController app;
    private readonly TextBlock heading = Text("");
    private readonly TextBlock instructions = Caption("");
    private readonly StackPanel content = new() { Spacing = 8 };
    private readonly Grid device = new() { ColumnSpacing = 14 };
    private readonly Image qr = new() { Stretch = Microsoft.UI.Xaml.Media.Stretch.Uniform };
    private readonly Border qrFrame;
    private readonly TextBlock address = Caption("", select: true);
    private readonly TextBlock code = Text("", "VarlatchCodeText");
    private readonly TextBlock expiry = Caption("");
    private readonly StackPanel buttons = Buttons(true);
    private readonly Button openLink;
    private readonly HyperlinkButton openDefault;
    private readonly Button otherDevice;
    private readonly Button copyCode;
    private readonly Button openDevice;
    private readonly Button cancel;
    private string? qrFor;
    private double qrScale;
    private SignInState state = new SignInState.Idle();

    public Border Root { get; }

    public PendingSignInCard(AppController app)
    {
        this.app = app;
        heading.FontWeight = SemiBold;
        heading.TextTrimming = TextTrimming.CharacterEllipsis;
        heading.TextWrapping = TextWrapping.NoWrap;
        var top = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        top.Children.Add(Spinner());
        top.Children.Add(heading);
        content.Children.Add(top);
        // "Finish in your browser.", and once, whatever is chosen for the
        // server, the system's default browser instead.
        var line = new Grid { ColumnSpacing = 6 };
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        instructions.VerticalAlignment = VerticalAlignment.Center;
        line.Children.Add(instructions);
        openDefault = new HyperlinkButton
        {
            Content = "Open in default browser",
            FontSize = 12,
            Padding = new Thickness(2, 0, 2, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        openDefault.Click += (_, _) => app.OpenSignInLink(system: true);
        ToolTipService.SetToolTip(openDefault, "Open the sign-in page in the system's default browser instead");
        Grid.SetColumn(openDefault, 1);
        line.Children.Add(openDefault);
        content.Children.Add(line);

        qrFrame = new Border { Style = Style("VarlatchQrFrame"), Child = qr, VerticalAlignment = VerticalAlignment.Center };
        device.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        device.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        device.Children.Add(qrFrame);
        var codeStack = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        address.TextWrapping = TextWrapping.Wrap;
        codeStack.Children.Add(address);
        codeStack.Children.Add(code);
        codeStack.Children.Add(expiry);
        Grid.SetColumn(codeStack, 1);
        device.Children.Add(codeStack);
        content.Children.Add(device);

        openLink = Button("Open link", () => app.OpenSignInLink(),
                          tip: "Open the sign-in page again, for when it opened in the wrong browser");
        otherDevice = Button("Other device", () =>
        {
            if (state.Target is { } server) app.SignInFromAnotherDevice(server);
        }, tip: "Approve with a passkey on another device, such as a phone");
        copyCode = Button("Copy code", CopyCode);
        openDevice = Button("Open link", () =>
        {
            // In the browser chosen for the server being signed in to.
            if (state is SignInState.Device { Code: { } c } d) app.OpenLink(c.VerificationUri, new OpenTarget.Server(d.Server));
        }, tip: "Open the address here, to approve in this browser");
        cancel = Button("Cancel", app.CancelSignIn);
        content.Children.Add(buttons);

        Root = new Border { Style = Style("VarlatchCard"), Margin = new Thickness(10, 4, 10, 6), Child = content };
    }

    private void CopyCode()
    {
        if (state is not SignInState.Device { Code: { } c }) return;
        app.Copy(c.UserCode);
        copyCode.Content = "Copied";
        app.After(TimeSpan.FromSeconds(1.5), () => copyCode.Content = "Copy code");
    }

    public void Update(SignInState next, DateTimeOffset now)
    {
        state = next;
        if (next.Target is { } server) heading.Text = $"Signing in to {Sessions.Host(server)}";
        var shown = new List<UIElement>();
        switch (next)
        {
            case SignInState.Browser browser:
                instructions.Text = "Finish in your browser.";
                device.Visibility = Visibility.Collapsed;
                openLink.IsEnabled = browser.Link is not null;
                openDefault.Visibility = app.Browser.Capable ? Visibility.Visible : Visibility.Collapsed;
                openDefault.IsEnabled = browser.Link is not null;
                shown.Add(openLink);
                if (app.DeviceSignIn) shown.Add(otherDevice);
                break;
            case SignInState.Device { Code: null }:
                openDefault.Visibility = Visibility.Collapsed;
                instructions.Text = "Getting a sign-in code…";
                device.Visibility = Visibility.Collapsed;
                break;
            case SignInState.Device { Code: { } c }:
                openDefault.Visibility = Visibility.Collapsed;
                instructions.Text = "On any device, such as a phone: open this address, sign in with your passkey, and enter the code.";
                device.Visibility = Visibility.Visible;
                address.Text = DisplayAddress(c.VerificationUri);
                code.Text = c.UserCode;
                expiry.Text = c.ExpiryText(now);
                UpdateQr(c.VerificationUri);
                shown.Add(copyCode);
                shown.Add(openDevice);
                break;
        }
        shown.Add(cancel);
        SetChildren(buttons, shown);
    }

    /// <summary>
    /// The QR code at a whole number of screen pixels per module, so its
    /// edges stay sharp for a camera at any display scale.
    /// </summary>
    private void UpdateQr(string text)
    {
        var scale = qr.XamlRoot?.RasterizationScale ?? 1.0;
        if (qrFor == text && Math.Abs(qrScale - scale) < 0.01) return;
        qrFor = text;
        qrScale = scale;
        var modules = QrCode.Modules(text).GetLength(0);
        var perModule = Math.Max(2, (int)Math.Round(96 * scale / modules));
        var (pixels, side) = QrCode.Bgra(text, perModule);
        var bitmap = new WriteableBitmap(side, side);
        using (var stream = bitmap.PixelBuffer.AsStream()) stream.Write(pixels, 0, pixels.Length);
        bitmap.Invalidate();
        qr.Source = bitmap;
        qr.Width = qr.Height = side / scale;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(qr, $"QR code of {text}");
    }

    /// <summary>"vl.example.com/device": the address without its https://.</summary>
    public static string DisplayAddress(string address) =>
        address.StartsWith("https://", StringComparison.Ordinal) ? address["https://".Length..] : address;
}

/// <summary>The server's address, for the first sign-in or another server. Connect starts the browser sign-in.</summary>
internal sealed class ConnectForm
{
    private readonly AppController app;
    private readonly Action done;
    private readonly TextBlock heading = Text("");
    private readonly TextBox address = new() { PlaceholderText = "varlatch.example.com", MinWidth = 0 };
    private readonly Button cancel;
    private readonly TextBlock hint = Caption("");
    private bool cancellable;

    public StackPanel Root { get; } = new() { Spacing = 6, Padding = new Thickness(16, 8, 16, 8) };

    public ConnectForm(AppController app, Action done)
    {
        this.app = app;
        this.done = done;
        heading.FontWeight = SemiBold;
        Root.Children.Add(heading);
        var row = new Grid { ColumnSpacing = 6 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(address, "Server address");
        address.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Enter)
            {
                Connect();
                e.Handled = true;
            }
        };
        address.TextChanged += (_, _) => ShowHint(null);
        row.Children.Add(address);
        var go = Button("Connect", Connect, accent: true);
        Grid.SetColumn(go, 1);
        row.Children.Add(go);
        cancel = Button("Cancel", Cancel);
        Grid.SetColumn(cancel, 2);
        row.Children.Add(cancel);
        Root.Children.Add(row);
        Root.Children.Add(hint);
        ShowHint(null);
        address.Loaded += (_, _) => address.Focus(FocusState.Programmatic);
    }

    public bool Focus() => address.Focus(FocusState.Programmatic);

    public void Update(bool cancellable, bool another)
    {
        this.cancellable = cancellable;
        heading.Text = another ? "Connect another server" : "Connect to your Varlatch server";
        cancel.Visibility = cancellable ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowHint(string? error)
    {
        hint.Text = error ?? "Your browser opens for the passkey sign-in.";
        hint.Style = Style(error is null ? "VarlatchCaptionText" : "VarlatchErrorText");
    }

    private void Connect()
    {
        if (ServerAddress.Normalize(address.Text) is not { } server)
        {
            ShowHint("Give the server's address, such as varlatch.example.com");
            return;
        }
        app.Store.Remember([server]);
        app.SignInTo(server);
        address.Text = "";
        done();
    }

    private void Cancel()
    {
        if (!cancellable) return;
        address.Text = "";
        done();
    }
}
