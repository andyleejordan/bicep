// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Immutable;

namespace Bicep.Core.Dependencies;

public static class DependencyErrorCodes
{
    public const string InvalidInput = "invalid-input";
    public const string ConfigReadFailed = "config-read-failed";
    public const string BicepVersionInvalid = "bicep-version-invalid";
    public const string BicepVersionConflict = "bicep-version-conflict";
    public const string BicepVersionNotFound = "bicep-version-not-found";
    public const string CliReleaseLookupFailed = "cli-release-lookup-failed";
    public const string RegistryAuthFailed = "registry-auth-failed";
    public const string RegistryLookupFailed = "registry-lookup-failed";
    public const string AmbiguousDependency = "ambiguous-dependency";
    public const string TargetVersionNotFound = "target-version-not-found";
    public const string NonComparableTag = "non-comparable-tag";
    public const string NonExactCliPin = "non-exact-cli-pin";
    public const string NoMatchingOccurrences = "no-matching-occurrences";
}

public static class DependencyUnsupportedReasons
{
    public const string NonComparableTag = "non-comparable-tag";
    public const string TemplateSpec = "template-spec";
    public const string DigestReference = "digest-reference";
    public const string VersionRange = "version-range";
    public const string ReferenceKindNotSupported = "reference-kind-not-supported";
}

public static class DependencyOccurrenceStatus
{
    public const string Checked = "checked";
    public const string Unsupported = "unsupported";
    public const string Error = "error";
}

public static class DependencyKind
{
    public const string Artifacts = "artifacts";
    public const string Cli = "cli";
}

public static class ArtifactDependencyType
{
    public const string Module = "module";
    public const string Extension = "extension";
}

public sealed record DependencyLocation(string File, int Line, int Column);

public sealed record DependencyError(string Code, string Message, DependencyLocation? Location = null);

public sealed record ArtifactVersionInfo(string Version, DateTimeOffset? PublishedAt = null);

public sealed record ArtifactVersionLookupResult(
    ImmutableArray<ArtifactVersionInfo> Versions,
    DependencyError? Error = null);

public sealed record CliReleaseInfo(string Version, DateTimeOffset? PublishedAt = null);

public sealed record CliReleaseLookupResult(
    ImmutableArray<CliReleaseInfo> Releases,
    DependencyError? Error = null);
