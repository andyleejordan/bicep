// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using Bicep.Core.Artifacts;
using Bicep.Core.Artifacts.Redirects;
using Bicep.Core.Artifacts.References;
using Bicep.Core.SemanticVersioning;
using Bicep.Core.SourceGraph;
using Bicep.IO.Abstraction;

namespace Bicep.Core.Dependencies;

public sealed record DependencyUpdateRequest(
    ImmutableArray<IOUri> EntryPointUris,
    IOUri WorkingDirectoryUri,
    string TargetDependency,
    string? FromVersion,
    ImmutableArray<string> ExcludePatterns);

public sealed record DependencyUpdateChange(
    string File,
    string Dependency,
    string OldVersion,
    string NewVersion,
    int Line,
    int Column);

public sealed record DependencyUpdateResult(
    ImmutableArray<string> ChangedFiles,
    ImmutableArray<DependencyUpdateChange> Changes,
    ImmutableArray<DependencyError> Errors);

public class DependencyUpdateService(
    IFileExplorer fileExplorer,
    RedirectingArtifactResolver artifactResolver,
    DependencyDiscoveryService discoveryService,
    IArtifactVersionProvider artifactVersionProvider,
    ICliReleaseProvider cliReleaseProvider)
{
    public async Task<DependencyUpdateResult> UpdateAsync(
        DependencyUpdateRequest request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.TargetDependency))
        {
            return Failure(DependencyErrorCodes.InvalidInput, "Target dependency cannot be empty.");
        }

        var scan = discoveryService.ScanWorkspace(request.EntryPointUris, request.WorkingDirectoryUri, request.ExcludePatterns);
        if (!scan.ConfigAndLoadErrors.IsEmpty)
        {
            return new DependencyUpdateResult([], [], scan.ConfigAndLoadErrors);
        }

        if (request.TargetDependency.StartsWith("bicep@", StringComparison.Ordinal))
        {
            return await UpdateCliPinAsync(scan, request, cancellationToken);
        }

        return await UpdateArtifactAsync(scan, request, cancellationToken);
    }

    private async Task<DependencyUpdateResult> UpdateCliPinAsync(
        WorkspaceDependencyScan scan,
        DependencyUpdateRequest request,
        CancellationToken cancellationToken)
    {
        var targetVersion = request.TargetDependency["bicep@".Length..];
        if (string.IsNullOrWhiteSpace(targetVersion))
        {
            return Failure(DependencyErrorCodes.InvalidInput, "Target Bicep CLI version cannot be empty.");
        }

        if (!StrictSemVer.TryParse(targetVersion, out _))
        {
            return Failure(DependencyErrorCodes.NonComparableTag, $"Target Bicep CLI version '{targetVersion}' is not a valid strict SemVer version.");
        }

        if (!SemanticVersion.TryParse(targetVersion, out var targetSemVer))
        {
            return Failure(DependencyErrorCodes.InvalidInput, $"Target Bicep CLI version '{targetVersion}' is not valid for 'bicep.version' (prerelease versions are not supported).");
        }

        var nonExcludedPins = scan.CliPinSites
            .Where(p => !p.IsExcluded)
            .OrderBy(p => p.RelativeFilePath, StringComparer.Ordinal)
            .ToImmutableArray();

        if (nonExcludedPins.IsEmpty)
        {
            return Failure(DependencyErrorCodes.NoMatchingOccurrences, "No matching 'bicep.version' pins found to update.");
        }

        // Refuse to rewrite range constraints.
        foreach (var pin in nonExcludedPins)
        {
            if (pin.ExactVersion is null)
            {
                return Failure(
                    DependencyErrorCodes.NonExactCliPin,
                    $"Cannot update non-exact bicep.version constraint '{pin.RawConstraint}' in '{pin.RelativeFilePath}'.",
                    new DependencyLocation(pin.RelativeFilePath, pin.Line, pin.Column));
            }
        }

        var matchingPins = nonExcludedPins
            .Where(pin =>
                pin.ExactVersion is { } currentSemVer &&
                (request.FromVersion is null ||
                    string.Equals(pin.RawConstraint, request.FromVersion, StringComparison.Ordinal) ||
                    string.Equals(currentSemVer.ToString(), request.FromVersion, StringComparison.Ordinal)) &&
                currentSemVer.CompareTo(targetSemVer) < 0)
            .ToImmutableArray();

        if (matchingPins.IsEmpty)
        {
            return Failure(DependencyErrorCodes.NoMatchingOccurrences, $"No 'bicep.version' pins older than '{targetVersion}' matched the update criteria.");
        }

        // Verify target exists at the Bicep CLI release feed (or via HEAD fallback for older releases) before writing anything.
        var releaseLookup = await cliReleaseProvider.ListReleasesAsync(cancellationToken);
        if (releaseLookup.Error is not null)
        {
            return new DependencyUpdateResult([], [], [releaseLookup.Error]);
        }

        var targetExists = releaseLookup.Releases.Any(r => string.Equals(r.Version, targetVersion, StringComparison.Ordinal)) ||
            await cliReleaseProvider.ReleaseExistsAsync(targetVersion, cancellationToken);
        if (!targetExists)
        {
            return Failure(DependencyErrorCodes.TargetVersionNotFound, $"Bicep CLI version '{targetVersion}' was not found in published releases.");
        }

        // All pre-write checks passed; prepare all JSONC edits in memory first, then write.
        var plannedWrites = new List<PlannedFileWrite>(matchingPins.Length);
        var changes = ImmutableArray.CreateBuilder<DependencyUpdateChange>(matchingPins.Length);

        foreach (var pin in matchingPins)
        {
            var fileHandle = fileExplorer.GetFile(pin.ConfigFileUri);
            var content = await fileHandle.ReadAllTextAsync(cancellationToken);
            var location = BicepConfigJsonEditor.TryFindBicepVersion(content);
            if (location is null)
            {
                return Failure(
                    DependencyErrorCodes.ConfigReadFailed,
                    $"Could not locate 'bicep.version' string literal in '{pin.RelativeFilePath}'.",
                    new DependencyLocation(pin.RelativeFilePath, pin.Line, pin.Column));
            }

            if (!string.Equals(location.Value, pin.RawConstraint, StringComparison.Ordinal))
            {
                return Failure(
                    DependencyErrorCodes.ConfigReadFailed,
                    $"File '{pin.RelativeFilePath}' changed since scanning; expected 'bicep.version' to be '{pin.RawConstraint}'.",
                    new DependencyLocation(pin.RelativeFilePath, location.Line, location.Column));
            }

            var updated = BicepConfigJsonEditor.ReplaceStringLiteral(content, location, targetVersion);
            plannedWrites.Add(new PlannedFileWrite(pin.ConfigFileUri, pin.RelativeFilePath, content, updated));
            changes.Add(new DependencyUpdateChange(
                pin.RelativeFilePath,
                "bicep",
                pin.ExactVersion?.ToString() ?? pin.RawConstraint,
                targetVersion,
                location.Line,
                location.Column));
        }

        await WritePlannedEditsAsync(plannedWrites, cancellationToken);

        var changedFiles = plannedWrites
            .Select(w => w.RelativePath)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToImmutableArray();

        return new DependencyUpdateResult(changedFiles, changes.ToImmutable(), []);
    }

    private async Task<DependencyUpdateResult> UpdateArtifactAsync(
        WorkspaceDependencyScan scan,
        DependencyUpdateRequest request,
        CancellationToken cancellationToken)
    {
        var target = request.TargetDependency;

        // Resolve target reference directly across reachable source files first (supports br:, br/, oci:, and artifact aliases like avm::).
        var resolvedTargets = ResolveTargetReferences(scan.ReachableSourceFiles, target);
        if (resolvedTargets.IsEmpty && !HasSchemeOrAliasPrefix(target))
        {
            resolvedTargets = ResolveTargetReferences(scan.ReachableSourceFiles, $"br:{target}");
        }

        if (resolvedTargets.IsEmpty)
        {
            var lastColon = target.LastIndexOf(':');
            if (lastColon <= 0 || lastColon == target.Length - 1)
            {
                return Failure(DependencyErrorCodes.InvalidInput, $"Target dependency '{target}' must specify a version tag as '<artifact-ref>:<tag>'.");
            }

            return Failure(DependencyErrorCodes.InvalidInput, $"Could not resolve target dependency '{target}'.");
        }

        var resolvedCanonicalNames = resolvedTargets
            .Select(ociRef => $"br:{ociRef.Registry}/{ociRef.Repository}")
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToImmutableArray();

        if (resolvedCanonicalNames.Length > 1)
        {
            return Failure(
                DependencyErrorCodes.AmbiguousDependency,
                $"Target dependency '{target}' resolves to multiple artifacts across the workspace: {string.Join(", ", resolvedCanonicalNames)}.");
        }

        var targetTag = resolvedTargets[0].Tag;
        if (string.IsNullOrWhiteSpace(targetTag))
        {
            return Failure(DependencyErrorCodes.InvalidInput, $"Target dependency '{target}' must specify a version tag as '<artifact-ref>:<tag>'.");
        }

        if (!StrictSemVer.TryParse(targetTag, out var targetSemVer))
        {
            return Failure(DependencyErrorCodes.NonComparableTag, $"Target tag '{targetTag}' in '{target}' is not a valid strict SemVer version.");
        }

        var canonicalName = resolvedCanonicalNames[0];

        // Match candidate occurrences by identity, exclusions, and optional --from BEFORE filtering to Checked,
        // so non-comparable current tags (e.g. :latest) fail pre-write with non-comparable-tag.
        var candidateSites = scan.ArtifactSites
            .Where(s =>
                !s.IsExcluded &&
                string.Equals(s.CanonicalName, canonicalName, StringComparison.Ordinal) &&
                (request.FromVersion is null || string.Equals(s.Version, request.FromVersion, StringComparison.Ordinal)))
            .OrderBy(s => s.RelativeFilePath, StringComparer.Ordinal)
            .ThenBy(s => s.Line)
            .ThenBy(s => s.Column)
            .ToImmutableArray();

        if (candidateSites.FirstOrDefault(s => s.UnsupportedReason == DependencyUnsupportedReasons.NonComparableTag) is { } nonComparableSite)
        {
            return Failure(
                DependencyErrorCodes.NonComparableTag,
                $"Cannot update non-comparable tag '{nonComparableSite.Version ?? nonComparableSite.RawReference}' in '{nonComparableSite.RelativeFilePath}'.",
                new DependencyLocation(nonComparableSite.RelativeFilePath, nonComparableSite.Line, nonComparableSite.Column));
        }

        var matchingSites = candidateSites
            .Where(s =>
                s.Status == DependencyOccurrenceStatus.Checked &&
                s.Version is not null &&
                StrictSemVer.TryParse(s.Version, out var currentSemVer) &&
                currentSemVer.ComparePrecedenceTo(targetSemVer) < 0)
            .ToImmutableArray();

        if (matchingSites.IsEmpty)
        {
            return Failure(
                DependencyErrorCodes.NoMatchingOccurrences,
                $"No occurrences of '{canonicalName}' older than '{targetTag}' matched the update criteria.");
        }

        // Verify target tag exists at the OCI registry before writing anything.
        var representative = matchingSites[0];
        if (representative.OciReference is not { } representativeOci)
        {
            return Failure(DependencyErrorCodes.InvalidInput, $"Target dependency '{canonicalName}' is not an OCI artifact.");
        }

        var versionLookup = await artifactVersionProvider.ListVersionsAsync(
            representativeOci.Context.Cloud,
            representativeOci.Registry,
            representativeOci.Repository,
            representativeOci.UseOrasSdk,
            targetTag,
            cancellationToken,
            includePublishedAt: false);

        if (versionLookup.Error is not null)
        {
            return new DependencyUpdateResult([], [], [versionLookup.Error]);
        }

        if (!versionLookup.Versions.Any(v => string.Equals(v.Version, targetTag, StringComparison.Ordinal)))
        {
            return Failure(
                DependencyErrorCodes.TargetVersionNotFound,
                $"Version '{targetTag}' was not found for '{canonicalName}'.");
        }

        // All pre-write checks passed; prepare all file edits in memory first, then write.
        var plannedWrites = new List<PlannedFileWrite>();
        var changes = ImmutableArray.CreateBuilder<DependencyUpdateChange>(matchingSites.Length);

        foreach (var fileGroup in matchingSites.GroupBy(s => s.FileUri))
        {
            var fileHandle = fileExplorer.GetFile(fileGroup.Key);
            var content = await fileHandle.ReadAllTextAsync(cancellationToken);
            var sitesInFile = fileGroup.ToImmutableArray();
            var relativePath = sitesInFile[0].RelativeFilePath;

            string updatedContent;
            if (sitesInFile[0].JsonStringLocation is not null)
            {
                // bicepconfig.json extensions entries
                var replacements = new List<(JsonStringLiteralLocation Location, string NewValue)>(sitesInFile.Length);
                foreach (var site in sitesInFile)
                {
                    if (site.JsonStringLocation is not { } jsonLoc || !VerifyJsonStringLiteral(content, jsonLoc))
                    {
                        return Failure(
                            DependencyErrorCodes.ConfigReadFailed,
                            $"File '{relativePath}' changed since scanning; could not verify extension reference at line {site.Line}.",
                            new DependencyLocation(relativePath, site.Line, site.Column));
                    }

                    replacements.Add((jsonLoc, ReplaceTagSuffix(site.RawReference, targetTag)));
                }

                updatedContent = BicepConfigJsonEditor.ReplaceStringLiterals(content, replacements);
            }
            else
            {
                // .bicep / .bicepparam string literals — verify span and replace only the :oldVersion suffix in descending offset order.
                var orderedSites = sitesInFile
                    .OrderByDescending(s => s.BicepStringSpan?.Position ?? -1)
                    .ToImmutableArray();

                updatedContent = content;
                foreach (var site in orderedSites)
                {
                    if (site.BicepStringSpan is not { } span ||
                        site.Version is not { } oldVersion ||
                        span.Position < 0 ||
                        span.Position + span.Length > updatedContent.Length)
                    {
                        return Failure(
                            DependencyErrorCodes.InvalidInput,
                            $"File '{relativePath}' changed since scanning; could not locate reference at line {site.Line}.",
                            new DependencyLocation(relativePath, site.Line, site.Column));
                    }

                    var originalLiteral = updatedContent.Substring(span.Position, span.Length);
                    var quote = originalLiteral.Length >= 2 ? originalLiteral[0] : '\'';
                    var oldSuffix = $":{oldVersion}{quote}";
                    if (originalLiteral.Length < oldSuffix.Length + 1 ||
                        originalLiteral[^1] != quote ||
                        !originalLiteral.EndsWith(oldSuffix, StringComparison.Ordinal))
                    {
                        return Failure(
                            DependencyErrorCodes.InvalidInput,
                            $"File '{relativePath}' changed since scanning; expected version ':{oldVersion}' at line {site.Line}.",
                            new DependencyLocation(relativePath, site.Line, site.Column));
                    }

                    var suffixStart = span.Position + span.Length - oldSuffix.Length;
                    updatedContent = string.Concat(
                        updatedContent.AsSpan(0, suffixStart),
                        $":{targetTag}{quote}".AsSpan(),
                        updatedContent.AsSpan(span.Position + span.Length));
                }
            }

            foreach (var site in sitesInFile)
            {
                changes.Add(new DependencyUpdateChange(
                    relativePath,
                    canonicalName,
                    site.Version ?? string.Empty,
                    targetTag,
                    site.Line,
                    site.Column));
            }

            plannedWrites.Add(new PlannedFileWrite(fileGroup.Key, relativePath, content, updatedContent));
        }

        await WritePlannedEditsAsync(plannedWrites, cancellationToken);

        var changedFiles = plannedWrites
            .Select(w => w.RelativePath)
            .Order(StringComparer.Ordinal)
            .ToImmutableArray();

        return new DependencyUpdateResult(changedFiles, changes.ToImmutable(), []);
    }

    private async Task WritePlannedEditsAsync(List<PlannedFileWrite> plannedWrites, CancellationToken cancellationToken)
    {
        var completedWrites = new List<PlannedFileWrite>(plannedWrites.Count);
        try
        {
            foreach (var write in plannedWrites)
            {
                await fileExplorer.GetFile(write.FileUri).WriteAllTextAsync(write.UpdatedContent, cancellationToken);
                completedWrites.Add(write);
            }
        }
        catch
        {
            // Best-effort rollback of already-written files so a partial multi-file update does not leave mixed state.
            for (var i = completedWrites.Count - 1; i >= 0; i--)
            {
                try
                {
                    await fileExplorer.GetFile(completedWrites[i].FileUri).WriteAllTextAsync(completedWrites[i].OriginalContent, CancellationToken.None);
                }
                catch
                {
                    // Preserve the original write exception.
                }
            }

            throw;
        }
    }

    private ImmutableArray<OciArtifactReference> ResolveTargetReferences(
        ImmutableArray<BicepSourceFile> reachableSourceFiles,
        string rawReference)
    {
        var resolved = ImmutableArray.CreateBuilder<OciArtifactReference>();
        foreach (var sourceFile in reachableSourceFiles)
        {
            if (TryResolveOciTarget(sourceFile.FileHandle.Uri, rawReference) is { } ociRef)
            {
                resolved.Add(ociRef);
            }
        }

        return resolved.ToImmutable();
    }

    private static bool HasSchemeOrAliasPrefix(string target)
        => target.StartsWith("br:", StringComparison.OrdinalIgnoreCase) ||
            target.StartsWith("br/", StringComparison.OrdinalIgnoreCase) ||
            target.StartsWith("oci:", StringComparison.OrdinalIgnoreCase) ||
            target.StartsWith("ts:", StringComparison.OrdinalIgnoreCase) ||
            target.StartsWith("ts/", StringComparison.OrdinalIgnoreCase) ||
            target.Contains("::", StringComparison.Ordinal);

    private static bool VerifyJsonStringLiteral(string content, JsonStringLiteralLocation location)
    {
        if (location.CharStart < 0 || location.CharEnd > content.Length || location.CharEnd <= location.CharStart)
        {
            return false;
        }

        var slice = content.Substring(location.CharStart, location.CharEnd - location.CharStart);
        var bytes = Encoding.UTF8.GetBytes(slice);
        var reader = new Utf8JsonReader(bytes);
        try
        {
            return reader.Read() &&
                reader.TokenType == JsonTokenType.String &&
                string.Equals(reader.GetString(), location.Value, StringComparison.Ordinal);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private sealed record PlannedFileWrite(
        IOUri FileUri,
        string RelativePath,
        string OriginalContent,
        string UpdatedContent);

    private OciArtifactReference? TryResolveOciTarget(IOUri referencingFileUri, string rawReference)
    {
        if (artifactResolver.TryResolve(referencingFileUri, ArtifactType.Module, rawReference).IsSuccess(out var modRef) &&
            modRef is OciArtifactReference ociMod)
        {
            return ociMod;
        }

        if (artifactResolver.TryResolve(referencingFileUri, ArtifactType.Extension, rawReference).IsSuccess(out var extRef) &&
            extRef is OciArtifactReference ociExt)
        {
            return ociExt;
        }

        return null;
    }

    private static string ReplaceTagSuffix(string rawReference, string newTag)
    {
        var lastColon = rawReference.LastIndexOf(':');
        return lastColon >= 0
            ? string.Concat(rawReference.AsSpan(0, lastColon + 1), newTag.AsSpan())
            : $"{rawReference}:{newTag}";
    }

    private static DependencyUpdateResult Failure(string code, string message, DependencyLocation? location = null)
        => new([], [], [new DependencyError(code, message, location)]);
}
