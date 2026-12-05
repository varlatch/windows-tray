using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace VarlatchKit;

// Which browser profile opens links (Varlatch ADR-0073). The choice lives in
// the CLI (`varlatch browser`); the app shows it, changes it with `browser
// set` and `unset`, and opens links with `browser open`. A profile is the
// pair of installation ID and directory key, never a name or a path. Local
// names, accounts and pictures are identifying data: shown as plain text in
// the panel only, never logged.

/// <summary>
/// A profile's identity: an installation ID and a directory key
/// (<c>Default</c> or <c>Profile N</c>), exactly as <c>browser list --json</c>
/// gives them and <c>browser set</c> stores them. An empty directory is an
/// installation chosen without a profile (its last used profile).
/// </summary>
public readonly record struct ProfilePair(string Install, string Directory);

public static class BrowserNames
{
    private static readonly Regex InstallPattern = new(@"\A[a-z]{1,32}\z", RegexOptions.CultureInvariant);
    private static readonly Regex DirectoryPattern = new(@"\A(Default|Profile [1-9][0-9]{0,3})\z", RegexOptions.CultureInvariant);

    /// <summary>How the CLI names an installation: lower case letters only.</summary>
    public static bool IsInstall(string? id) => id is not null && InstallPattern.IsMatch(id);

    /// <summary><c>Default</c> or <c>Profile 1</c> to <c>Profile 9999</c>, as Chromium names the profiles people create.</summary>
    public static bool IsDirectory(string? key) => key is not null && DirectoryPattern.IsMatch(key);

    public static string DisplayName(string install) => install switch
    {
        "chrome" => "Chrome",
        "chromium" => "Chromium",
        "edge" => "Edge",
        "brave" => "Brave",
        _ => install,
    };
}

/// <summary>One profile from <c>browser list --json</c>.</summary>
/// <param name="Avatar">
/// The path of its account picture as the CLI checked it; loaded only after
/// <see cref="AvatarFile.Load"/>'s own check.
/// </param>
/// <param name="Color"><c>#rrggbb</c>.</param>
public sealed record BrowserProfile(string Directory, string LocalName = "", string Account = "",
                                    string? Avatar = null, string? Color = null);

public sealed record BrowserInstallation(string Install, IReadOnlyList<BrowserProfile> Profiles)
{
    public bool Equals(BrowserInstallation? other) =>
        other is not null && Install == other.Install && Profiles.SequenceEqual(other.Profiles);

    public override int GetHashCode() => HashCode.Combine(Install, Profiles.Count);
}

/// <summary>
/// <c>varlatch browser list --json</c>, keeping only the fields the app shows
/// and only installation IDs and directory keys of the forms the CLI allows.
/// Null when the output is not one JSON object.
/// </summary>
public static class BrowserList
{
    /// <summary>Text longer than this is not used for a name or an account.</summary>
    public const int MaxText = 256;

    public static IReadOnlyList<BrowserInstallation>? Parse(string text)
    {
        try
        {
            using var json = JsonDocument.Parse(text);
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            var list = new List<BrowserInstallation>();
            if (!root.TryGetProperty("installations", out var installations) || installations.ValueKind != JsonValueKind.Array)
                return list;
            foreach (var item in installations.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || Str(item, "install") is not { } install
                    || !BrowserNames.IsInstall(install) || list.Any(i => i.Install == install)) continue;
                var profiles = new List<BrowserProfile>();
                if (item.TryGetProperty("profiles", out var raw) && raw.ValueKind == JsonValueKind.Array)
                {
                    foreach (var p in raw.EnumerateArray())
                    {
                        if (p.ValueKind != JsonValueKind.Object || Str(p, "directory") is not { } directory
                            || !BrowserNames.IsDirectory(directory) || profiles.Any(x => x.Directory == directory)) continue;
                        profiles.Add(new BrowserProfile(
                            directory,
                            PlainText(Str(p, "localName")),
                            PlainText(Str(p, "account")),
                            Str(p, "avatar") is { } avatar ? AvatarFile.PlausiblePath(avatar) : null,
                            Str(p, "color") is { } color ? Avatar.NormalizedColor(color) : null));
                    }
                }
                list.Add(new BrowserInstallation(install, profiles));
            }
            return list;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Str(JsonElement o, string name) =>
        o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>
    /// Shown as plain text: control and format characters (bidirectional
    /// overrides among them) become nothing, and it is cut to a sane length.
    /// </summary>
    public static string PlainText(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var kept = new StringBuilder(Math.Min(text.Length, MaxText));
        foreach (var rune in text.EnumerateRunes())
        {
            var category = Rune.GetUnicodeCategory(rune);
            if (category is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator
                or UnicodeCategory.ParagraphSeparator or UnicodeCategory.Surrogate or UnicodeCategory.PrivateUse) continue;
            if (kept.Length + rune.Utf16SequenceLength > MaxText) break;
            kept.Append(rune.ToString());
        }
        return kept.ToString().Trim();
    }
}

/// <summary>The choice that applies, from <c>browser show --json</c>.</summary>
/// <param name="Install">An installation ID, or <c>system</c>.</param>
/// <param name="Profile">A directory key; null for the last used profile.</param>
public sealed record BrowserChoice(BrowserChoice.From Source, string Install, string? Profile = null, bool App = false)
{
    public enum From
    {
        /// <summary>The server's own choice.</summary>
        Server,
        /// <summary>The default choice.</summary>
        Default,
        /// <summary>Nothing chosen: the system's default browser.</summary>
        System,
    }

    public const string SystemInstall = "system";

    public static BrowserChoice SystemDefault { get; } = new(From.System, SystemInstall);

    public bool IsSystem => Install == SystemInstall;

    /// <summary>The profile it opens in, for the picker and the hidden-profile rules; null for the system's default browser.</summary>
    public ProfilePair? Pair => IsSystem ? null : new ProfilePair(Install, Profile ?? "");

    public static BrowserChoice? Parse(string text)
    {
        try
        {
            using var json = JsonDocument.Parse(text);
            var o = json.RootElement;
            if (o.ValueKind != JsonValueKind.Object) return null;
            if (!o.TryGetProperty("source", out var s) || s.ValueKind != JsonValueKind.String) return null;
            From? source = s.GetString() switch
            {
                "server" => From.Server,
                "default" => From.Default,
                "system" => From.System,
                _ => null,
            };
            if (source is not { } from) return null;
            if (!o.TryGetProperty("install", out var i) || i.ValueKind != JsonValueKind.String) return null;
            var install = i.GetString()!;
            if (install != SystemInstall && !BrowserNames.IsInstall(install)) return null;
            if (install == SystemInstall) return new BrowserChoice(from, install);
            var profile = o.TryGetProperty("profile", out var p) && p.ValueKind == JsonValueKind.String
                          && BrowserNames.IsDirectory(p.GetString()) ? p.GetString() : null;
            var app = o.TryGetProperty("app", out var a) && a.ValueKind == JsonValueKind.True;
            return new BrowserChoice(from, install, profile, app);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>What <c>browser open --json</c> did. It never contains the link.</summary>
public sealed record BrowserOpenResult(BrowserOpenResult.Outcome Opened, string? Reason = null)
{
    public enum Outcome { Chosen, System, Fallback, None }

    public static BrowserOpenResult? Parse(string text)
    {
        try
        {
            using var json = JsonDocument.Parse(text.Trim());
            var o = json.RootElement;
            if (o.ValueKind != JsonValueKind.Object || !o.TryGetProperty("opened", out var opened)
                || opened.ValueKind != JsonValueKind.String) return null;
            Outcome? outcome = opened.GetString() switch
            {
                "chosen" => Outcome.Chosen,
                "system" => Outcome.System,
                "fallback" => Outcome.Fallback,
                "none" => Outcome.None,
                _ => null,
            };
            if (outcome is not { } value) return null;
            var reason = o.TryGetProperty("reason", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null;
            return new BrowserOpenResult(value, reason);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Why the chosen browser was not used, for a notification.</summary>
    public static string Describe(string? reason) => reason switch
    {
        "install-unknown" => "the chosen browser is not one Varlatch knows",
        "install-missing" => "the chosen browser is not installed here",
        "install-managed" => "the chosen browser's data folder is set by a managed policy",
        "policy-unreadable" => "the chosen browser's managed policy could not be read",
        "profile-missing" => "the chosen profile is not there any more",
        "launch-failed" => "the chosen browser did not start",
        _ => "the chosen browser could not be used",
    };
}

/// <summary>Which choice <c>browser set</c>, <c>unset</c> and <c>show</c> act on.</summary>
public abstract record BrowserTarget
{
    public sealed record Server(string Url) : BrowserTarget;

    /// <summary>The default choice: release notes, and servers without a choice of their own.</summary>
    public sealed record Default : BrowserTarget;

    public static BrowserTarget DefaultChoice { get; } = new Default();

    public IReadOnlyList<string> Selector => this switch
    {
        Server s => ["--server", s.Url],
        _ => ["--default"],
    };
}

/// <summary>Which choice a link opens in.</summary>
public abstract record OpenTarget
{
    /// <summary>The server's choice: its dashboard, sign-in links, retries.</summary>
    public sealed record Server(string Url) : OpenTarget;

    /// <summary>The default choice: release notes.</summary>
    public sealed record Default : OpenTarget;

    /// <summary>The system's default browser, once ("Open in default browser").</summary>
    public sealed record SystemBrowser : OpenTarget;

    public static OpenTarget DefaultChoice { get; } = new Default();
    public static OpenTarget SystemDefault { get; } = new SystemBrowser();

    public IReadOnlyList<string> Selector => this switch
    {
        Server s => ["--server", s.Url],
        Default => ["--default"],
        _ => ["--system"],
    };
}

/// <summary>A row picked in the picker.</summary>
public abstract record BrowserPick
{
    /// <summary>A server follows the default again.</summary>
    public sealed record Inherit : BrowserPick;

    /// <summary>The system's default browser.</summary>
    public sealed record SystemDefault : BrowserPick;

    /// <summary>An installation, with a profile directory or (empty) its last used profile.</summary>
    public sealed record Profile(ProfilePair Pair) : BrowserPick;
}

/// <summary>
/// The <c>browser</c> arguments that store a pick, per ADR-0073 Amendment 2's
/// "Storing" rules. Null for a pick that does not apply to the target, or a
/// value the CLI would not store.
/// </summary>
public static class BrowserStoring
{
    /// <param name="own">
    /// The edited choice's own setting (a server's own choice, or the stored
    /// default), null when it has none. Picking another row keeps its
    /// <c>app</c> flag; one with no choice of its own stores no <c>--app</c>.
    /// </param>
    public static IReadOnlyList<string>? Arguments(BrowserPick pick, BrowserTarget target, BrowserChoice? own)
    {
        var keepApp = own is { IsSystem: false, App: true };
        return (pick, target) switch
        {
            (BrowserPick.Inherit, BrowserTarget.Server) => ["browser", "unset", .. target.Selector],
            (BrowserPick.Inherit, _) => null,
            (BrowserPick.SystemDefault, BrowserTarget.Server) => ["browser", "set", .. target.Selector, BrowserChoice.SystemInstall],
            // No default choice is the system's default browser.
            (BrowserPick.SystemDefault, _) => ["browser", "unset", "--default"],
            (BrowserPick.Profile p, _) => Set(p.Pair, target, keepApp),
            _ => null,
        };
    }

    /// <summary>
    /// The app-window switch: the same installation and profile, with or
    /// without <c>--app</c>. Null when the edited choice has no installation.
    /// </summary>
    public static IReadOnlyList<string>? AppArguments(bool on, BrowserTarget target, BrowserChoice? own) =>
        own?.Pair is { } pair ? Set(pair, target, on) : null;

    private static IReadOnlyList<string>? Set(ProfilePair pair, BrowserTarget target, bool app)
    {
        if (!BrowserNames.IsInstall(pair.Install) || (pair.Directory.Length > 0 && !BrowserNames.IsDirectory(pair.Directory)))
            return null;
        var args = new List<string> { "browser", "set" };
        args.AddRange(target.Selector);
        args.Add(pair.Install);
        if (pair.Directory.Length > 0) args.AddRange(["--profile", pair.Directory]);
        if (app) args.Add("--app");
        return args;
    }
}

/// <summary>
/// What the app knows about browser choices: the installations here, the
/// default choice, and each listed server's resolved choice.
/// </summary>
/// <param name="DefaultShown"><c>browser show --default</c>; null when unknown.</param>
/// <param name="Servers"><c>browser show --server &lt;url&gt;</c> per listed server.</param>
public sealed record BrowserState(IReadOnlyList<BrowserInstallation> Installations, BrowserChoice? DefaultShown,
                                  IReadOnlyDictionary<string, BrowserChoice> Servers)
{
    public static BrowserState Empty { get; } = new([], null, new Dictionary<string, BrowserChoice>());

    public bool Equals(BrowserState? other) =>
        other is not null && Installations.SequenceEqual(other.Installations) && DefaultShown == other.DefaultShown
        && Servers.Count == other.Servers.Count
        && Servers.All(e => other.Servers.TryGetValue(e.Key, out var c) && c == e.Value);

    public override int GetHashCode() => HashCode.Combine(Installations.Count, Servers.Count);

    /// <summary>The stored default, or null when there is none.</summary>
    public BrowserChoice? DefaultChoice => DefaultShown is { Source: BrowserChoice.From.Default } d ? d : null;

    /// <summary>A server's own choice, or null when it inherits.</summary>
    public BrowserChoice? OwnChoice(string server) =>
        Servers.TryGetValue(server, out var c) && c.Source == BrowserChoice.From.Server ? c : null;

    /// <summary>The edited choice's own setting.</summary>
    public BrowserChoice? Own(BrowserTarget target) => target switch
    {
        BrowserTarget.Server s => OwnChoice(s.Url),
        _ => DefaultChoice,
    };

    /// <summary>What a target's links open in: its own choice, else the default, else the system's default browser.</summary>
    public BrowserChoice Resolved(BrowserTarget target) => target switch
    {
        BrowserTarget.Server s when Servers.TryGetValue(s.Url, out var c) => c,
        _ => DefaultChoice ?? BrowserChoice.SystemDefault,
    };

    public BrowserProfile? Profile(ProfilePair pair) =>
        pair.Directory.Length == 0
            ? null
            : Installations.FirstOrDefault(i => i.Install == pair.Install)?.Profiles.FirstOrDefault(p => p.Directory == pair.Directory);

    /// <summary>The choices in use: the default and every listed server's own choice, once per pair. Never hidden.</summary>
    public IReadOnlyList<ProfilePair> InUse(IEnumerable<string> listed)
    {
        var result = new List<ProfilePair>();
        foreach (var choice in listed.Select(OwnChoice).Prepend(DefaultChoice))
            if (choice?.Pair is { } pair && !result.Contains(pair)) result.Add(pair);
        return result;
    }

    /// <summary>The browser, local name and account: tooltips and the inherited row.</summary>
    public string Text(BrowserChoice? choice)
    {
        if (choice?.Pair is not { } pair) return "System default";
        var browser = BrowserNames.DisplayName(pair.Install);
        if (pair.Directory.Length == 0) return browser + " · last used profile";
        if (Profile(pair) is not { } p) return browser + " · " + pair.Directory + " (not found here)";
        return string.Join(" · ", new[] { browser, p.LocalName, p.Account }.Where(s => s.Length > 0));
    }

    /// <summary>The avatar's tooltip.</summary>
    public string Tooltip(BrowserTarget target)
    {
        var c = Resolved(target);
        if (target is BrowserTarget.Default)
        {
            var text = "Default browser: " + Text(DefaultChoice);
            if (c.App) text += ", in an app window";
            return text + ". For release notes and servers without a choice of their own. Click to change.";
        }
        var opens = "Opens in " + Text(c);
        if (c.App) opens += ", in an app window";
        if (c.Source == BrowserChoice.From.Default) opens += " (the default)";
        return opens + ". Click to change.";
    }

    // The picker

    public sealed record Row(ProfilePair Pair, string Title, string Detail, bool Hidden);

    /// <summary>
    /// A picker row's text: the local name (else the account, else the
    /// directory), then the browser, the account and the directory key; for
    /// an installation without a profile, its name, ID and "last used profile".
    /// </summary>
    public Row RowFor(ProfilePair pair, bool hidden = false)
    {
        var browser = BrowserNames.DisplayName(pair.Install);
        if (pair.Directory.Length == 0) return new Row(pair, browser, pair.Install + " · last used profile", hidden);
        var p = Profile(pair);
        var name = p is null ? "" : p.LocalName.Length > 0 ? p.LocalName : p.Account;
        var detail = new List<string> { browser };
        if (p is { LocalName.Length: > 0, Account.Length: > 0 }) detail.Add(p.Account);
        detail.Add(p is null ? pair.Directory + " (not found here)" : pair.Directory);
        return new Row(pair, name.Length == 0 ? pair.Directory : name, string.Join(" · ", detail), hidden);
    }

    /// <summary>
    /// The full list: each installation's profiles, then its last used
    /// profile; hidden profiles only with <paramref name="showHidden"/>. The
    /// filter is a case-insensitive substring of the row's text or
    /// installation ID.
    /// </summary>
    public IReadOnlyList<Row> FullRows(string filter, IReadOnlySet<ProfilePair> hidden, bool showHidden)
    {
        var f = filter.Trim();
        var result = new List<Row>();
        foreach (var installation in Installations)
        {
            foreach (var p in installation.Profiles)
            {
                var pair = new ProfilePair(installation.Install, p.Directory);
                var isHidden = hidden.Contains(pair);
                if (isHidden && !showHidden) continue;
                Add(RowFor(pair, isHidden));
            }
            Add(RowFor(new ProfilePair(installation.Install, "")));
        }
        return result;

        void Add(Row row)
        {
            var text = row.Title + " " + row.Detail + " " + row.Pair.Install;
            if (f.Length == 0 || text.Contains(f, StringComparison.OrdinalIgnoreCase)) result.Add(row);
        }
    }

    /// <summary>How many listed profiles are hidden.</summary>
    public int HiddenCount(IReadOnlySet<ProfilePair> hidden) =>
        Installations.Sum(i => i.Profiles.Count(p => hidden.Contains(new ProfilePair(i.Install, p.Directory))));

    // Avatars

    /// <summary>
    /// The avatar for a choice: the system glyph, an installation's glyph
    /// with its first letter, or the profile's picture or coloured letter.
    /// </summary>
    public Avatar AvatarFor(BrowserChoice? choice) => choice?.Pair is { } pair ? AvatarFor(pair) : new Avatar.SystemGlyph();

    public Avatar AvatarFor(ProfilePair pair)
    {
        if (pair.Directory.Length == 0) return new Avatar.Installation(Avatar.FirstLetter(pair.Install));
        var p = Profile(pair);
        var letter = Avatar.FirstLetter(p is null ? "" : p.LocalName.Length > 0 ? p.LocalName : p.Account);
        return new Avatar.Profile(p?.Avatar, letter, p?.Color ?? Avatar.Neutral);
    }
}

/// <summary>How a choice is drawn. The app loads a picture only through <see cref="AvatarFile.Load"/>, and draws the letter when that fails.</summary>
public abstract record Avatar
{
    /// <summary>The system's default browser: a plain browser glyph.</summary>
    public sealed record SystemGlyph : Avatar;

    /// <summary>An installation without a profile: the glyph with its first letter.</summary>
    public sealed record Installation(string Letter) : Avatar;

    public sealed record Profile(string? Picture, string Letter, string Color) : Avatar;

    public const string Neutral = "#8a8a8a";

    private static readonly Regex ColorPattern = new(@"\A#[0-9a-fA-F]{6}\z", RegexOptions.CultureInvariant);

    /// <summary>The first letter, upper case; "?" for an empty name.</summary>
    public static string FirstLetter(string name)
    {
        var trimmed = name.Trim();
        if (trimmed.Length == 0) return "?";
        var first = trimmed.EnumerateRunes().First();
        return first.ToString().ToUpperInvariant();
    }

    /// <summary><c>#rrggbb</c> in lower case, or null.</summary>
    public static string? NormalizedColor(string text) => ColorPattern.IsMatch(text) ? text.ToLowerInvariant() : null;

    public static (double R, double G, double B)? Rgb(string hex)
    {
        if (NormalizedColor(hex) is not { } h) return null;
        var v = uint.Parse(h.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return (((v >> 16) & 0xff) / 255.0, ((v >> 8) & 0xff) / 255.0, (v & 0xff) / 255.0);
    }

    /// <summary>WCAG relative luminance.</summary>
    public static double Luminance(string hex)
    {
        if (Rgb(hex) is not { } c) return 0;
        static double Linear(double v) => v <= 0.03928 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
        return 0.2126 * Linear(c.R) + 0.7152 * Linear(c.G) + 0.0722 * Linear(c.B);
    }

    /// <summary>
    /// The letter is black or white, whichever contrasts more with the
    /// circle (WCAG contrast ratio); white on a tie. The same rule as the
    /// other Varlatch apps.
    /// </summary>
    public static bool LetterIsWhite(string hex)
    {
        var l = Luminance(hex);
        return 1.05 / (l + 0.05) >= (l + 0.05) / 0.05;
    }
}
