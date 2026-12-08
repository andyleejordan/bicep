// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Immutable;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Bicep.Core.Text;

namespace Bicep.Core.Dependencies;

public sealed record JsonStringLiteralLocation(
    string Value,
    int CharStart,
    int CharEnd,
    int Line,
    int Column);

/// <summary>
/// Trim-safe JSONC reader and targeted string-literal editor for bicepconfig.json.
/// Locates string literals with exact UTF-16 character spans and 1-based line/column positions
/// of the opening quote, and replaces only the matched string literal while preserving comments,
/// whitespace, trailing commas, key order, and line endings.
/// </summary>
public static class BicepConfigJsonEditor
{
    private static readonly JsonReaderOptions JsoncReaderOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static JsonStringLiteralLocation? TryFindBicepVersion(string content)
        => TryFindNestedStringProperty(content, "bicep", "version");

    public static JsonStringLiteralLocation? TryFindExtensionEntry(string content, string alias)
        => TryFindNestedStringProperty(content, "extensions", alias);

    public static string ReplaceStringLiteral(string content, JsonStringLiteralLocation location, string newValue)
    {
        var encoded = JsonEncodedText.Encode(newValue, JavaScriptEncoder.UnsafeRelaxedJsonEscaping).ToString();
        return string.Concat(
            content.AsSpan(0, location.CharStart),
            $"\"{encoded}\"".AsSpan(),
            content.AsSpan(location.CharEnd));
    }

    public static string ReplaceStringLiterals(
        string content,
        IEnumerable<(JsonStringLiteralLocation Location, string NewValue)> replacements)
    {
        var ordered = replacements
            .OrderByDescending(x => x.Location.CharStart)
            .ToArray();

        var updated = content;
        foreach (var (location, newValue) in ordered)
        {
            updated = ReplaceStringLiteral(updated, location, newValue);
        }

        return updated;
    }

    private static JsonStringLiteralLocation? TryFindNestedStringProperty(string content, string sectionName, string propertyName)
    {
        var utf8Bytes = Encoding.UTF8.GetBytes(content);
        var lineStarts = TextCoordinateConverter.GetLineStarts(content);
        var reader = new Utf8JsonReader(utf8Bytes, JsoncReaderOptions);

        JsonStringLiteralLocation? lastMatch = null;
        try
        {
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return null;
            }

            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                if (reader.TokenType != JsonTokenType.PropertyName)
                {
                    continue;
                }

                var topProperty = reader.GetString();
                if (!reader.Read())
                {
                    break;
                }

                if (string.Equals(topProperty, sectionName, StringComparison.Ordinal) &&
                    reader.TokenType == JsonTokenType.StartObject)
                {
                    while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                    {
                        if (reader.TokenType != JsonTokenType.PropertyName)
                        {
                            continue;
                        }

                        var childProperty = reader.GetString();
                        if (!reader.Read())
                        {
                            break;
                        }

                        if (string.Equals(childProperty, propertyName, StringComparison.Ordinal))
                        {
                            if (reader.TokenType == JsonTokenType.String)
                            {
                                lastMatch = CreateLocation(ref reader, utf8Bytes, lineStarts);
                                continue;
                            }

                            lastMatch = null;
                        }

                        reader.TrySkip();
                    }
                }
                else
                {
                    reader.TrySkip();
                }
            }
        }
        catch (JsonException)
        {
            return null;
        }

        return lastMatch;
    }

    private static JsonStringLiteralLocation CreateLocation(
        ref Utf8JsonReader reader,
        byte[] utf8Bytes,
        ImmutableArray<int> lineStarts)
    {
        var charStart = Encoding.UTF8.GetCharCount(utf8Bytes, 0, (int)reader.TokenStartIndex);
        var charEnd = Encoding.UTF8.GetCharCount(utf8Bytes, 0, (int)reader.BytesConsumed);
        var (line, column) = TextCoordinateConverter.GetPosition(lineStarts, charStart);
        var value = reader.GetString() ?? string.Empty;

        return new JsonStringLiteralLocation(value, charStart, charEnd, line + 1, column + 1);
    }
}
