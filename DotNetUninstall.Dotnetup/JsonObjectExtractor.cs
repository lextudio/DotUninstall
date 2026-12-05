using System.Text.Json;

namespace DotNetUninstall.Dotnetup;

/// <summary>
/// Pulls the JSON document out of a CLI's standard output.
/// </summary>
/// <remarks>
/// A tool may print a banner, a warning or progress text around its JSON payload, and
/// <c>dotnetup list</c> has no option to suppress that. Scanning for the first balanced object
/// (respecting string literals and escapes) is more robust than assuming the payload starts at
/// offset zero, and still returns nothing rather than something malformed.
/// </remarks>
internal static class JsonObjectExtractor
{
    public static bool TryExtract(string output, out string json)
    {
        json = string.Empty;

        if (string.IsNullOrWhiteSpace(output))
        {
            return false;
        }

        var start = output.IndexOf('{');
        if (start < 0)
        {
            return false;
        }

        var depth = 0;
        var inString = false;
        var escaped = false;

        for (var index = start; index < output.Length; index++)
        {
            var character = output[index];

            if (inString)
            {
                if (escaped)
                {
                    escaped = false;
                }
                else if (character == '\\')
                {
                    escaped = true;
                }
                else if (character == '"')
                {
                    inString = false;
                }

                continue;
            }

            switch (character)
            {
                case '"':
                    inString = true;
                    break;

                case '{':
                    depth++;
                    break;

                case '}':
                    depth--;
                    if (depth == 0)
                    {
                        var candidate = output[start..(index + 1)];
                        if (IsValidJsonObject(candidate))
                        {
                            json = candidate;
                            return true;
                        }

                        return false;
                    }

                    break;
            }
        }

        return false;
    }

    private static bool IsValidJsonObject(string candidate)
    {
        try
        {
            using var document = JsonDocument.Parse(candidate);
            return document.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
