// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Immutable;
using System.Text;
using Bicep.Core.Dependencies;
using Bicep.Core.SemanticVersioning;
using Semver;

namespace Bicep.Cli.Helpers.Dependencies;

public static class DependencyHumanFormatter
{
    private sealed record OutdatedRow(
        string Source,
        string Dependency,
        string Current,
        string Latest);

    public static string FormatOutdated(DependencyDiscoveryResult result)
    {
        var artifactRows = new List<OutdatedRow>();
        var cliRows = new List<OutdatedRow>();

        foreach (var dependency in result.Dependencies)
        {
            var parsedVersions = StrictSemVer.ParseAndSortAscending(dependency.Versions.Select(v => v.Version));

            foreach (var occurrence in dependency.Occurrences)
            {
                if (!string.Equals(occurrence.Status, DependencyOccurrenceStatus.Checked, StringComparison.Ordinal) ||
                    occurrence.Version is not { } currentVersion ||
                    !StrictSemVer.TryParse(currentVersion, out var currentSemVer))
                {
                    continue;
                }

                var latest = FindLatestApplicableVersion(currentSemVer, parsedVersions);
                if (latest is null)
                {
                    continue;
                }

                var source = $"{occurrence.Location.File}:{occurrence.Location.Line}";
                var row = new OutdatedRow(source, dependency.Name, currentVersion, latest);
                if (string.Equals(dependency.Kind, DependencyKind.Cli, StringComparison.Ordinal))
                {
                    cliRows.Add(row);
                }
                else
                {
                    artifactRows.Add(row);
                }
            }
        }

        if (artifactRows.Count == 0 && cliRows.Count == 0)
        {
            return "No newer versions found." + Environment.NewLine;
        }

        var sb = new StringBuilder();
        var wroteSection = false;

        if (artifactRows.Count > 0)
        {
            AppendSection(sb, "Artifacts", artifactRows);
            wroteSection = true;
        }

        if (cliRows.Count > 0)
        {
            if (wroteSection)
            {
                sb.AppendLine();
            }

            AppendSection(sb, "Bicep CLI", cliRows);
        }

        return sb.ToString();
    }

    public static string FormatUpdate(DependencyUpdateResult result)
    {
        var sb = new StringBuilder();
        foreach (var change in result.Changes)
        {
            sb.AppendLine($"Updated {change.Dependency} {change.OldVersion} -> {change.NewVersion} in {change.File}");
        }

        return sb.ToString();
    }

    public static string FormatError(DependencyError error)
    {
        if (error.Location is { } loc)
        {
            return $"{loc.File}({loc.Line},{loc.Column}) : Error {error.Code}: {error.Message}";
        }

        return $"Error {error.Code}: {error.Message}";
    }

    private static string? FindLatestApplicableVersion(
        SemVersion current,
        ImmutableArray<(string Version, SemVersion SemVersion)> availableVersionsAscending)
    {
        var allowPrerelease = current.IsPrerelease;
        for (var i = availableVersionsAscending.Length - 1; i >= 0; i--)
        {
            var (raw, parsed) = availableVersionsAscending[i];
            if (!allowPrerelease && parsed.IsPrerelease)
            {
                continue;
            }

            if (StrictSemVer.ComparePrecedence(parsed, current) > 0)
            {
                return raw;
            }

            // Since versions are sorted ascending, once we reach <= current, no earlier entry can be newer.
            break;
        }

        return null;
    }

    private static void AppendSection(StringBuilder sb, string title, IReadOnlyList<OutdatedRow> rows)
    {
        sb.AppendLine(title);

        const string sourceHeader = "Source";
        const string dependencyHeader = "Dependency";
        const string currentHeader = "Current";
        const string latestHeader = "Latest";

        var sourceWidth = Math.Max(sourceHeader.Length, rows.Max(r => r.Source.Length));
        var dependencyWidth = Math.Max(dependencyHeader.Length, rows.Max(r => r.Dependency.Length));
        var currentWidth = Math.Max(currentHeader.Length, rows.Max(r => r.Current.Length));

        sb.AppendLine(
            $"{sourceHeader.PadRight(sourceWidth)}  {dependencyHeader.PadRight(dependencyWidth)}  {currentHeader.PadRight(currentWidth)}  {latestHeader}");

        foreach (var row in rows)
        {
            sb.AppendLine(
                $"{row.Source.PadRight(sourceWidth)}  {row.Dependency.PadRight(dependencyWidth)}  {row.Current.PadRight(currentWidth)}  {row.Latest}");
        }
    }
}
