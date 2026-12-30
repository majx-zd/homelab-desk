using System.Reflection;

namespace ProxmoxDesk.Services;

/// <summary>One version in CHANGELOG.md.</summary>
public sealed record ReleaseNotes(string Version, string Date, IReadOnlyList<string> Changes);

/// <summary>Version, links and changelog for the About page.</summary>
public static class AppInfo
{
    public const string RepositoryUrl = "https://github.com/majx-zd/homelab-desk";
    public const string ReleasesUrl = RepositoryUrl + "/releases";
    public const string IssuesUrl = RepositoryUrl + "/issues";

    /// <summary>The app version, e.g. "1.9.0" (HomelabDesk.Core.csproj takes it from the desktop project).</summary>
    public static string Version { get; } = typeof(AppInfo).Assembly.GetName().Version?.ToString(3) ?? "?";

    /// <summary>CHANGELOG.md (embedded in the app), newest version first.</summary>
    public static IReadOnlyList<ReleaseNotes> Changelog { get; } = LoadChangelog();

    private static IReadOnlyList<ReleaseNotes> LoadChangelog()
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("CHANGELOG.md");
        if (s is null) return [];
        using var r = new StreamReader(s);
        return ParseChangelog(r.ReadToEnd());
    }

    /// <summary>Reads "## version (date)" headings and the "- " lines under them; everything else is ignored.</summary>
    public static IReadOnlyList<ReleaseNotes> ParseChangelog(string markdown)
    {
        var list = new List<ReleaseNotes>();
        List<string>? changes = null;
        foreach (var raw in markdown.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("## "))
            {
                var parts = line[3..].Split('(', 2);
                changes = new List<string>();
                list.Add(new ReleaseNotes(parts[0].Trim(), parts.Length > 1 ? parts[1].TrimEnd(')').Trim() : "", changes));
            }
            else if (line.StartsWith("- ")) changes?.Add(line[2..].Trim());
        }
        return list;
    }
}
