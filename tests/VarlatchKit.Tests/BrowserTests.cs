namespace VarlatchKit.Tests;

public class BrowserListTests
{
    [Fact]
    public void Parses()
    {
        var list = BrowserList.Parse("""
            {"version":1,"installations":[
              {"install":"chrome","profiles":[
                {"directory":"Default","localName":"Personal","account":"","color":"#251F07"},
                {"directory":"Profile 1","localName":"Work","account":"you@example.com","avatar":"AVATAR","color":"#172030"}]},
              {"install":"chromium","profiles":[]}]}
            """.Replace("AVATAR", Avatars.Path().Replace("\\", "\\\\")));
        Assert.NotNull(list);
        Assert.Equal(["chrome", "chromium"], list.Select(i => i.Install));
        var chrome = list[0].Profiles;
        Assert.Equal(new BrowserProfile("Default", "Personal", "", null, "#251f07"), chrome[0]);
        Assert.Equal(Avatars.Path(), chrome[1].Avatar);
        Assert.Equal("you@example.com", chrome[1].Account);
        Assert.Empty(list[1].Profiles);
    }

    [Fact]
    public void KeepsOnlyWhatTheCliAllows()
    {
        var list = BrowserList.Parse("""
            {"version":1,"installations":[
              {"install":"Chrome","profiles":[{"directory":"Default"}]},
              {"install":"../chrome","profiles":[{"directory":"Default"}]},
              {"install":"--app","profiles":[]},
              {"install":7,"profiles":[]},
              "chrome",
              {"install":"edge","profiles":[
                {"directory":"Guest Profile","localName":"Guest"},
                {"directory":"System Profile"},
                {"directory":"Profile 0"},
                {"directory":"Profile 10000"},
                {"directory":"Profile 1\\..\\..\\x"},
                {"directory":"..\\Default"},
                {"directory":"Default\n"},
                {"directory":5},
                {"directory":"Profile 2","localName":"A\u202Eevil\u0007\u0000 name","account":["x"],
                 "avatar":"\\\\server\\share\\Google Profile Picture.png","color":"red"},
                {"directory":"Profile 2","localName":"Duplicate"},
                {"directory":"Profile 3","avatar":"C:\\x\\other.png","color":"#12345"},
                {"directory":"Profile 4","avatar":"relative\\Google Profile Picture.png","color":"#1234567"},
                {"directory":"Profile 5","avatar":"C:\\x\\Google Profile Picture.png:stream"},
                {"directory":"Profile 6","localName":"LONG"}]},
              {"install":"edge","profiles":[{"directory":"Default"}]}]}
            """.Replace("LONG", new string('n', 1000)));
        Assert.NotNull(list);
        var edge = Assert.Single(list);
        Assert.Equal("edge", edge.Install);
        Assert.Equal(["Profile 2", "Profile 3", "Profile 4", "Profile 5", "Profile 6"], edge.Profiles.Select(p => p.Directory));
        // Bidirectional overrides and control characters are dropped; the
        // name stays plain text.
        Assert.Equal("Aevil name", edge.Profiles[0].LocalName);
        Assert.Equal("", edge.Profiles[0].Account);
        Assert.All(edge.Profiles, p => Assert.Null(p.Avatar));
        Assert.All(edge.Profiles, p => Assert.Null(p.Color));
        Assert.Equal(BrowserList.MaxText, edge.Profiles[4].LocalName.Length);
    }

    [Fact]
    public void NotAnObject()
    {
        Assert.Null(BrowserList.Parse("not json"));
        Assert.Null(BrowserList.Parse("[]"));
        Assert.Null(BrowserList.Parse(""));
        Assert.Empty(BrowserList.Parse("{\"version\":1}")!);
        Assert.Empty(BrowserList.Parse("{\"installations\":{}}")!);
    }

    [Fact]
    public void Show()
    {
        Assert.Equal(new BrowserChoice(BrowserChoice.From.Server, "chrome", "Profile 1", true),
                     BrowserChoice.Parse("""{"version":1,"source":"server","install":"chrome","profile":"Profile 1","app":true}"""));
        Assert.Equal(new BrowserChoice(BrowserChoice.From.Default, "brave"),
                     BrowserChoice.Parse("""{"version":1,"source":"default","install":"brave","app":false}"""));
        Assert.Equal(BrowserChoice.SystemDefault, BrowserChoice.Parse("""{"version":1,"source":"system","install":"system"}"""));
        // A system choice never carries a profile or app mode.
        Assert.Equal(new BrowserChoice(BrowserChoice.From.Server, "system"),
                     BrowserChoice.Parse("""{"source":"server","install":"system","profile":"Default","app":true}"""));
        // A profile the CLI would not give is dropped; an unknown source or install refuses the whole.
        Assert.Null(BrowserChoice.Parse("""{"source":"server","install":"chrome","profile":"../x"}""")!.Profile);
        Assert.Null(BrowserChoice.Parse("""{"source":"elsewhere","install":"chrome"}"""));
        Assert.Null(BrowserChoice.Parse("""{"source":"server","install":"--app"}"""));
        Assert.Null(BrowserChoice.Parse("""{"source":"server"}"""));
        Assert.Null(BrowserChoice.Parse("nope"));
    }

    [Fact]
    public void OpenResult()
    {
        Assert.Equal(new BrowserOpenResult(BrowserOpenResult.Outcome.Chosen),
                     BrowserOpenResult.Parse("""{ "version": 1, "opened": "chosen", "install": "chrome", "profile": "Profile 1", "app": true }"""));
        Assert.Equal(new BrowserOpenResult(BrowserOpenResult.Outcome.Fallback, "profile-missing"),
                     BrowserOpenResult.Parse("""  { "version": 1, "opened": "fallback", "reason": "profile-missing" }  """ + "\n"));
        Assert.Equal(BrowserOpenResult.Outcome.None, BrowserOpenResult.Parse("""{"opened":"none","reason":"system-opener-failed"}""")!.Opened);
        Assert.Null(BrowserOpenResult.Parse("""{"opened":"maybe"}"""));
        Assert.Null(BrowserOpenResult.Parse(""));
        Assert.Equal("the chosen profile is not there any more", BrowserOpenResult.Describe("profile-missing"));
        Assert.Equal("the chosen browser could not be used", BrowserOpenResult.Describe("<script>"));
    }

    [Fact]
    public void HelpDetection()
    {
        Assert.True(BrowserController.HelpHasBrowserOpen(
            "Usage:\r\n  varlatch browser open (--server <url> | --default | --system) (<url> | --url-stdin) [--json]\r\n"));
        Assert.False(BrowserController.HelpHasBrowserOpen("Usage: varlatch <command> [options]"));
        // Both on one line, as the CLI prints it.
        Assert.False(BrowserController.HelpHasBrowserOpen("varlatch browser open <url>\n--url-stdin"));
    }
}

public class BrowserStoringTests
{
    private static readonly BrowserTarget Server = new BrowserTarget.Server("https://vl.example.com");
    private static readonly BrowserTarget Default = BrowserTarget.DefaultChoice;

    [Fact]
    public void ServerChoice()
    {
        Assert.Equal(["browser", "unset", "--server", "https://vl.example.com"],
                     BrowserStoring.Arguments(new BrowserPick.Inherit(), Server, own: null));
        Assert.Equal(["browser", "set", "--server", "https://vl.example.com", "system"],
                     BrowserStoring.Arguments(new BrowserPick.SystemDefault(), Server, own: null));
        Assert.Equal(["browser", "set", "--server", "https://vl.example.com", "chrome", "--profile", "Profile 1"],
                     BrowserStoring.Arguments(new BrowserPick.Profile(new("chrome", "Profile 1")), Server, own: null));
        // Picking another row keeps the edited choice's own app flag.
        var own = new BrowserChoice(BrowserChoice.From.Server, "edge", "Default", App: true);
        Assert.Equal(["browser", "set", "--server", "https://vl.example.com", "chrome", "--profile", "Profile 1", "--app"],
                     BrowserStoring.Arguments(new BrowserPick.Profile(new("chrome", "Profile 1")), Server, own));
        // An installation without a profile: its last used profile.
        Assert.Equal(["browser", "set", "--server", "https://vl.example.com", "brave", "--app"],
                     BrowserStoring.Arguments(new BrowserPick.Profile(new("brave", "")), Server, own));
    }

    [Fact]
    public void DefaultChoice()
    {
        Assert.Null(BrowserStoring.Arguments(new BrowserPick.Inherit(), Default, own: null));
        Assert.Equal(["browser", "unset", "--default"], BrowserStoring.Arguments(new BrowserPick.SystemDefault(), Default, own: null));
        Assert.Equal(["browser", "set", "--default", "chromium", "--profile", "Default"],
                     BrowserStoring.Arguments(new BrowserPick.Profile(new("chromium", "Default")), Default, own: null));
    }

    [Fact]
    public void AppWindowSwitch()
    {
        var own = new BrowserChoice(BrowserChoice.From.Server, "chrome", "Profile 2");
        Assert.Equal(["browser", "set", "--server", "https://vl.example.com", "chrome", "--profile", "Profile 2", "--app"],
                     BrowserStoring.AppArguments(true, Server, own));
        Assert.Equal(["browser", "set", "--default", "chrome"],
                     BrowserStoring.AppArguments(false, Default, new BrowserChoice(BrowserChoice.From.Default, "chrome", null, true)));
        // Not for "Inherit default" or "System default".
        Assert.Null(BrowserStoring.AppArguments(true, Server, own: null));
        Assert.Null(BrowserStoring.AppArguments(true, Server, new BrowserChoice(BrowserChoice.From.Server, "system")));
    }

    [Fact]
    public void RefusesValuesTheCliWouldNotStore()
    {
        foreach (var pair in new ProfilePair[] { new("chrome", "--app"), new("--profile", "Default"), new("chrome", "Profile 1 --app"),
                                                 new("chrome", "..\\Default"), new("Chrome", "Default"), new("", "Default") })
        {
            Assert.Null(BrowserStoring.Arguments(new BrowserPick.Profile(pair), Server, own: null));
        }
        // A server address with shell characters stays one argument.
        var odd = new BrowserTarget.Server("https://vl.example.com/a b;$(x)&|\"");
        Assert.Equal(["browser", "unset", "--server", "https://vl.example.com/a b;$(x)&|\""],
                     BrowserStoring.Arguments(new BrowserPick.Inherit(), odd, own: null));
    }
}

public class BrowserStateTests
{
    private static BrowserState State()
    {
        var list = BrowserList.Parse("""
            {"version":1,"installations":[
              {"install":"chrome","profiles":[
                {"directory":"Default","localName":"Personal","account":""},
                {"directory":"Profile 1","localName":"example.com","account":"you@example.com","color":"#ffffff"},
                {"directory":"Profile 2","localName":"","account":"ops@example.com","color":"#000000"}]},
              {"install":"edge","profiles":[{"directory":"Default","localName":"Edge person"}]}]}
            """)!;
        return new BrowserState(list, new BrowserChoice(BrowserChoice.From.Default, "chrome", "Profile 1"),
            new Dictionary<string, BrowserChoice>
            {
                ["https://a.example.com"] = new(BrowserChoice.From.Server, "chrome", "Profile 2", true),
                ["https://b.example.com"] = new(BrowserChoice.From.Default, "chrome", "Profile 1"),
                ["https://c.example.com"] = new(BrowserChoice.From.Server, "system"),
                ["https://d.example.com"] = new(BrowserChoice.From.Server, "chrome", "Profile 1"),
                ["https://e.example.com"] = new(BrowserChoice.From.Server, "edge", null),
            });
    }

    [Fact]
    public void ResolvedAndOwn()
    {
        var s = State();
        Assert.Equal("Profile 2", s.Resolved(new BrowserTarget.Server("https://a.example.com")).Profile);
        Assert.Null(s.OwnChoice("https://b.example.com"));
        Assert.Equal("Profile 1", s.Resolved(new BrowserTarget.Server("https://b.example.com")).Profile);
        Assert.True(s.Resolved(new BrowserTarget.Server("https://c.example.com")).IsSystem);
        // Unknown: the default.
        Assert.Equal("Profile 1", s.Resolved(new BrowserTarget.Server("https://z.example.com")).Profile);
        Assert.Equal(s.DefaultChoice, s.Own(BrowserTarget.DefaultChoice));
        var empty = BrowserState.Empty;
        Assert.True(empty.Resolved(BrowserTarget.DefaultChoice).IsSystem);
    }

    [Fact]
    public void InUseIsDeduplicatedOnThePair()
    {
        var s = State();
        Assert.Equal([new ProfilePair("chrome", "Profile 1"), new ProfilePair("chrome", "Profile 2"), new ProfilePair("edge", "")],
                     s.InUse(["https://a.example.com", "https://b.example.com", "https://c.example.com", "https://d.example.com",
                              "https://e.example.com"]));
    }

    [Fact]
    public void Rows()
    {
        var s = State();
        Assert.Equal(new BrowserState.Row(new("chrome", "Profile 1"), "example.com", "Chrome · you@example.com · Profile 1", false),
                     s.RowFor(new("chrome", "Profile 1")));
        Assert.Equal("ops@example.com", s.RowFor(new("chrome", "Profile 2")).Title);
        Assert.Equal(new BrowserState.Row(new("edge", ""), "Edge", "edge · last used profile", false), s.RowFor(new("edge", "")));
        Assert.Equal("Chrome · Profile 7 (not found here)", s.RowFor(new("chrome", "Profile 7")).Detail);
        Assert.Equal("Opens in Chrome · ops@example.com, in an app window. Click to change.",
                     s.Tooltip(new BrowserTarget.Server("https://a.example.com")));
        Assert.Equal("Opens in Chrome · example.com · you@example.com (the default). Click to change.",
                     s.Tooltip(new BrowserTarget.Server("https://b.example.com")));
    }

    [Fact]
    public void FullListFilterAndHidden()
    {
        var s = State();
        var hidden = new HiddenProfiles([new("chrome", "Default")]).Pairs;
        Assert.Equal(["Profile 1", "Profile 2", "", "Default", ""],
                     s.FullRows("", hidden, showHidden: false).Select(r => r.Pair.Directory));
        var all = s.FullRows("", hidden, showHidden: true);
        Assert.True(all[0].Hidden);
        Assert.Equal(1, s.HiddenCount(hidden));
        Assert.Equal([new ProfilePair("chrome", "Profile 2")], s.FullRows("OPS@", hidden, false).Select(r => r.Pair));
        // The installation ID matches too, and the last used profile row.
        Assert.Equal([new ProfilePair("edge", "Default"), new ProfilePair("edge", "")], s.FullRows("edge", hidden, false).Select(r => r.Pair));
        Assert.Empty(s.FullRows("Personal", hidden, false));
    }

    [Fact]
    public void Avatars()
    {
        var s = State();
        Assert.Equal(new Avatar.SystemGlyph(), s.AvatarFor((BrowserChoice?)null));
        Assert.Equal(new Avatar.SystemGlyph(), s.AvatarFor(BrowserChoice.SystemDefault));
        Assert.Equal(new Avatar.Installation("E"), s.AvatarFor(new ProfilePair("edge", "")));
        Assert.Equal(new Avatar.Profile(null, "E", "#ffffff"), s.AvatarFor(new ProfilePair("chrome", "Profile 1")));
        // No local name: the account's letter.
        Assert.Equal(new Avatar.Profile(null, "O", "#000000"), s.AvatarFor(new ProfilePair("chrome", "Profile 2")));
        // No colour: neutral grey.
        Assert.Equal(new Avatar.Profile(null, "P", Avatar.Neutral), s.AvatarFor(new ProfilePair("chrome", "Default")));
        Assert.Equal(new Avatar.Profile(null, "?", Avatar.Neutral), s.AvatarFor(new ProfilePair("chrome", "Profile 9")));
    }

    [Fact]
    public void LetterContrast()
    {
        Assert.False(Avatar.LetterIsWhite("#ffffff"));
        Assert.True(Avatar.LetterIsWhite("#000000"));
        Assert.False(Avatar.LetterIsWhite("#ffeb3b"));
        Assert.True(Avatar.LetterIsWhite("#0b57d0"));
        // Chrome's blue is light enough for black.
        Assert.False(Avatar.LetterIsWhite("#1a73e8"));
        // Mid grey: black contrasts more (WCAG).
        Assert.False(Avatar.LetterIsWhite(Avatar.Neutral));
        Assert.Equal(1.0, Avatar.Luminance("#ffffff"), 5);
        Assert.Equal(0.0, Avatar.Luminance("#000000"), 5);
        Assert.Equal("É", Avatar.FirstLetter("  éva"));
        Assert.Equal("?", Avatar.FirstLetter(" "));
    }
}

public class HiddenProfilesTests
{
    private static BrowserInstallation Install(string id, params string[] directories) =>
        new(id, directories.Select(d => new BrowserProfile(d)).ToList());

    [Fact]
    public void DropsOnlyAfterAListThatHasTheInstallationWithOtherProfiles()
    {
        var hidden = new HiddenProfiles([new("chrome", "Profile 1"), new("chrome", "Profile 2"), new("edge", "Default")]);
        // Chrome is listed without Profile 2: that one goes. Edge is not
        // listed at all: kept.
        Assert.Equal(new HiddenProfiles([new("chrome", "Profile 1"), new("edge", "Default")]),
                     hidden.Prune([Install("chrome", "Default", "Profile 1")]));
        // An empty profile list changes nothing.
        Assert.Equal(hidden, hidden.Prune([Install("chrome"), Install("edge")]));
        Assert.Equal(hidden, hidden.Prune([]));
    }

    [Fact]
    public void StoredAsPairsOnly()
    {
        var path = Path.Combine(TestDirectory.Path("hidden"), "hidden-profiles.json");
        var hidden = new HiddenProfiles().Hide(new("edge", "Default")).Hide(new("chrome", "Profile 3"))
                                         .Hide(new("chrome", "C:\\Users\\x")).Hide(new("..", "Default"));
        hidden.Save(path);
        Assert.Equal("""[{"install":"chrome","directory":"Profile 3"},{"install":"edge","directory":"Default"}]""",
                     File.ReadAllText(path).Trim());
        Assert.Equal(hidden, HiddenProfiles.Load(path));
        Assert.Equal(new HiddenProfiles([new("chrome", "Profile 3")]), HiddenProfiles.Load(path).Unhide(new("edge", "Default")));

        File.WriteAllText(path, """[{"install":"chrome","directory":"..\\x"},null,{"install":5},{"install":"brave","directory":"Profile 9"}]""");
        Assert.Equal(new HiddenProfiles([new("brave", "Profile 9")]), HiddenProfiles.Load(path));
        File.WriteAllText(path, "{");
        Assert.Empty(HiddenProfiles.Load(path).Pairs);
        Assert.Empty(HiddenProfiles.Load(path + ".missing").Pairs);
    }
}

/// <summary>Pictures in a throwaway profile directory.</summary>
internal static class Avatars
{
    private static readonly string Root = TestDirectory.Path("avatars");

    public static string Path(string name = AvatarFile.Name, string profile = "Profile 1") =>
        System.IO.Path.Combine(Root, profile, name);

    /// <summary>The PNG signature and some bytes.</summary>
    public static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4];

    public static string Write(byte[] bytes, string name = AvatarFile.Name, string profile = "Profile 1")
    {
        var path = Path(name, profile);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        return path;
    }
}

public class AvatarFileTests
{
    [Fact]
    public void LoadsARegularFile()
    {
        var path = Avatars.Write(Avatars.Png);
        Assert.Equal(Avatars.Png, AvatarFile.Load(path));
        var largest = Avatars.Write(new byte[AvatarFile.MaxBytes], profile: "Profile 2");
        Assert.Equal(AvatarFile.MaxBytes, AvatarFile.Load(largest)!.Length);
    }

    [Fact]
    public void LoadsEdgesPicture()
    {
        var path = Avatars.Write(Avatars.Png, name: "Edge Profile Picture.png", profile: "Profile 8");
        Assert.Equal(Avatars.Png, AvatarFile.Load(path));
    }

    [Fact]
    public void RefusesEverythingElse()
    {
        Assert.Null(AvatarFile.Load(Avatars.Write(Avatars.Png, name: "Other.png")));
        Assert.Null(AvatarFile.Load(Avatars.Write(Avatars.Png, name: "google profile picture.png", profile: "Profile 3")));
        Assert.Null(AvatarFile.Load(Avatars.Write(new byte[AvatarFile.MaxBytes + 1], profile: "Profile 4")));
        Assert.Null(AvatarFile.Load(Avatars.Write([], profile: "Profile 5")));
        Assert.Null(AvatarFile.Load(Avatars.Path(profile: "Profile 6")));
        var directory = Avatars.Path(profile: "Profile 7");
        Directory.CreateDirectory(directory);
        Assert.Null(AvatarFile.Load(directory));
        Assert.Null(AvatarFile.Load("Google Profile Picture.png"));
        Assert.Null(AvatarFile.Load("\\\\server\\share\\Google Profile Picture.png"));
        Assert.Null(AvatarFile.Load(Avatars.Write(Avatars.Png) + "\n"));
    }

    [Fact]
    public void RefusesALink()
    {
        var target = Avatars.Write(Avatars.Png, name: "target.png", profile: "Profile 8");
        var link = Avatars.Path(profile: "Profile 8");
        try
        {
            File.CreateSymbolicLink(link, target);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Assert.Skip("this user cannot make symbolic links here");
        }
        Assert.Null(AvatarFile.Load(link));
    }
}

public class BrowserControllerTests
{
    private readonly FakeCli fake = new();
    private readonly List<string> systemOpened = [];
    private readonly List<(string Message, bool Error)> notices = [];

    private static readonly ReleaseVersion Version = new(0, 60, 0);

    private BrowserController Controller(string? state = null)
    {
        var invocation = fake.Invocation();
        var controller = new BrowserController(() => invocation, link => systemOpened.Add(link), state);
        controller.Notice += (message, error) => notices.Add((message, error));
        return controller;
    }

    private const string Link = "https://vl.example.com/enroll?callback=http%3A%2F%2F127.0.0.1%3A49152%2F&nonce=abc#frag";

    [Fact]
    public async Task ACliWithoutBrowserOpensAsBefore()
    {
        fake.Set(new() { ["FAKE_NO_BROWSER"] = "1" });
        var controller = Controller();
        await controller.CheckCapabilityAsync(Version);
        Assert.False(controller.Capable);
        Assert.Equal(OpenOutcome.SystemOpener, await controller.OpenAsync(Link, new OpenTarget.Server("https://vl.example.com")));
        Assert.Equal([Link], systemOpened);
        Assert.Equal(["cli help browser"], fake.Calls);
        // Not even a refresh asks it anything else.
        await controller.RefreshAsync(["https://vl.example.com"]);
        Assert.Equal(["cli help browser"], fake.Calls);
    }

    [Fact]
    public async Task NoCliVersionHidesTheChoice()
    {
        var controller = Controller();
        await controller.CheckCapabilityAsync(Version);
        Assert.True(controller.Capable);
        await controller.CheckCapabilityAsync(null);
        Assert.False(controller.Capable);
        Assert.Equal(BrowserState.Empty, controller.State);
    }

    [Fact]
    public async Task AsksOncePerVersion()
    {
        var controller = Controller();
        await controller.CheckCapabilityAsync(Version);
        await controller.CheckCapabilityAsync(Version);
        await Task.WhenAll(controller.CheckCapabilityAsync(new ReleaseVersion(0, 61, 0)),
                           controller.CheckCapabilityAsync(new ReleaseVersion(0, 61, 0)));
        Assert.Equal(["cli help browser", "cli help browser"], fake.Calls);
        Assert.True(controller.Capable);
    }

    [Fact]
    public async Task ReadsTheChoices()
    {
        fake.SetBrowserList("""{"version":1,"installations":[{"install":"chrome","profiles":[{"directory":"Profile 1","localName":"Work"}]}]}""");
        var controller = Controller();
        await controller.CheckCapabilityAsync(Version);
        await controller.RefreshAsync(["https://vl.example.com"]);
        Assert.Equal("Work", Assert.Single(Assert.Single(controller.State.Installations).Profiles).LocalName);
        Assert.Null(controller.State.DefaultChoice);
        Assert.True(controller.State.Resolved(new BrowserTarget.Server("https://vl.example.com")).IsSystem);
        Assert.Contains("cli browser show --server https://vl.example.com --json", fake.Calls);
        Assert.Contains("cli browser show --default --json", fake.Calls);
        Assert.Contains("cli browser list --json", fake.Calls);
    }

    [Fact]
    public async Task StoresWithSetAndUnset()
    {
        const string server = "https://vl.example.com";
        var target = new BrowserTarget.Server(server);
        var controller = Controller();
        await controller.CheckCapabilityAsync(Version);
        await controller.RefreshAsync([server]);

        await controller.ChooseAsync(new BrowserPick.Profile(new("chrome", "Profile 1")), target);
        Assert.Equal(new BrowserChoice(BrowserChoice.From.Server, "chrome", "Profile 1"), controller.State.OwnChoice(server));
        await controller.SetAppAsync(true, target);
        Assert.True(controller.State.OwnChoice(server)!.App);
        // Another profile keeps the app flag.
        await controller.ChooseAsync(new BrowserPick.Profile(new("edge", "")), target);
        Assert.Equal(new BrowserChoice(BrowserChoice.From.Server, "edge", null, true), controller.State.OwnChoice(server));
        await controller.ChooseAsync(new BrowserPick.SystemDefault(), target);
        Assert.True(controller.State.OwnChoice(server)!.IsSystem);
        await controller.ChooseAsync(new BrowserPick.Inherit(), target);
        Assert.Null(controller.State.OwnChoice(server));

        await controller.ChooseAsync(new BrowserPick.Profile(new("brave", "Default")), BrowserTarget.DefaultChoice);
        Assert.Equal("brave", controller.State.DefaultChoice!.Install);
        await controller.ChooseAsync(new BrowserPick.SystemDefault(), BrowserTarget.DefaultChoice);
        Assert.Null(controller.State.DefaultChoice);

        // Exactly these argument vectors, in order.
        Assert.Equal([
            $"cli browser set --server {server} chrome --profile Profile 1",
            $"cli browser set --server {server} chrome --profile Profile 1 --app",
            $"cli browser set --server {server} edge --app",
            $"cli browser set --server {server} system",
            $"cli browser unset --server {server}",
            "cli browser set --default brave --profile Default",
            "cli browser unset --default",
        ], fake.Calls.Where(c => c.StartsWith("cli browser set") || c.StartsWith("cli browser unset")));
        Assert.Empty(notices);
    }

    [Fact]
    public async Task ARefusedChangeIsReported()
    {
        fake.Set(new() { ["FAKE_SET_FAIL"] = "1" });
        var controller = Controller();
        await controller.CheckCapabilityAsync(Version);
        await controller.ChooseAsync(new BrowserPick.SystemDefault(), new BrowserTarget.Server("https://vl.example.com"));
        var (message, error) = Assert.Single(notices);
        Assert.True(error);
        Assert.Equal("Could not change the browser: varlatch browser set: not inside agent-safe run r1", message);
        Assert.False(controller.Storing);
    }

    [Fact]
    public async Task TheLinkGoesOnStandardInputOnly()
    {
        var controller = Controller();
        await controller.CheckCapabilityAsync(Version);
        Assert.Equal(OpenOutcome.Opened, await controller.OpenAsync(Link, new OpenTarget.Server("https://vl.example.com")));
        Assert.Equal(Link + "\n", fake.OpenedStdin);
        Assert.Equal("cli browser open --server https://vl.example.com --url-stdin --json", fake.Calls[^1]);
        Assert.DoesNotContain(fake.Calls, c => c.Contains("enroll") || c.Contains("nonce"));
        Assert.Empty(systemOpened);

        Assert.Equal(OpenOutcome.Opened, await controller.OpenAsync("https://github.com/varlatch/varlatch/releases/tag/v0.60.0", OpenTarget.DefaultChoice));
        Assert.Equal("cli browser open --default --url-stdin --json", fake.Calls[^1]);
        Assert.Equal(OpenOutcome.Opened, await controller.OpenAsync(Link, OpenTarget.SystemDefault));
        Assert.Equal("cli browser open --system --url-stdin --json", fake.Calls[^1]);
        Assert.Empty(notices);
    }

    [Fact]
    public async Task RefusesWhatIsNotAWebLink()
    {
        var controller = Controller();
        await controller.CheckCapabilityAsync(Version);
        foreach (var link in new[] { "file:///C:/x", "ms-settings:taskbar", "javascript:alert(1)", "vl.example.com",
                                     "https://vl.example.com/\nhttps://evil.example.com", "" })
        {
            Assert.Equal(OpenOutcome.Refused, await controller.OpenAsync(link, OpenTarget.DefaultChoice));
        }
        Assert.Equal(["cli help browser"], fake.Calls);
        Assert.Empty(systemOpened);
    }

    [Fact]
    public async Task Fallbacks()
    {
        var controller = Controller();
        await controller.CheckCapabilityAsync(Version);
        var server = new OpenTarget.Server("https://vl.example.com");

        fake.SetOpenResult("""{"version":1,"opened":"fallback","reason":"profile-missing"}""");
        Assert.Equal(OpenOutcome.Fallback, await controller.OpenAsync(Link, server));
        Assert.Equal(("Opened in the default browser instead: the chosen profile is not there any more. " +
                      "Choose again from the server's picture in the Varlatch panel.", false), notices[^1]);

        fake.SetOpenResult("""{"version":1,"opened":"none","reason":"system-opener-failed"}""");
        Assert.Equal(OpenOutcome.Failed, await controller.OpenAsync(Link, server));
        Assert.True(notices[^1].Error);

        // No answer: the app's own opener, as before.
        fake.SetOpenResult("garbage");
        Assert.Equal(OpenOutcome.SystemOpener, await controller.OpenAsync(Link, server));
        Assert.Equal([Link], systemOpened);
        // No notice ever holds the link.
        Assert.DoesNotContain(notices, n => n.Message.Contains("enroll") || n.Message.Contains("example.com"));
    }

    [Fact]
    public async Task HiddenPairsFollowOnlyASucceededList()
    {
        var state = TestDirectory.Path("state");
        Directory.CreateDirectory(state);
        var controller = Controller(state);
        controller.Hide(new("chrome", "Profile 1"));
        controller.Hide(new("chrome", "Profile 2"));
        await controller.CheckCapabilityAsync(Version);

        // A failed list changes nothing.
        fake.Set(new() { ["FAKE_LIST_RC"] = "1" });
        await controller.RefreshAsync([]);
        Assert.Equal(2, controller.Hidden.Pairs.Count);
        // Unreadable output neither.
        fake.Set(new());
        fake.SetBrowserList("not json");
        await controller.RefreshAsync([]);
        Assert.Equal(2, controller.Hidden.Pairs.Count);
        // Chrome listed without Profile 2: that pair goes, and the file follows.
        fake.SetBrowserList("""{"version":1,"installations":[{"install":"chrome","profiles":[{"directory":"Profile 1"}]}]}""");
        await controller.RefreshAsync([]);
        Assert.Equal([new ProfilePair("chrome", "Profile 1")], controller.Hidden.Pairs);
        Assert.Equal(controller.Hidden, HiddenProfiles.Load(Path.Combine(state, "hidden-profiles.json")));
        Assert.Equal(controller.Hidden, Controller(state).Hidden);
    }
}

public class CliProcessInputTests
{
    private readonly FakeCli fake = new();

    private string Node => new CliLocator(fake.System()).FindNode() ?? throw new InvalidOperationException("node.exe not found");

    private const string Echo = "let s='';process.stdin.on('data',d=>s+=d);process.stdin.on('end',()=>process.stdout.write('['+s+']'))";

    [Fact]
    public async Task WritesTheInputThenClosesIt()
    {
        var result = await CliProcess.RunAsync(Node, ["-e", Echo], fake.System().Environment, TimeSpan.FromSeconds(10),
                                               input: "https://vl.example.com/x?é=1\n");
        Assert.Equal("[https://vl.example.com/x?é=1\n]", result.Stdout);
        Assert.True(result.Succeeded);
    }

    [Fact]
    public async Task WithoutInputStandardInputIsClosedAtOnce()
    {
        var result = await CliProcess.RunAsync(Node, ["-e", Echo], fake.System().Environment, TimeSpan.FromSeconds(10));
        Assert.Equal("[]", result.Stdout);
    }

    [Fact]
    public async Task ACliThatDoesNotReadItStillEnds()
    {
        var result = await CliProcess.RunAsync(Node, ["-e", "process.exit(4)"], fake.System().Environment, TimeSpan.FromSeconds(10),
                                               input: new string('x', 1 << 20));
        Assert.Equal(4, result.ExitCode);
        Assert.False(result.TimedOut);
    }
}

public class JobObjectTests
{
    [Fact]
    public void LetsTheBrowserBreakAway()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("job objects are Windows only");
        // Ends everything with the app, and lets a process the CLI starts
        // with CREATE_BREAKAWAY_FROM_JOB (the browser) outlive it.
        Assert.Equal(0x2000u | 0x0800u, JobObject.Shared.QueryLimits());
    }
}
