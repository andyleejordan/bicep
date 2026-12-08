// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Immutable;
using Bicep.Core.Artifacts.References;
using Bicep.Core.Configuration;
using Bicep.Core.Navigation;
using Bicep.Core.Parsing;
using Bicep.Core.SemanticVersioning;
using Bicep.Core.SourceGraph;
using Bicep.Core.Text;
using Bicep.IO.Abstraction;

namespace Bicep.Core.Dependencies;

public enum DependencyKindFilter
{
    All,
    Artifacts,
    Cli,
}

public sealed record DependencyDiscoveryRequest(
    ImmutableArray<IOUri> EntryPointUris,
    IOUri WorkingDirectoryUri,
    DependencyKindFilter KindFilter,
    ImmutableArray<string> ExcludePatterns,
    string? RunningBicepVersion = null);

public sealed record BicepVersionConstraint(
    string Constraint,
    ImmutableArray<string> DeclaredIn);

public sealed record BicepCliStatus(
    string Running,
    ImmutableArray<BicepVersionConstraint> Constraints,
    bool? Satisfied,
    string? Resolved,
    string? DownloadUrl);

public sealed record DependencyOccurrence(
    DependencyLocation Location,
    string Reference,
    string? Version,
    string Status,
    string? Reason = null);

public sealed record DependencyEntry(
    string Kind,
    string? Type,
    string Name,
    ImmutableArray<ArtifactVersionInfo> Versions,
    ImmutableArray<DependencyOccurrence> Occurrences);

public sealed record DependencyDiscoveryResult(
    BicepCliStatus Bicep,
    ImmutableArray<DependencyEntry> Dependencies,
    ImmutableArray<DependencyError> Errors);

/// <summary>
/// Workspace scan record shared by dependency discovery and update operations so graph traversal,
/// alias resolution, config provenance, and exclusion filtering happen in one place.
/// </summary>
public sealed record DiscoveredArtifactSite(
    IOUri FileUri,
    string RelativeFilePath,
    bool IsExcluded,
    string DependencyType,
    string CanonicalName,
    string RawReference,
    string? Version,
    string Status,
    string? UnsupportedReason,
    int Line,
    int Column,
    TextSpan? BicepStringSpan,
    JsonStringLiteralLocation? JsonStringLocation,
    OciArtifactReference? OciReference);

public sealed record DiscoveredCliPinSite(
    IOUri ConfigFileUri,
    string RelativeFilePath,
    bool IsExcluded,
    string RawConstraint,
    VersionRange ParsedRange,
    int Line,
    int Column,
    JsonStringLiteralLocation? JsonStringLocation)
{
    public SemanticVersion? ExactVersion => ParsedRange.IsExactVersion ? ParsedRange.LowerBound?.Version : null;
}

public sealed record WorkspaceDependencyScan(
    ImmutableArray<BicepSourceFile> ReachableSourceFiles,
    ImmutableArray<DiscoveredArtifactSite> ArtifactSites,
    ImmutableArray<DiscoveredCliPinSite> CliPinSites,
    ImmutableArray<DependencyError> ConfigAndLoadErrors,
    bool HasConfigOrVersionParseFailure);
