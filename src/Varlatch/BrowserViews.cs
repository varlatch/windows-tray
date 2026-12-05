using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using VarlatchKit;
using static Varlatch.Ui;

namespace Varlatch;

// Which browser profile opens links (Varlatch ADR-0073, Amendment 2): an
// avatar on each server row and in the header (the default), and a picker
// under it. Local names and accounts are plain text; nothing here is logged.

/// <summary>
/// A choice's avatar: the profile's picture when it passes the load check,
/// else a circle in its colour with its first letter; a browser glyph for
/// the system's default browser, with the installation's first letter for
/// an installation without a profile. A corner mark: opens in an app window.
/// </summary>
internal sealed class AvatarView
{
    private readonly double size;
    private readonly Ellipse circle = new();
    private readonly Ellipse picture = new() { Visibility = Visibility.Collapsed };
    private readonly TextBlock letter = new()
    {
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
        TextAlignment = TextAlignment.Center,
        FontWeight = SemiBold,
    };
    private readonly FontIcon glyph;
    private readonly Border mark;
    private string? picturePath;
    private int generation;

    public Grid Root { get; }

    public AvatarView(double size = 20)
    {
        this.size = size;
        Root = new Grid { Width = size, Height = size };
        circle.Width = circle.Height = picture.Width = picture.Height = size;
        letter.FontSize = Math.Round(size * 0.5);
        glyph = Glyph(Glyphs.Globe, Math.Round(size * 0.62));
        glyph.HorizontalAlignment = HorizontalAlignment.Center;
        glyph.VerticalAlignment = VerticalAlignment.Center;
        mark = new Border
        {
            Width = Math.Round(size * 0.55),
            Height = Math.Round(size * 0.55),
            CornerRadius = new CornerRadius(size),
            Background = (Brush)Application.Current.Resources["SolidBackgroundFillColorBaseBrush"],
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, -size * 0.18, -size * 0.18),
            Child = Glyph(Glyphs.Window, Math.Round(size * 0.36), "VarlatchPrimaryGlyph"),
            Visibility = Visibility.Collapsed,
        };
        Root.Children.Add(circle);
        Root.Children.Add(glyph);
        Root.Children.Add(letter);
        Root.Children.Add(picture);
        Root.Children.Add(mark);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAccessibilityView(Root, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
    }

    public void Update(Avatar avatar, bool appMark = false)
    {
        mark.Visibility = appMark ? Visibility.Visible : Visibility.Collapsed;
        switch (avatar)
        {
            case Avatar.Profile p:
                glyph.Visibility = Visibility.Collapsed;
                circle.Fill = new SolidColorBrush(Color(p.Color));
                circle.Opacity = 1;
                letter.Text = p.Letter;
                letter.Opacity = 1;
                letter.Foreground = new SolidColorBrush(Avatar.LetterIsWhite(p.Color) ? Microsoft.UI.Colors.White : Microsoft.UI.Colors.Black);
                letter.Visibility = Visibility.Visible;
                Load(p.Picture);
                break;
            case Avatar.Installation i:
                Load(null);
                SystemLook();
                glyph.Opacity = 0.35;
                glyph.FontSize = Math.Round(size * 0.8);
                letter.Text = i.Letter;
                letter.ClearValue(TextBlock.ForegroundProperty);
                letter.Visibility = Visibility.Visible;
                break;
            default:
                Load(null);
                SystemLook();
                glyph.Opacity = 1;
                glyph.FontSize = Math.Round(size * 0.62);
                letter.Visibility = Visibility.Collapsed;
                break;
        }
    }

    private void SystemLook()
    {
        circle.Fill = (Brush)Application.Current.Resources["SubtleFillColorSecondaryBrush"];
        glyph.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// The load check runs right before each load, off the UI thread; the
    /// bytes are decoded in memory only, and nothing about them is logged.
    /// </summary>
    private async void Load(string? path)
    {
        if (path == picturePath) return;
        picturePath = path;
        var current = ++generation;
        picture.Visibility = Visibility.Collapsed;
        picture.Fill = null;
        if (path is null) return;
        try
        {
            var bytes = await Task.Run(() => AvatarFile.Load(path));
            if (current != generation || bytes is null) return;
            var bitmap = new BitmapImage
            {
                DecodePixelWidth = (int)Math.Ceiling(size * (Root.XamlRoot?.RasterizationScale ?? 2)),
                DecodePixelType = DecodePixelType.Physical,
            };
            using (var memory = new MemoryStream(bytes, writable: false))
            {
                await bitmap.SetSourceAsync(memory.AsRandomAccessStream());
            }
            if (current != generation) return;
            picture.Fill = new ImageBrush { ImageSource = bitmap, Stretch = Stretch.UniformToFill };
            picture.Visibility = Visibility.Visible;
        }
        catch (Exception)
        {
            // Not a picture after all: the letter stays. Nothing is logged.
        }
    }

    public static Windows.UI.Color Color(string hex) =>
        Avatar.Rgb(hex) is { } c
            ? Microsoft.UI.ColorHelper.FromArgb(255, (byte)Math.Round(c.R * 255), (byte)Math.Round(c.G * 255), (byte)Math.Round(c.B * 255))
            : Microsoft.UI.ColorHelper.FromArgb(255, 0x8a, 0x8a, 0x8a);
}

/// <summary>The avatar of the choice a server's links open in (or the default's), which opens the picker.</summary>
internal sealed class BrowserChoiceButton
{
    private readonly AvatarView avatar = new(18);

    public Button Root { get; }

    public BrowserChoiceButton(Action click)
    {
        Root = new Button
        {
            Content = avatar.Root,
            Style = Style("VarlatchSubtleButton"),
            Padding = new Thickness(4),
            VerticalAlignment = VerticalAlignment.Center,
        };
        Root.Click += (_, _) => click();
    }

    public void Update(BrowserState state, BrowserTarget target, bool open)
    {
        var choice = target is BrowserTarget.Default ? state.DefaultChoice : state.Resolved(target);
        avatar.Update(state.AvatarFor(choice), appMark: choice?.App == true);
        var tip = state.Tooltip(target);
        ToolTipService.SetToolTip(Root, tip);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(Root, tip);
        Root.BorderBrush = open ? (Brush)Application.Current.Resources["AccentFillColorDefaultBrush"] : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    }
}

/// <summary>
/// The picker for a server or the default, under its row or the header:
/// "Inherit default" (a server only), "System default", the choices in use,
/// then "All profiles…" with a filter, Hide, and Show hidden; the app
/// window switch at the bottom when the edited choice has an installation.
/// </summary>
internal sealed class BrowserPicker
{
    private readonly AppController app;
    private readonly Action close;
    private readonly StackPanel stack = new() { Spacing = 2 };
    private readonly TextBlock heading = Caption("");
    private readonly ProgressRing busy = Spinner(12);
    private readonly Button allToggle;
    private readonly FontIcon allChevron = Glyph(Glyphs.ChevronRight, 10);
    private readonly TextBox filter = new()
    {
        PlaceholderText = "Filter by browser, name, account or directory",
        MinWidth = 0,
        FontSize = 12,
    };
    private readonly TextBlock noMatch = Caption("No profile matches.");
    private readonly ToggleSwitch showHiddenSwitch = new() { FontSize = 12, MinWidth = 0 };
    private readonly ToggleSwitch appSwitch = new() { OnContent = "Open in an app window", OffContent = "Open in an app window", MinWidth = 0 };
    private readonly Border divider = Divider(0, 4);
    private readonly Dictionary<string, PickerRow> rows = [];
    private readonly StackPanel allList = new();
    private readonly ScrollViewer allScroll;
    private bool showAll;
    private bool showHidden;
    private bool updating;

    public BrowserTarget Target { get; private set; } = BrowserTarget.DefaultChoice;

    public Border Root { get; }

    public BrowserPicker(AppController app, Action close)
    {
        this.app = app;
        this.close = close;
        var top = new Grid { ColumnSpacing = 6, Margin = new Thickness(0, 0, 0, 4) };
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        heading.VerticalAlignment = VerticalAlignment.Center;
        top.Children.Add(heading);
        busy.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(busy, 1);
        top.Children.Add(busy);
        var done = Button("Done", close);
        Grid.SetColumn(done, 2);
        top.Children.Add(done);
        stack.Children.Add(top);

        var allContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        allChevron.Width = 18;
        allContent.Children.Add(allChevron);
        allContent.Children.Add(new TextBlock { Text = "All profiles…", FontSize = 12 });
        allToggle = new Button
        {
            Content = allContent,
            Style = Style("VarlatchSubtleButton"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(2, 4, 2, 4),
        };
        allScroll = new ScrollViewer
        {
            Content = allList,
            MaxHeight = 220,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        allToggle.Click += (_, _) =>
        {
            showAll = !showAll;
            Render();
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(filter, "Filter profiles");
        filter.TextChanged += (_, _) => Render();
        showHiddenSwitch.Toggled += (_, _) =>
        {
            if (updating) return;
            showHidden = showHiddenSwitch.IsOn;
            Render();
        };
        appSwitch.Toggled += (_, _) =>
        {
            if (updating) return;
            var on = appSwitch.IsOn;
            var target = Target;
            _ = app.Browser.SetAppAsync(on, target);
        };

        Root = new Border
        {
            Style = Style("VarlatchCard"),
            Margin = new Thickness(10, 0, 10, 6),
            Padding = new Thickness(10),
            Child = stack,
        };
        Root.KeyDown += (_, e) =>
        {
            if (e.Key != Windows.System.VirtualKey.Escape) return;
            close();
            e.Handled = true;
        };
    }

    /// <summary>Shows the picker for <paramref name="target"/>, from the top.</summary>
    public void Open(BrowserTarget target)
    {
        Target = target;
        showAll = false;
        showHidden = false;
        filter.Text = "";
        Render();
    }

    public void Render()
    {
        var browser = app.Browser;
        var state = browser.State;
        var own = state.Own(Target);
        var servers = app.Store.Servers.Select(s => s.Server).ToList();
        heading.Text = Target is BrowserTarget.Default
            ? "Release notes, and servers without a choice of their own, open in:"
            : "This server's links open in:";
        busy.Visibility = browser.Storing ? Visibility.Visible : Visibility.Collapsed;
        busy.IsActive = browser.Storing;

        var children = new List<UIElement> { stack.Children[0] };
        if (Target is BrowserTarget.Server)
        {
            children.Add(Row("inherit", state.AvatarFor(state.DefaultChoice), "Inherit default", state.Text(state.DefaultChoice),
                             current: own is null, () => Pick(new BrowserPick.Inherit())));
        }
        children.Add(Row("system", new Avatar.SystemGlyph(), "System default", "The system's default browser",
                         current: Target is BrowserTarget.Default ? own is null : own?.IsSystem == true,
                         () => Pick(new BrowserPick.SystemDefault())));
        foreach (var pair in state.InUse(servers))
        {
            var row = state.RowFor(pair);
            children.Add(Row("use:" + Key(pair), state.AvatarFor(pair), row.Title, row.Detail, current: own?.Pair == pair,
                             () => Pick(new BrowserPick.Profile(pair))));
        }
        if (state.Installations.Count > 0)
        {
            allChevron.Glyph = showAll ? Glyphs.ChevronDown : Glyphs.ChevronRight;
            children.Add(allToggle);
            if (showAll) children.AddRange(AllProfiles(state, own));
        }
        if (own is { IsSystem: false } edited)
        {
            children.Add(divider);
            updating = true;
            appSwitch.IsOn = edited.App;
            updating = false;
            appSwitch.IsEnabled = !browser.Storing;
            ToolTipService.SetToolTip(appSwitch, Target is BrowserTarget.Default
                ? "The pages of servers that follow the default open in a window without tabs. Release notes still open as a tab."
                : "This server's own pages (the dashboard and the sign-in page) open in a window without tabs");
            children.Add(appSwitch);
        }
        SetChildren(stack, children);
        foreach (var row in rows.Values) row.Enabled = !browser.Storing;
    }

    private IEnumerable<UIElement> AllProfiles(BrowserState state, BrowserChoice? own)
    {
        var hidden = app.Browser.Hidden.Pairs;
        yield return filter;
        var full = state.FullRows(filter.Text, hidden, showHidden);
        // The panel's own children stay the same while the filter is typed in
        // (the empty message lives inside the list, Show hidden collapses), so
        // the focused filter box is never taken out of the tree.
        var kept = new List<UIElement>();
        if (full.Count == 0) kept.Add(noMatch);
        foreach (var row in full)
        {
            var pair = row.Pair;
            var action = pair.Directory.Length == 0 ? null : row.Hidden ? "Unhide" : "Hide";
            kept.Add(Row("all:" + Key(pair), state.AvatarFor(pair), row.Title, row.Detail, current: own?.Pair == pair,
                         () => Pick(new BrowserPick.Profile(pair)), dimmed: row.Hidden, action: action,
                         onAction: () =>
                         {
                             if (row.Hidden) app.Browser.Unhide(pair);
                             else app.Browser.Hide(pair);
                         }));
        }
        SetChildren(allList, kept);
        yield return allScroll;
        var count = state.HiddenCount(hidden);
        updating = true;
        showHiddenSwitch.OnContent = showHiddenSwitch.OffContent = $"Show hidden ({count})";
        showHiddenSwitch.IsOn = showHidden;
        updating = false;
        showHiddenSwitch.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        yield return showHiddenSwitch;
    }

    private static string Key(ProfilePair pair) => pair.Install + "/" + pair.Directory;

    private UIElement Row(string key, Avatar avatar, string title, string detail, bool current, Action picked,
                          bool dimmed = false, string? action = null, Action? onAction = null)
    {
        if (!rows.TryGetValue(key, out var row)) rows[key] = row = new PickerRow();
        row.Update(avatar, title, detail, current, picked, dimmed, action, onAction);
        return row.Root;
    }

    private void Pick(BrowserPick pick)
    {
        var target = Target;
        _ = Store();

        async Task Store()
        {
            await app.Browser.ChooseAsync(pick, target);
            close();
        }
    }
}

/// <summary>
/// One row of the picker: an avatar, a title and a detail line (plain text),
/// a mark on the current choice, and an optional Hide or Unhide.
/// </summary>
internal sealed class PickerRow
{
    private readonly AvatarView avatar = new(18);
    private readonly TextBlock title = new() { FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap };
    private readonly TextBlock detail = new()
    {
        FontSize = 10,
        TextTrimming = TextTrimming.CharacterEllipsis,
        TextWrapping = TextWrapping.NoWrap,
        Style = Style("VarlatchCaptionText"),
    };
    private readonly FontIcon check = Glyph(Glyphs.CheckMark, 11, "VarlatchAccentGlyph");
    private readonly Button pick;
    private readonly Button action;
    private Action picked = () => { };
    private Action onAction = () => { };

    public Grid Root { get; } = new() { ColumnSpacing = 4 };

    public PickerRow()
    {
        detail.FontSize = 10;
        var content = new Grid { ColumnSpacing = 8 };
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        avatar.Root.VerticalAlignment = VerticalAlignment.Center;
        content.Children.Add(avatar.Root);
        var text = new StackPanel { Spacing = 0, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(title);
        text.Children.Add(detail);
        Grid.SetColumn(text, 1);
        content.Children.Add(text);
        check.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(check, 2);
        content.Children.Add(check);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(check, "Current choice");

        pick = new Button
        {
            Content = content,
            Style = Style("VarlatchSubtleButton"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(2, 3, 4, 3),
        };
        pick.Click += (_, _) => picked();
        action = new Button { Style = Style("VarlatchSubtleButton"), FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
        action.Click += (_, _) => onAction();
        Root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Root.Children.Add(pick);
        Grid.SetColumn(action, 1);
        Root.Children.Add(action);
    }

    /// <summary>Off while a change is being stored.</summary>
    public bool Enabled
    {
        set => pick.IsEnabled = action.IsEnabled = value;
    }

    public void Update(Avatar avatar, string title, string detail, bool current, Action picked, bool dimmed,
                       string? action, Action? onAction)
    {
        this.avatar.Update(avatar);
        // Plain text only: names and accounts come from the browser.
        this.title.Text = title;
        this.title.FontWeight = current ? SemiBold : Microsoft.UI.Text.FontWeights.Normal;
        this.detail.Text = detail;
        this.detail.Visibility = detail.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        check.Visibility = current ? Visibility.Visible : Visibility.Collapsed;
        this.picked = picked;
        this.onAction = onAction ?? (() => { });
        this.action.Content = action ?? "";
        this.action.Visibility = action is null ? Visibility.Collapsed : Visibility.Visible;
        if (action is not null)
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(this.action, $"{action} {title}");
        Root.Opacity = dimmed ? 0.55 : 1;
        var tip = detail.Length == 0 ? title : title + " · " + detail;
        ToolTipService.SetToolTip(pick, tip);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(pick, current ? tip + ", current choice" : tip);
    }
}
