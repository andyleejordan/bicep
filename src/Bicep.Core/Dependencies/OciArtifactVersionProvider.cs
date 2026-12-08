// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Immutable;
using System.Globalization;
using System.Net;
using System.Security.Authentication;
using Azure;
using Azure.Identity;
using Bicep.Core.Configuration;
using Bicep.Core.RegistryClients.Oci;
using Bicep.Core.SemanticVersioning;
using Semver;

namespace Bicep.Core.Dependencies;

public class OciArtifactVersionProvider(IOciRegistryTransportFactory transportFactory) : IArtifactVersionProvider
{
    private const int MaxConcurrentManifestFetches = 8;

    public async Task<ArtifactVersionLookupResult> ListVersionsAsync(
        IBicepCloudConfiguration cloud,
        string registry,
        string repository,
        bool useOrasSdk,
        string? minComparableVersion,
        CancellationToken cancellationToken,
        bool includePublishedAt = true)
    {
        // ACR's /acr/v1/_manifests API fails on non-ACR OCI registries (such as mcr.microsoft.com).
        // Use ORAS for non-ACR registries so standard /v2/{repo}/tags/list works regardless of the feature flag.
        var effectiveUseOrasSdk = useOrasSdk || !OciRegistryTransportFactory.IsAzureRegistry(registry);

        IReadOnlyList<string> rawTags;
        try
        {
            var transport = transportFactory.GetTransport(registry, effectiveUseOrasSdk);
            rawTags = await transport.GetRepositoryTagsAsync(cloud, registry, repository, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new ArtifactVersionLookupResult([], ClassifyRegistryException(registry, repository, ex));
        }

        var comparableTags = StrictSemVer.ParseAndSortAscending(rawTags)
            .DistinctBy(entry => entry.Version, StringComparer.Ordinal)
            .ToImmutableArray();

        if (comparableTags.IsEmpty)
        {
            return new ArtifactVersionLookupResult([]);
        }

        SemVersion? minVersion = null;
        if (minComparableVersion is not null && StrictSemVer.TryParse(minComparableVersion, out var parsedMin))
        {
            minVersion = parsedMin;
        }

        var tagsToResolve = comparableTags
            .Where(entry => minVersion is null || entry.SemVersion.ComparePrecedenceTo(minVersion) >= 0)
            .Select(entry => entry.Version)
            .ToImmutableArray();

        var publishedAtByTag = new Dictionary<string, DateTimeOffset?>(StringComparer.Ordinal);
        if (includePublishedAt && !tagsToResolve.IsEmpty)
        {
            try
            {
                await using var session = transportFactory.CreateSession(cloud, registry, repository, effectiveUseOrasSdk);
                using var semaphore = new SemaphoreSlim(MaxConcurrentManifestFetches, MaxConcurrentManifestFetches);

                var tasks = tagsToResolve.Select(async tag =>
                {
                    await semaphore.WaitAsync(cancellationToken);
                    try
                    {
                        var publishedAt = await TryFetchPublishedAtAsync(session, registry, repository, tag, cancellationToken);
                        return (Tag: tag, PublishedAt: publishedAt);
                    }
                    finally
                    {
                        semaphore.Release();
                    }
                });

                var results = await Task.WhenAll(tasks);
                foreach (var (tag, publishedAt) in results)
                {
                    publishedAtByTag[tag] = publishedAt;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (IsAuthenticationException(ex))
            {
                return new ArtifactVersionLookupResult([], ClassifyRegistryException(registry, repository, ex));
            }
        }

        var versions = comparableTags
            .Select(entry => new ArtifactVersionInfo(
                entry.Version,
                publishedAtByTag.TryGetValue(entry.Version, out var publishedAt) ? publishedAt : null))
            .ToImmutableArray();

        return new ArtifactVersionLookupResult(versions);
    }

    private static async Task<DateTimeOffset?> TryFetchPublishedAtAsync(
        IRegistrySession session,
        string registry,
        string repository,
        string tag,
        CancellationToken cancellationToken)
    {
        try
        {
            var reference = new TagOciArtifactReference(registry, repository, tag);
            var (_, manifest) = await session.ResolveAsync(reference, cancellationToken);
            if (manifest.Annotations is not null &&
                manifest.Annotations.TryGetValue(OciAnnotationKeys.OciOpenContainerImageCreatedAnnotation, out var createdRaw) &&
                DateTimeOffset.TryParse(createdRaw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var created))
            {
                return created;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (IsAuthenticationException(ex))
        {
            throw;
        }
        catch
        {
            // publishedAt is best-effort metadata; non-auth manifest read failures should not fail version discovery.
        }

        return null;
    }

    private static DependencyError ClassifyRegistryException(string registry, string repository, Exception exception)
    {
        if (IsAuthenticationException(exception))
        {
            return new DependencyError(
                DependencyErrorCodes.RegistryAuthFailed,
                $"Authentication failed while listing tags for '{registry}/{repository}'.");
        }

        return new DependencyError(
            DependencyErrorCodes.RegistryLookupFailed,
            $"Failed to list tags for '{registry}/{repository}': {exception.Message}");
    }

    private static bool IsAuthenticationException(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            switch (current)
            {
                case AuthenticationFailedException:
                case AuthenticationException:
                case UnauthorizedAccessException:
                case RequestFailedException { Status: 401 or 403 }:
                case HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden }:
                    return true;
            }
        }

        return false;
    }

    private sealed class TagOciArtifactReference(string registry, string repository, string tag) : IOciArtifactReference
    {
        public string Registry { get; } = registry;
        public string Repository { get; } = repository;
        public string? Tag { get; } = tag;
        public string? Digest => null;
        public string ArtifactId => $"{Registry}/{Repository}:{Tag}";
        public string FullyQualifiedReference => $"br:{ArtifactId}";
    }
}
