using System.Globalization;
using System.Text.Json;

namespace VarlatchKit.Tests;

/// <summary>
/// <c>tests/fake-varlatch.cjs</c> in a throwaway directory: the status it
/// reports, how its sign-ins end, and what it was asked.
/// </summary>
public sealed class FakeCli
{
    public static string ScriptPath { get; } = Path.Combine(AppContext.BaseDirectory, "fake-varlatch.cjs");

    public string Dir { get; }

    public FakeCli()
    {
        Dir = TestDirectory.Path("fake");
        Directory.CreateDirectory(Dir);
    }

    /// <summary>
    /// This machine's PATH (to find node.exe), with the fake's directory as
    /// home and nothing installed under its own LocalAppData.
    /// </summary>
    public SystemContext System(Func<string, bool>? fileExists = null)
    {
        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Collections.DictionaryEntry e in Environment.GetEnvironmentVariables())
            environment[(string)e.Key] = (string?)e.Value ?? "";
        environment["FAKE_VARLATCH_DIR"] = Dir;
        environment["USERPROFILE"] = Dir;
        environment.Remove("VARLATCH_NO_BROWSER");
        var path = PathDirectories.Merge(Environment.GetEnvironmentVariable("PATH"));
        return new SystemContext(environment, () => path, Path.Combine(Dir, "Local"), Path.Combine(Dir, "ProgramFiles"),
                                 fileExists ?? File.Exists);
    }

    public CliInvocation Invocation()
    {
        var locator = new CliLocator(System(), ScriptPath);
        var found = Assert.IsType<CliResolution.Found>(locator.Resolve());
        return new CliInvocation(found.Command, locator.Environment(found.Command));
    }

    public void SetStatus(string json) => File.WriteAllText(Path.Combine(Dir, "status.json"), json);

    /// <summary>Status JSON written to <c>status.json</c> when <c>whoami</c> settles a pending request.</summary>
    public void SetWhoamiSettleStatus(string json) => File.WriteAllText(Path.Combine(Dir, "whoami-settle-status.json"), json);

    public void SetProbe(string json) => File.WriteAllText(Path.Combine(Dir, "probe.json"), json);

    /// <summary>Variables the fake reads on every call, such as FAKE_LOGIN_RC.</summary>
    public void Set(Dictionary<string, string> variables) =>
        File.WriteAllText(Path.Combine(Dir, "fake.json"), JsonSerializer.Serialize(variables));

    /// <summary>Releases a fake-CLI gate file (such as <c>FAKE_STATUS_GATE</c>) so blocked commands continue.</summary>
    public void ReleaseGate(string name)
    {
        var path = Path.Combine(Dir, name);
        if (File.Exists(path)) return;
        using var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
    }

    /// <summary>What <c>browser list --json</c> prints.</summary>
    public void SetBrowserList(string json) => File.WriteAllText(Path.Combine(Dir, "browser-list.json"), json);

    /// <summary>What <c>browser open --json</c> prints.</summary>
    public void SetOpenResult(string json) => File.WriteAllText(Path.Combine(Dir, "open.json"), json);

    /// <summary>What the last <c>browser open --url-stdin</c> read on its standard input.</summary>
    public string? OpenedStdin
    {
        get
        {
            var path = Path.Combine(Dir, "opened-stdin");
            if (!File.Exists(path)) return null;
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                return reader.ReadToEnd();
            }
            catch (FileNotFoundException)
            {
                return null;
            }
        }
    }

    public IReadOnlyList<string> Calls => Lines("calls.log");

    public IReadOnlyList<string> Events => Lines("events.log");

    public IReadOnlyList<string> EnvironmentSeen => Lines("env.log");

    private IReadOnlyList<string> Lines(string file)
    {
        var path = Path.Combine(Dir, file);
        if (!File.Exists(path)) return [];
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            var lines = new List<string>();
            while (reader.ReadLine() is { } line)
            {
                if (line.Length > 0) lines.Add(line);
            }
            return lines;
        }
        catch (FileNotFoundException)
        {
            return [];
        }
    }

    public static string Status(params string[] servers) =>
        "{\"version\":1,\"servers\":[" + string.Join(",", servers) + "],\"repo\":null}";

    /// <param name="remoteRenewal">The server's <c>remoteRenewal</c> object, as JSON; left out when null, as the CLI does.</param>
    public static string Server(string url, double expiresIn = 10, double lifetime = 12, bool? expiring = false,
                                bool expired = false, string credentialId = "crd_x", string? remoteRenewal = null)
    {
        var now = DateTimeOffset.UtcNow;
        var expires = now.AddHours(expiresIn);
        var issued = expires.AddHours(-lifetime);
        var expiringField = expiring is { } e ? $",\"expiring\":{(e ? "true" : "false")}" : "";
        return $"{{\"server\":\"{url}\",\"name\":null,\"issuedAt\":\"{Iso(issued)}\",\"expiresAt\":\"{Iso(expires)}\"," +
               $"\"credentialId\":\"{credentialId}\",\"expired\":{(expired ? "true" : "false")}{expiringField}" +
               (remoteRenewal is null ? "" : $",\"remoteRenewal\":{remoteRenewal}") + "}";
    }

    private static string Iso(DateTimeOffset date) =>
        date.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
}

public static class Dates
{
    public static DateTimeOffset Date(string iso) => ServerStatus.ParseDate(iso) ?? throw new ArgumentException(iso);
}
