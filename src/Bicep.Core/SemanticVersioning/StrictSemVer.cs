// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using Semver;

namespace Bicep.Core.SemanticVersioning;

/// <summary>
/// Strict SemVer 2.0 parsing and precedence comparison shared by linter rules and dependency discovery.
/// Does not apply prerelease selection policies; callers filter prereleases according to their own rules.
/// </summary>
public static class StrictSemVer
{
    public static bool TryParse(string? value, [NotNullWhen(true)] out SemVersion? version)
        => SemVersion.TryParse(value, SemVersionStyles.Strict, out version);

    public static int ComparePrecedence(SemVersion left, SemVersion right)
        => left.ComparePrecedenceTo(right);

    public static bool TryComparePrecedence(string? left, string? right, out int comparison)
    {
        if (TryParse(left, out var parsedLeft) && TryParse(right, out var parsedRight))
        {
            comparison = parsedLeft.ComparePrecedenceTo(parsedRight);
            return true;
        }

        comparison = 0;
        return false;
    }

    /// <summary>
    /// Returns all strict SemVer entries from <paramref name="availableVersions"/> whose precedence is greater than
    /// <paramref name="currentVersion"/>, ordered from newest to oldest. Non-SemVer entries are ignored.
    /// </summary>
    public static ImmutableArray<string> GetNewerVersions(IEnumerable<string> availableVersions, string currentVersion)
    {
        if (!TryParse(currentVersion, out var parsedCurrent))
        {
            return [];
        }

        return [.. ParseAll(availableVersions)
            .Where(entry => entry.SemVersion.ComparePrecedenceTo(parsedCurrent) > 0)
            .OrderByDescending(entry => entry.SemVersion, SemVersion.PrecedenceComparer)
            .Select(entry => entry.Version)];
    }

    /// <summary>
    /// Parses all strict SemVer entries from <paramref name="availableVersions"/>, ignoring non-SemVer tags,
    /// and returns them ordered by ascending SemVer precedence.
    /// </summary>
    public static ImmutableArray<(string Version, SemVersion SemVersion)> ParseAndSortAscending(IEnumerable<string> availableVersions)
        => [.. ParseAll(availableVersions)
            .OrderBy(entry => entry.SemVersion, SemVersion.PrecedenceComparer)];

    private static IEnumerable<(string Version, SemVersion SemVersion)> ParseAll(IEnumerable<string> availableVersions)
    {
        foreach (var candidate in availableVersions)
        {
            if (TryParse(candidate, out var parsed))
            {
                yield return (candidate, parsed);
            }
        }
    }
}
