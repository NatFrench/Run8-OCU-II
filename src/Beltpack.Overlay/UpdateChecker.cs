using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Beltpack.Overlay;

public enum UpdateCheckStatus
{
    UpToDate,
    UpdateAvailable,
    Failed,
}

public sealed record UpdateCheckResult(
    UpdateCheckStatus Status,
    string CurrentVersion,
    string? LatestVersion = null,
    string? ReleaseUrl = null,
    string? Error = null);

/// <summary>
/// Checks the public GitHub repository for a newer release. Pre-release builds (e.g. 2.0.0-beta2)
/// check both pre-releases and stable releases; stable builds check stable releases only.
/// </summary>
public static class UpdateChecker
{
    public const string Repo = "NatFrench/Run8-OCU-II";
    private const string ReleasesBaseUrl = $"https://api.github.com/repos/{Repo}/releases";
    private const string ExpectedReleasePrefix = $"https://github.com/{Repo}/";

    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(5),
    };

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    public static string GetCurrentVersion() =>
        typeof(UpdateChecker).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion.Split('+')[0]
        ?? "0.0.0";

    public static async Task<UpdateCheckResult> CheckAsync(CancellationToken cancellationToken = default)
    {
        string currentText = GetCurrentVersion();
        if (!SemVersion.TryParse(currentText, out var current))
            return new UpdateCheckResult(UpdateCheckStatus.Failed, currentText, Error: "unparseable local version");

        string url = current.IsPreRelease ? $"{ReleasesBaseUrl}?per_page=20" : $"{ReleasesBaseUrl}/latest";
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd($"Run8-OCU-II/{currentText}");
            request.Headers.Accept.ParseAdd("application/vnd.github+json");

            using var response = await Http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return new UpdateCheckResult(
                    UpdateCheckStatus.Failed,
                    currentText,
                    Error: $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}");
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            GitHubRelease? best = null;
            SemVersion? bestVersion = null;

            if (current.IsPreRelease)
            {
                var releases = await JsonSerializer.DeserializeAsync<List<GitHubRelease>>(stream, Json, cancellationToken)
                    .ConfigureAwait(false);
                if (releases is not null)
                {
                    foreach (var release in releases)
                    {
                        if (release.Draft || string.IsNullOrWhiteSpace(release.TagName))
                            continue;
                        if (!SemVersion.TryParse(release.TagName, out var candidate))
                            continue;
                        if (bestVersion is null || candidate.CompareTo(bestVersion) > 0)
                        {
                            bestVersion = candidate;
                            best = release;
                        }
                    }
                }
            }
            else
            {
                var release = await JsonSerializer.DeserializeAsync<GitHubRelease>(stream, Json, cancellationToken)
                    .ConfigureAwait(false);
                if (release is not null && !release.Draft && !release.Prerelease
                    && !string.IsNullOrWhiteSpace(release.TagName)
                    && SemVersion.TryParse(release.TagName, out var candidate))
                {
                    bestVersion = candidate;
                    best = release;
                }
            }

            if (best is not null && bestVersion is not null && bestVersion.CompareTo(current) > 0)
            {
                string? releaseUrl = best.HtmlUrl is not null && best.HtmlUrl.StartsWith(ExpectedReleasePrefix, StringComparison.OrdinalIgnoreCase)
                    ? best.HtmlUrl
                    : $"{ExpectedReleasePrefix}releases";
                return new UpdateCheckResult(
                    UpdateCheckStatus.UpdateAvailable,
                    currentText,
                    LatestVersion: best.TagName,
                    ReleaseUrl: releaseUrl);
            }

            return new UpdateCheckResult(UpdateCheckStatus.UpToDate, currentText, LatestVersion: best?.TagName);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new UpdateCheckResult(UpdateCheckStatus.Failed, currentText, Error: "request timed out");
        }
        catch (HttpRequestException ex)
        {
            return new UpdateCheckResult(UpdateCheckStatus.Failed, currentText, Error: ex.Message);
        }
        catch (JsonException ex)
        {
            return new UpdateCheckResult(UpdateCheckStatus.Failed, currentText, Error: $"invalid response ({ex.Message})");
        }
    }

    private sealed class GitHubRelease
    {
        [JsonPropertyName("tag_name")]
        public string? TagName { get; set; }

        [JsonPropertyName("html_url")]
        public string? HtmlUrl { get; set; }

        [JsonPropertyName("draft")]
        public bool Draft { get; set; }

        [JsonPropertyName("prerelease")]
        public bool Prerelease { get; set; }
    }

    internal sealed class SemVersion : IComparable<SemVersion>
    {
        public int Major { get; }
        public int Minor { get; }
        public int Patch { get; }
        public string PreRelease { get; }
        public bool IsPreRelease => PreRelease.Length > 0;

        private SemVersion(int major, int minor, int patch, string preRelease)
        {
            Major = major;
            Minor = minor;
            Patch = patch;
            PreRelease = preRelease;
        }

        public static bool TryParse(string? text, out SemVersion version)
        {
            version = null!;
            if (string.IsNullOrWhiteSpace(text))
                return false;

            string s = text.Trim();
            if (s.StartsWith('v') || s.StartsWith('V'))
                s = s[1..];

            int plus = s.IndexOf('+');
            if (plus >= 0)
                s = s[..plus];

            string preRelease = "";
            int dash = s.IndexOf('-');
            if (dash >= 0)
            {
                preRelease = s[(dash + 1)..];
                s = s[..dash];
            }

            string[] parts = s.Split('.');
            if (parts.Length is < 1 or > 3)
                return false;
            if (!int.TryParse(parts[0], out int major) || major < 0)
                return false;
            int minor = 0;
            if (parts.Length >= 2 && (!int.TryParse(parts[1], out minor) || minor < 0))
                return false;
            int patch = 0;
            if (parts.Length >= 3 && (!int.TryParse(parts[2], out patch) || patch < 0))
                return false;

            version = new SemVersion(major, minor, patch, preRelease);
            return true;
        }

        public int CompareTo(SemVersion? other)
        {
            if (other is null) return 1;
            int c = Major.CompareTo(other.Major);
            if (c != 0) return c;
            c = Minor.CompareTo(other.Minor);
            if (c != 0) return c;
            c = Patch.CompareTo(other.Patch);
            if (c != 0) return c;

            if (!IsPreRelease && !other.IsPreRelease) return 0;
            if (!IsPreRelease) return 1;
            if (!other.IsPreRelease) return -1;

            return ComparePreRelease(PreRelease, other.PreRelease);
        }

        private static int ComparePreRelease(string a, string b)
        {
            var tokensA = Tokenize(a);
            var tokensB = Tokenize(b);
            int count = Math.Min(tokensA.Count, tokensB.Count);
            for (int i = 0; i < count; i++)
            {
                bool numA = int.TryParse(tokensA[i], out int valA);
                bool numB = int.TryParse(tokensB[i], out int valB);
                int c = (numA, numB) switch
                {
                    (true, true) => valA.CompareTo(valB),
                    (true, false) => -1,
                    (false, true) => 1,
                    _ => string.Compare(tokensA[i], tokensB[i], StringComparison.OrdinalIgnoreCase),
                };
                if (c != 0) return c;
            }
            return tokensA.Count.CompareTo(tokensB.Count);
        }

        private static List<string> Tokenize(string s)
        {
            var tokens = new List<string>();
            foreach (string dotPart in s.Split('.', StringSplitOptions.RemoveEmptyEntries))
            {
                int i = 0;
                while (i < dotPart.Length)
                {
                    bool isDigit = char.IsDigit(dotPart[i]);
                    int start = i;
                    while (i < dotPart.Length && char.IsDigit(dotPart[i]) == isDigit)
                        i++;
                    tokens.Add(dotPart[start..i]);
                }
            }
            return tokens;
        }
    }
}
