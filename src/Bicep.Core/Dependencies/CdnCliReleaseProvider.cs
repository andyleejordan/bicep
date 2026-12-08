// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using Bicep.Core.SemanticVersioning;

namespace Bicep.Core.Dependencies;

public class CdnCliReleaseProvider(HttpClient httpClient) : ICliReleaseProvider
{
    public const string DownloadBaseUrl = "https://downloads.bicep.azure.com";
    public const string ReleasesUrl = $"{DownloadBaseUrl}/releases";

    private static readonly ImmutableDictionary<(OSPlatform Platform, Architecture Arch), string> PlatformArtifacts =
        new Dictionary<(OSPlatform, Architecture), string>
        {
            [(OSPlatform.Windows, Architecture.X64)] = "bicep-win-x64.exe",
            [(OSPlatform.Windows, Architecture.Arm64)] = "bicep-win-arm64.exe",
            [(OSPlatform.Linux, Architecture.X64)] = "bicep-linux-x64",
            [(OSPlatform.Linux, Architecture.Arm64)] = "bicep-linux-arm64",
            [(OSPlatform.OSX, Architecture.X64)] = "bicep-osx-x64",
            [(OSPlatform.OSX, Architecture.Arm64)] = "bicep-osx-arm64",
        }.ToImmutableDictionary();

    public async Task<CliReleaseLookupResult> ListReleasesAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var response = await httpClient.GetAsync(ReleasesUrl, cancellationToken);
            response.EnsureSuccessStatusCode();

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);

            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                return new CliReleaseLookupResult(
                    [],
                    new DependencyError(
                        DependencyErrorCodes.CliReleaseLookupFailed,
                        "Bicep CLI releases feed did not return a JSON array."));
            }

            var parsed = new List<(string Version, Semver.SemVersion SemVersion, DateTimeOffset? PublishedAt)>();
            foreach (var item in document.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                if (item.TryGetProperty("draft", out var draftProp) && draftProp.ValueKind == JsonValueKind.True)
                {
                    continue;
                }

                if (!item.TryGetProperty("tag_name", out var tagProp) ||
                    tagProp.ValueKind != JsonValueKind.String ||
                    tagProp.GetString() is not { } tagName)
                {
                    continue;
                }

                var version = tagName.StartsWith('v') ? tagName[1..] : tagName;
                if (!StrictSemVer.TryParse(version, out var semVersion))
                {
                    continue;
                }

                DateTimeOffset? publishedAt = null;
                if (item.TryGetProperty("published_at", out var pubProp) &&
                    pubProp.ValueKind == JsonValueKind.String &&
                    pubProp.GetString() is { } pubRaw &&
                    DateTimeOffset.TryParse(pubRaw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsedPub))
                {
                    publishedAt = parsedPub;
                }

                parsed.Add((version, semVersion, publishedAt));
            }

            var ordered = parsed
                .DistinctBy(x => x.Version, StringComparer.Ordinal)
                .OrderBy(x => x.SemVersion, Semver.SemVersion.PrecedenceComparer)
                .Select(x => new CliReleaseInfo(x.Version, x.PublishedAt))
                .ToImmutableArray();

            return new CliReleaseLookupResult(ordered);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new CliReleaseLookupResult(
                [],
                new DependencyError(
                    DependencyErrorCodes.CliReleaseLookupFailed,
                    $"Failed to query Bicep CLI releases from '{ReleasesUrl}': {ex.Message}"));
        }
    }

    public async Task<bool> ReleaseExistsAsync(string version, CancellationToken cancellationToken)
    {
        var downloadUrl = GetDownloadUrl(version);
        if (downloadUrl is null)
        {
            return false;
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Head, downloadUrl);
            using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            return response.IsSuccessStatusCode;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    public string? GetDownloadUrl(string version)
    {
        var platform = GetCurrentOSPlatform();
        return platform is { } p ? BuildDownloadUrl(version, p, RuntimeInformation.OSArchitecture) : null;
    }

    // Keep in sync with src/Bicep.RpcClient/Helpers/BicepInstaller.cs (cannot share directly across project boundaries).
    public static string? BuildDownloadUrl(string version, OSPlatform osPlatform, Architecture architecture)
    {
        if (!PlatformArtifacts.TryGetValue((osPlatform, architecture), out var artifactName))
        {
            return null;
        }

        var tag = version.StartsWith('v') ? version : $"v{version}";
        return $"{DownloadBaseUrl}/{tag}/{artifactName}";
    }

    private static OSPlatform? GetCurrentOSPlatform()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return OSPlatform.Windows;
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            return OSPlatform.Linux;
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            return OSPlatform.OSX;
        }

        return null;
    }
}
