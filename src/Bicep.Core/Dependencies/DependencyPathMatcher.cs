// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Immutable;
using System.Text;
using System.Text.RegularExpressions;
using Bicep.IO.Abstraction;

namespace Bicep.Core.Dependencies;

/// <summary>
/// Normalizes file URIs to forward-slash paths relative to the working directory (including "../" when outside it)
/// and matches glob patterns against those normalized paths.
/// </summary>
public static class DependencyPathMatcher
{
    public static string GetNormalizedRelativePath(IOUri fileUri, IOUri workingDirectoryUri)
    {
        var dirUri = workingDirectoryUri.Path.EndsWith('/')
            ? workingDirectoryUri
            : new IOUri(workingDirectoryUri.Scheme, workingDirectoryUri.Authority, workingDirectoryUri.Path + "/");

        var relative = fileUri.GetPathRelativeTo(dirUri).Replace('\\', '/');
        if (relative.StartsWith("./", StringComparison.Ordinal))
        {
            relative = relative[2..];
        }

        return relative;
    }

    public static Func<string, bool> CreateExclusionPredicate(ImmutableArray<string> excludePatterns)
    {
        if (excludePatterns.IsDefaultOrEmpty)
        {
            return _ => false;
        }

        var regexes = excludePatterns
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(CompileGlobRegex)
            .ToImmutableArray();

        if (regexes.IsEmpty)
        {
            return _ => false;
        }

        return normalizedPath =>
        {
            foreach (var regex in regexes)
            {
                if (regex.IsMatch(normalizedPath))
                {
                    return true;
                }
            }

            return false;
        };
    }

    private static Regex CompileGlobRegex(string pattern)
    {
        var normalized = pattern.Replace('\\', '/');
        if (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            normalized = normalized[2..];
        }

        var sb = new StringBuilder("^");
        for (var i = 0; i < normalized.Length; i++)
        {
            var c = normalized[i];
            if (c == '*')
            {
                if (i + 1 < normalized.Length && normalized[i + 1] == '*')
                {
                    if (i + 2 < normalized.Length && normalized[i + 2] == '/')
                    {
                        // "**/": zero or more directory segments
                        sb.Append("(?:.*/)?");
                        i += 2;
                    }
                    else
                    {
                        sb.Append(".*");
                        i++;
                    }
                }
                else
                {
                    sb.Append("[^/]*");
                }
            }
            else if (c == '?')
            {
                sb.Append("[^/]");
            }
            else
            {
                sb.Append(Regex.Escape(c.ToString()));
            }
        }

        sb.Append('$');
        var options = OperatingSystem.IsWindows()
            ? RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
            : RegexOptions.CultureInvariant;
        return new Regex(sb.ToString(), options);
    }
}
