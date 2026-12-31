using System.Net.Http.Headers;
using System.Text.Json;

namespace Lakona.Hub.Updates;

internal static class HubReleaseFeed
{
    private const string Prefix = "hub-v";
    private const string ManifestAssetName = "lakona-hub-manifest.json";

    public static async Task<HubReleaseManifest?> FindUpgradeAsync(
        HttpClient client, string repository, string installed, CancellationToken token)
    {
        // Release order is unrelated to semantic version order. Do not read any manifest
        // until the highest stable tag has been selected across the entire listing.
        var endpoint = new Uri($"https://api.github.com/repos/{repository}/releases?per_page=100");
        var visited = new HashSet<Uri>();
        Version? newest = null;
        JsonElement selected = default;
        for (Uri? page = endpoint; page != null;)
        {
            token.ThrowIfCancellationRequested();
            if (!visited.Add(page)) throw new InvalidDataException("The release listing contains a pagination loop.");
            using var response = await client.GetAsync(page, token);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(token);
            using var listing = await JsonDocument.ParseAsync(stream, cancellationToken: token);
            foreach (var release in listing.RootElement.EnumerateArray())
            {
                if (StableVersion(release) is not { } version ||
                    (newest != null && version <= newest) ||
                    HubVersionComparer.Compare(version.ToString(), installed) <= 0)
                    continue;

                newest = version;
                selected = release.Clone();
            }
            page = NextPage(endpoint, response.Headers);
        }

        if (newest == null) return null;
        var tag = Prefix + newest;
        var url = ManifestUrl(selected, tag);
        var manifest = HubReleaseManifest.Parse(await client.GetStringAsync(url, token));
        if (manifest.Tag != tag || manifest.Version != newest.ToString() ||
            !string.Equals(manifest.Repository, repository, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"The update manifest does not match GitHub Release {tag}.");
        return manifest;
    }

    private static Version? StableVersion(JsonElement release)
    {
        if (release.ValueKind != JsonValueKind.Object || !release.TryGetProperty("tag_name", out var name) ||
            name.ValueKind != JsonValueKind.String || name.GetString() is not { } tag ||
            !tag.StartsWith(Prefix, StringComparison.Ordinal) ||
            !Version.TryParse(tag.AsSpan(Prefix.Length), out var version) ||
            version.Build < 0 || version.Revision >= 0 || tag != Prefix + version)
            return null;
        return release.GetProperty("draft").GetBoolean() || release.GetProperty("prerelease").GetBoolean() ? null : version;
    }

    private static Uri ManifestUrl(JsonElement release, string tag)
    {
        Uri? url = null;
        if (release.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assets.EnumerateArray())
            {
                if (!asset.TryGetProperty("name", out var name) || !name.ValueEquals(ManifestAssetName)) continue;
                if (url != null || !asset.TryGetProperty("browser_download_url", out var address) ||
                    !Uri.TryCreate(address.GetString(), UriKind.Absolute, out url) || url.Scheme != Uri.UriSchemeHttps)
                    throw new InvalidDataException($"Release {tag} has an invalid or ambiguous update manifest.");
            }
        }
        return url ?? throw new InvalidDataException($"Release {tag} has no {ManifestAssetName}.");
    }

    private static Uri? NextPage(Uri endpoint, HttpResponseHeaders headers)
    {
        if (!headers.TryGetValues("Link", out var values)) return null;
        foreach (var link in values.SelectMany(value => value.Split(',')))
        {
            var parts = link.Split(';', StringSplitOptions.TrimEntries);
            if (!parts.Skip(1).Contains("rel=\"next\"", StringComparer.OrdinalIgnoreCase)) continue;
            if (!Uri.TryCreate(parts[0].Trim('<', '>'), UriKind.Absolute, out var next) ||
                next.Scheme != endpoint.Scheme || next.Authority != endpoint.Authority)
                throw new InvalidDataException("Invalid update feed pagination link.");
            return next;
        }
        return null;
    }
}
