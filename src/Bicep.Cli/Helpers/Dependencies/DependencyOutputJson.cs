// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Bicep.Core.Dependencies;

namespace Bicep.Cli.Helpers.Dependencies;

public sealed record DependencyLocationJson(
    string File,
    int Line,
    int Column);

public sealed record DependencyErrorJson(
    string Code,
    string Message,
    DependencyLocationJson? Location);

public sealed record BicepConstraintJson(
    string Constraint,
    IReadOnlyList<string> DeclaredIn);

public sealed record BicepCliStatusJson(
    string Running,
    IReadOnlyList<BicepConstraintJson> Constraints,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] bool? Satisfied,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Resolved,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? DownloadUrl);

public sealed record ArtifactVersionJson(
    string Version,
    string? PublishedAt);

public sealed record DependencyOccurrenceJson(
    DependencyLocationJson Location,
    string Reference,
    string? Version,
    string Status,
    string? Reason);

public sealed record DependencyEntryJson(
    string Kind,
    string? Type,
    string Name,
    IReadOnlyList<ArtifactVersionJson> Versions,
    IReadOnlyList<DependencyOccurrenceJson> Occurrences);

public sealed record DependencyOutdatedJsonResponse(
    int SchemaVersion,
    BicepCliStatusJson Bicep,
    IReadOnlyList<DependencyEntryJson> Dependencies,
    IReadOnlyList<DependencyErrorJson> Errors);

public sealed record DependencyUpdateJsonResponse(
    int SchemaVersion,
    IReadOnlyList<string> ChangedFiles,
    IReadOnlyList<DependencyErrorJson> Errors);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = true)]
[JsonSerializable(typeof(DependencyOutdatedJsonResponse))]
[JsonSerializable(typeof(DependencyUpdateJsonResponse))]
internal sealed partial class DependencyOutputJsonContext : JsonSerializerContext
{
}

public static class DependencyOutputJsonSerializer
{
    public const int SchemaVersion = 1;

    public static string SerializeOutdated(DependencyDiscoveryResult result)
    {
        var response = new DependencyOutdatedJsonResponse(
            SchemaVersion,
            new BicepCliStatusJson(
                result.Bicep.Running,
                [.. result.Bicep.Constraints.Select(c => new BicepConstraintJson(c.Constraint, c.DeclaredIn))],
                result.Bicep.Satisfied,
                result.Bicep.Resolved,
                result.Bicep.DownloadUrl),
            [.. result.Dependencies.Select(d => new DependencyEntryJson(
                d.Kind,
                d.Type,
                d.Name,
                [.. d.Versions.Select(v => new ArtifactVersionJson(
                    v.Version,
                    v.PublishedAt?.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)))],
                [.. d.Occurrences.Select(o => new DependencyOccurrenceJson(
                    new DependencyLocationJson(o.Location.File, o.Location.Line, o.Location.Column),
                    o.Reference,
                    o.Version,
                    o.Status,
                    o.Reason))]))],
            [.. result.Errors.Select(ToErrorJson)]);

        return JsonSerializer.Serialize(response, DependencyOutputJsonContext.Default.DependencyOutdatedJsonResponse);
    }

    public static string SerializeOutdatedError(string runningVersion, DependencyError error)
    {
        var response = new DependencyOutdatedJsonResponse(
            SchemaVersion,
            new BicepCliStatusJson(runningVersion, [], null, null, null),
            [],
            [ToErrorJson(error)]);

        return JsonSerializer.Serialize(response, DependencyOutputJsonContext.Default.DependencyOutdatedJsonResponse);
    }

    public static string SerializeUpdate(DependencyUpdateResult result)
    {
        var response = new DependencyUpdateJsonResponse(
            SchemaVersion,
            result.ChangedFiles,
            [.. result.Errors.Select(ToErrorJson)]);

        return JsonSerializer.Serialize(response, DependencyOutputJsonContext.Default.DependencyUpdateJsonResponse);
    }

    public static string SerializeUpdateError(DependencyError error)
    {
        var response = new DependencyUpdateJsonResponse(
            SchemaVersion,
            [],
            [ToErrorJson(error)]);

        return JsonSerializer.Serialize(response, DependencyOutputJsonContext.Default.DependencyUpdateJsonResponse);
    }

    private static DependencyErrorJson ToErrorJson(DependencyError error)
        => new(
            error.Code,
            error.Message,
            error.Location is { } loc ? new DependencyLocationJson(loc.File, loc.Line, loc.Column) : null);
}
