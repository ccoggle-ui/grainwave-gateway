// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Collections.Frozen;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Grainwave.LiveGateway.Logging;

/// <summary>
/// Removes credentials from anything written to a log: Authorization and
/// X-Silo-Token headers, separate JSON name/value credential fields, query token
/// parameters, bare bearer tokens, and stream-token path segments, across plain
/// text, JSON, unicode-escaped JSON, and multi-level backslash-escaped JSON.
/// </summary>
public sealed partial class TokenRedactionEnricher
{
    internal const string Redacted = "[redacted]";

    private const int MaxJsonDepth = 8;
    private const int MaxPercentDecodeDepth = 4;
    private const int MaxDocumentDepth = 64;
    private const int MaxEscapedSpanChars = 16384;
    private const int MaxCloseCandidates = 16;

    private static readonly JsonWriterOptions CompactJsonWriterOptions = new()
    {
        Indented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly JsonSerializerOptions RelaxedJsonStringOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly FrozenSet<string> SensitiveKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "authorization",
        "proxy-authorization",
        "x-silo-token",
        "x_silo_token",
        "silo-token",
        "silo_token",
        "silotoken",
        "access_token",
        "accesstoken",
        "refresh_token",
        "refreshtoken",
        "api_key",
        "apikey",
        "x-api-key",
        "token",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> NameDescriptorKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "name",
        "key",
        "header",
        "headername",
        "header_name",
        "field",
        "fieldname",
        "field_name",
        "param",
        "parameter",
        "paramname",
        "param_name",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> ValueDescriptorKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "value",
        "values",
        "val",
        "headervalue",
        "header_value",
        "fieldvalue",
        "field_value",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public string Enrich(string message)
    {
        var scanSteps = 0;
        return string.IsNullOrEmpty(message) ? message : EnrichInternal(message, depth: 0, percentDepth: 0, ref scanSteps);
    }

    internal string EnrichWithWorkCount(string message, out int scanSteps)
    {
        scanSteps = 0;
        return string.IsNullOrEmpty(message) ? message : EnrichInternal(message, depth: 0, percentDepth: 0, ref scanSteps);
    }

    internal static bool IsSensitiveKey(string? key) =>
        !string.IsNullOrEmpty(key) && SensitiveKeys.Contains(key);

    internal static bool IsNameDescriptorKey(string? key) =>
        !string.IsNullOrEmpty(key) && NameDescriptorKeys.Contains(key);

    internal static bool IsValueDescriptorKey(string? key) =>
        !string.IsNullOrEmpty(key) && ValueDescriptorKeys.Contains(key);

    private string EnrichInternal(string message, int depth, int percentDepth, ref int scanSteps)
    {
        if (string.IsNullOrEmpty(message))
        {
            return message;
        }

        var current = SanitizeJsonAndText(message, depth, percentDepth, ref scanSteps);

        if (!ContainsPercentEncoding(current, ref scanSteps))
        {
            return current;
        }

        if (percentDepth >= MaxPercentDecodeDepth)
        {
            return RedactRemainingPercentSpans(current, ref scanSteps);
        }

        var urlRedacted = RedactPercentEncodedUrlTokens(current, ref scanSteps);
        if (!string.Equals(urlRedacted, current, StringComparison.Ordinal))
        {
            // RedactPercentEncodedUrlTokens decodes matched spans/slices in place, which can expose
            // JSON, headers, Bearer tokens, or additional URL segments that were previously hidden
            // behind percent-encoding. Re-sanitize the decoded output before checking whether any
            // percent-encoding remains.
            current = SanitizeJsonAndText(urlRedacted, depth, percentDepth + 1, ref scanSteps);
        }

        if (!ContainsPercentEncoding(current, ref scanSteps))
        {
            return current;
        }

        var decoded = DecodePercentUtf8(current, ref scanSteps);
        if (!string.Equals(decoded, current, StringComparison.Ordinal))
        {
            var redactedDecoded = EnrichInternal(decoded, depth, percentDepth + 1, ref scanSteps);
            if (!string.Equals(redactedDecoded, decoded, StringComparison.Ordinal))
            {
                return redactedDecoded;
            }
        }

        return current;
    }

    private string SanitizeJsonAndText(string text, int depth, int percentDepth, ref int scanSteps)
    {
        var current = depth < MaxJsonDepth
            ? SanitizeJsonAndEmbedded(text, depth, percentDepth, ref scanSteps)
            : text;

        return RedactTextPatterns(current);
    }

    private string RedactTextPatterns(string text)
    {
        var redacted = RedactQuotedHeaders(text);
        redacted = RedactQuotedNameValueFragments(redacted);
        redacted = UnquotedHeaderPattern().Replace(redacted, RedactUnquotedHeader);
        redacted = QueryPattern().Replace(redacted, "${lead}" + Redacted);
        redacted = BearerPattern().Replace(redacted, "Bearer " + Redacted);
        redacted = LiveUpstreamPattern().Replace(redacted, "${lead}" + Redacted + "${sep}" + Redacted + "${sep2}" + Redacted);
        redacted = RecPattern().Replace(redacted, "${lead}" + Redacted);
        return StreamPattern().Replace(redacted, "${lead}" + Redacted);
    }

    private static string RedactUnquotedHeader(Match match) =>
        match.Groups["lead"].Value + Redacted;

    private string SanitizeJsonAndEmbedded(string text, int depth, int percentDepth, ref int scanSteps)
    {
        var trimmed = text.AsSpan().Trim();
        if (trimmed.Length >= 2
            && ((trimmed[0] == '{' && trimmed[^1] == '}')
                || (trimmed[0] == '[' && trimmed[^1] == ']')))
        {
            scanSteps += trimmed.Length;
            if (TryRedactJsonDocument(text, depth, percentDepth, ref scanSteps, out var redactedJson, out _))
            {
                return redactedJson;
            }
        }

        var remainingCloseBraces = 0;
        var remainingCloseBrackets = 0;
        var remainingBackslashes = 0;
        var hasOpenDelimiter = false;

        foreach (var c in text)
        {
            scanSteps++;
            switch (c)
            {
                case '{' or '[':
                    hasOpenDelimiter = true;
                    break;
                case '}':
                    remainingCloseBraces++;
                    break;
                case ']':
                    remainingCloseBrackets++;
                    break;
                case '\\':
                    remainingBackslashes++;
                    break;
            }
        }

        if (!hasOpenDelimiter || (remainingCloseBraces == 0 && remainingCloseBrackets == 0))
        {
            return text;
        }

        var failedScanBudget = Math.Max(MaxEscapedSpanChars, text.Length * 8);
        var flushedCharIndex = 0;
        StringBuilder? output = null;

        for (var i = 0; i < text.Length; i++)
        {
            scanSteps++;
            var ch = text[i];
            switch (ch)
            {
                case '}':
                    remainingCloseBraces--;
                    continue;
                case ']':
                    remainingCloseBrackets--;
                    continue;
                case '\\':
                    remainingBackslashes--;
                    continue;
                case not ('{' or '['):
                    continue;
            }

            var remainingClose = ch == '{' ? remainingCloseBraces : remainingCloseBrackets;
            if (remainingClose == 0)
            {
                continue;
            }

            if (ch == '[' && TrySkipExcessiveOpenBracketRun(text, i, ref scanSteps, out var skipEnd))
            {
                i = skipEnd - 1;
                continue;
            }

            if (TryRedactCompleteJsonAt(text, i, depth, percentDepth, ref failedScanBudget, ref scanSteps, out var charLen, out var redactedSpan, out var changed))
            {
                if (changed)
                {
                    output ??= new StringBuilder(text.Length);
                    output.Append(text, flushedCharIndex, i - flushedCharIndex);
                    output.Append(redactedSpan);
                    flushedCharIndex = i + charLen;
                }

                AdvanceCounts(text, i + 1, i + charLen, ref remainingCloseBraces, ref remainingCloseBrackets, ref remainingBackslashes);
                i += charLen - 1;
                continue;
            }

            if (remainingBackslashes > 0
                && failedScanBudget > 0
                && LooksLikeEscapedJsonStart(text, i)
                && TryRedactEscapedJsonAt(text, i, depth, percentDepth, ref failedScanBudget, ref scanSteps, out var escapedLen, out var redactedEscaped))
            {
                output ??= new StringBuilder(text.Length);
                output.Append(text, flushedCharIndex, i - flushedCharIndex);
                output.Append(redactedEscaped);
                flushedCharIndex = i + escapedLen;
                AdvanceCounts(text, i + 1, i + escapedLen, ref remainingCloseBraces, ref remainingCloseBrackets, ref remainingBackslashes);
                i += escapedLen - 1;
            }
        }

        if (output is null)
        {
            return text;
        }

        if (flushedCharIndex < text.Length)
        {
            output.Append(text, flushedCharIndex, text.Length - flushedCharIndex);
        }

        return output.ToString();
    }

    private static void AdvanceCounts(
        string text,
        int start,
        int endExclusive,
        ref int remainingCloseBraces,
        ref int remainingCloseBrackets,
        ref int remainingBackslashes)
    {
        for (var k = start; k < endExclusive; k++)
        {
            switch (text[k])
            {
                case '}':
                    remainingCloseBraces--;
                    break;
                case ']':
                    remainingCloseBrackets--;
                    break;
                case '\\':
                    remainingBackslashes--;
                    break;
            }
        }
    }

    private static bool TrySkipExcessiveOpenBracketRun(string text, int startIndex, ref int scanSteps, out int nextIndex)
    {
        nextIndex = startIndex;
        var pos = startIndex;
        var brackets = 0;

        while (pos < text.Length)
        {
            scanSteps++;
            var ch = text[pos];
            if (ch == '[')
            {
                brackets++;
                pos++;
                continue;
            }

            if (ch is ' ' or '\t' or '\r' or '\n')
            {
                pos++;
                continue;
            }

            break;
        }

        if (brackets <= MaxDocumentDepth)
        {
            return false;
        }

        // More than MaxDocumentDepth consecutive unclosed '['s cannot belong to any valid
        // JSON document within MaxDocumentDepth. Skip past all but the trailing MaxDocumentDepth
        // brackets so repeated '[' floods complete in O(N).
        var targetToKeep = MaxDocumentDepth;
        var scan = pos;
        while (scan > startIndex && targetToKeep > 0)
        {
            scan--;
            if (text[scan] == '[')
            {
                targetToKeep--;
            }
        }

        if (scan <= startIndex)
        {
            return false;
        }

        nextIndex = scan;
        return true;
    }

    private bool TryRedactCompleteJsonAt(
        string text,
        int charIndex,
        int depth,
        int percentDepth,
        ref int failedScanBudget,
        ref int scanSteps,
        out int charLength,
        out string redactedJson,
        out bool changed)
    {
        charLength = 0;
        redactedJson = string.Empty;
        changed = false;

        if (failedScanBudget <= 0 || !LooksLikeJsonStart(text.AsSpan(), charIndex))
        {
            return false;
        }

        if (!TryFindJsonSpan(text.AsSpan(), charIndex, failedScanBudget, out charLength, out var charsScanned))
        {
            scanSteps += charsScanned;
            failedScanBudget -= Math.Min(failedScanBudget, charsScanned);
            return false;
        }

        scanSteps += charsScanned;
        var jsonSlice = text.Substring(charIndex, charLength);
        if (TryRedactJsonDocument(jsonSlice, depth, percentDepth, ref scanSteps, out redactedJson, out changed))
        {
            return true;
        }

        failedScanBudget -= Math.Min(failedScanBudget, charsScanned);
        return false;
    }

    private static bool LooksLikeJsonStart(ReadOnlySpan<char> span, int startIndex)
    {
        var openChar = span[startIndex];
        var pos = startIndex + 1;
        while (pos < span.Length && span[pos] is ' ' or '\t' or '\r' or '\n')
        {
            pos++;
        }

        if (pos >= span.Length)
        {
            return false;
        }

        var next = span[pos];
        if (openChar == '{')
        {
            return next is '"' or '}';
        }

        return next is ']' or '{' or '[' or '"' or 't' or 'f' or 'n' or '-' or (>= '0' and <= '9');
    }

    private static bool TryFindJsonSpan(
        ReadOnlySpan<char> span,
        int startIndex,
        int maxScanBudget,
        out int length,
        out int charsScanned)
    {
        length = 0;
        charsScanned = 0;

        Span<char> stack = stackalloc char[MaxDocumentDepth];
        var depth = 1;
        stack[0] = span[startIndex] == '{' ? '}' : ']';

        var pos = startIndex + 1;
        while (pos < span.Length)
        {
            if (charsScanned >= maxScanBudget)
            {
                return false;
            }

            var ch = span[pos];
            if (ch == '"')
            {
                pos++;
                charsScanned++;
                while (pos < span.Length)
                {
                    if (charsScanned >= maxScanBudget)
                    {
                        return false;
                    }

                    var sc = span[pos];
                    if (sc == '\\')
                    {
                        if (pos + 1 >= span.Length)
                        {
                            charsScanned++;
                            return false;
                        }

                        pos += 2;
                        charsScanned += 2;
                        continue;
                    }

                    pos++;
                    charsScanned++;
                    if (sc == '"')
                    {
                        break;
                    }
                }

                if (pos > span.Length || (pos == span.Length && span[^1] != '"'))
                {
                    return false;
                }

                continue;
            }

            charsScanned++;
            if (ch == '{')
            {
                if (depth >= MaxDocumentDepth)
                {
                    return false;
                }

                stack[depth++] = '}';
            }
            else if (ch == '[')
            {
                if (depth >= MaxDocumentDepth)
                {
                    return false;
                }

                stack[depth++] = ']';
            }
            else if (ch is '}' or ']')
            {
                if (stack[depth - 1] != ch)
                {
                    return false;
                }

                depth--;
                if (depth == 0)
                {
                    length = pos - startIndex + 1;
                    return true;
                }
            }

            pos++;
        }

        return false;
    }

    private bool TryRedactJsonDocument(string json, int depth, int percentDepth, ref int scanSteps, out string result, out bool changed)
    {
        result = json;
        changed = false;

        if (TryRedactJsonDocumentCore(json, depth, percentDepth, ref scanSteps, out result, out changed))
        {
            return true;
        }

        // If a property name contained an unpaired UTF-16 surrogate escape, JsonProperty.Name
        // throws InvalidOperationException. Replace only unpaired surrogate escapes and retry so
        // redaction never falls back to emitting an unredacted JSON payload.
        var sanitizedJson = SanitizeJsonUnpairedSurrogates(json);
        if (!string.Equals(sanitizedJson, json, StringComparison.Ordinal)
            && TryRedactJsonDocumentCore(sanitizedJson, depth, percentDepth, ref scanSteps, out result, out var retryChanged))
        {
            changed = retryChanged || !string.Equals(result, json, StringComparison.Ordinal);
            return true;
        }

        return false;
    }

    private bool TryRedactJsonDocumentCore(string json, int depth, int percentDepth, ref int scanSteps, out string result, out bool changed)
    {
        result = json;
        changed = false;

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = MaxDocumentDepth });
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            return false;
        }

        using (document)
        {
            using var buffer = new MemoryStream(json.Length);
            using var writer = new Utf8JsonWriter(buffer, CompactJsonWriterOptions);
            try
            {
                WriteRedactedElement(writer, document.RootElement, depth, percentDepth, ref scanSteps, ref changed);
                writer.Flush();
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
            {
                return false;
            }

            if (!changed)
            {
                return true;
            }

            result = Encoding.UTF8.GetString(buffer.GetBuffer(), 0, checked((int)buffer.Length));
            return true;
        }
    }

    private void WriteRedactedElement(Utf8JsonWriter writer, JsonElement element, int depth, int percentDepth, ref int scanSteps, ref bool changed)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                WriteRedactedObject(writer, element, depth, percentDepth, ref scanSteps, ref changed);
                break;

            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                {
                    WriteRedactedElement(writer, item, depth, percentDepth, ref scanSteps, ref changed);
                }
                writer.WriteEndArray();
                break;

            case JsonValueKind.String:
                var raw = GetSafeJsonString(element);
                var sanitized = RedactNestedString(raw, depth + 1, percentDepth, ref scanSteps);
                if (!string.Equals(sanitized, raw, StringComparison.Ordinal))
                {
                    changed = true;
                }
                writer.WriteStringValue(SanitizeUtf16(sanitized));
                break;

            default:
                element.WriteTo(writer);
                break;
        }
    }

    private string RedactNestedString(string text, int nextDepth, int percentDepth, ref int scanSteps)
    {
        if (nextDepth < MaxJsonDepth)
        {
            return EnrichInternal(text, nextDepth, percentDepth, ref scanSteps);
        }

        var redacted = RedactTextPatterns(text);
        return ContainsPercentEncoding(redacted, ref scanSteps)
            ? RedactRemainingPercentSpans(redacted, ref scanSteps)
            : redacted;
    }

    private void WriteRedactedObject(Utf8JsonWriter writer, JsonElement obj, int depth, int percentDepth, ref int scanSteps, ref bool changed)
    {
        var redactValueFields = false;
        foreach (var prop in obj.EnumerateObject())
        {
            if (IsNameDescriptorKey(prop.Name) && IsSensitiveDescriptorJsonValue(prop.Value))
            {
                redactValueFields = true;
                break;
            }
        }

        writer.WriteStartObject();
        foreach (var prop in obj.EnumerateObject())
        {
            var safePropName = SanitizeUtf16(prop.Name);
            var propName = RedactNestedString(safePropName, depth + 1, percentDepth, ref scanSteps);
            if (!string.Equals(propName, prop.Name, StringComparison.Ordinal))
            {
                changed = true;
            }

            writer.WritePropertyName(SanitizeUtf16(propName));

            if (IsSensitiveKey(prop.Name) || (redactValueFields && IsValueDescriptorKey(prop.Name)))
            {
                WriteRedactedSensitiveValue(writer, prop.Value, ref changed);
            }
            else
            {
                WriteRedactedElement(writer, prop.Value, depth, percentDepth, ref scanSteps, ref changed);
            }
        }
        writer.WriteEndObject();
    }

    private static bool IsSensitiveDescriptorJsonValue(JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                return IsSensitiveKey(GetSafeJsonString(value));

            case JsonValueKind.Array:
                foreach (var item in value.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && IsSensitiveKey(GetSafeJsonString(item)))
                    {
                        return true;
                    }
                }

                return false;

            default:
                return false;
        }
    }

    private static void WriteRedactedSensitiveValue(Utf8JsonWriter writer, JsonElement value, ref bool changed)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Null:
                writer.WriteNullValue();
                break;

            case JsonValueKind.String:
                if (!IsRedactedMarker(value))
                {
                    changed = true;
                }
                writer.WriteStringValue(Redacted);
                break;

            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in value.EnumerateArray())
                {
                    WriteRedactedSensitiveValue(writer, item, ref changed);
                }
                writer.WriteEndArray();
                break;

            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var prop in value.EnumerateObject())
                {
                    writer.WritePropertyName(SanitizeUtf16(prop.Name));
                    WriteRedactedSensitiveValue(writer, prop.Value, ref changed);
                }
                writer.WriteEndObject();
                break;

            default:
                changed = true;
                writer.WriteStringValue(Redacted);
                break;
        }
    }

    private static bool IsRedactedMarker(JsonElement value)
    {
        try
        {
            return value.ValueEquals(Redacted);
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static string GetSafeJsonString(JsonElement element)
    {
        try
        {
            return SanitizeUtf16(element.GetString()!);
        }
        catch (InvalidOperationException)
        {
            return UnescapeRawJsonStringWithReplacement(element.GetRawText());
        }
    }

    private static string SanitizeUtf16(string value)
    {
        var hasUnpaired = false;
        for (var i = 0; i < value.Length; i++)
        {
            var ch = value[i];
            if (!char.IsSurrogate(ch))
            {
                continue;
            }

            if (char.IsHighSurrogate(ch)
                && i + 1 < value.Length
                && char.IsLowSurrogate(value[i + 1]))
            {
                i++;
                continue;
            }

            hasUnpaired = true;
            break;
        }

        if (!hasUnpaired)
        {
            return value;
        }

        var sb = new StringBuilder(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            var ch = value[i];
            if (!char.IsSurrogate(ch))
            {
                sb.Append(ch);
                continue;
            }

            if (char.IsHighSurrogate(ch)
                && i + 1 < value.Length
                && char.IsLowSurrogate(value[i + 1]))
            {
                sb.Append(ch);
                sb.Append(value[i + 1]);
                i++;
                continue;
            }

            sb.Append('\uFFFD');
        }

        return sb.ToString();
    }

    private static string UnescapeRawJsonStringWithReplacement(string rawText)
    {
        if (rawText.Length < 2 || rawText[0] != '"' || rawText[^1] != '"')
        {
            return SanitizeUtf16(rawText);
        }

        var sb = new StringBuilder(rawText.Length - 2);
        var limit = rawText.Length - 1;
        var i = 1;

        while (i < limit)
        {
            var ch = rawText[i];
            if (ch != '\\')
            {
                if (char.IsHighSurrogate(ch) && i + 1 < limit && char.IsLowSurrogate(rawText[i + 1]))
                {
                    sb.Append(ch);
                    sb.Append(rawText[i + 1]);
                    i += 2;
                    continue;
                }

                sb.Append(char.IsSurrogate(ch) ? '\uFFFD' : ch);
                i++;
                continue;
            }

            if (i + 1 >= limit)
            {
                sb.Append(ch);
                break;
            }

            var esc = rawText[i + 1];
            switch (esc)
            {
                case '"':
                case '\\':
                case '/':
                    sb.Append(esc);
                    i += 2;
                    break;
                case 'b':
                    sb.Append('\b');
                    i += 2;
                    break;
                case 'f':
                    sb.Append('\f');
                    i += 2;
                    break;
                case 'n':
                    sb.Append('\n');
                    i += 2;
                    break;
                case 'r':
                    sb.Append('\r');
                    i += 2;
                    break;
                case 't':
                    sb.Append('\t');
                    i += 2;
                    break;
                case 'u' when i + 5 < limit && TryParseHex4(rawText.AsSpan(i + 2, 4), out var codeUnit):
                    var decoded = (char)codeUnit;
                    if (char.IsHighSurrogate(decoded))
                    {
                        if (i + 11 < limit
                            && rawText[i + 6] == '\\'
                            && rawText[i + 7] == 'u'
                            && TryParseHex4(rawText.AsSpan(i + 8, 4), out var lowUnit)
                            && char.IsLowSurrogate((char)lowUnit))
                        {
                            sb.Append(decoded);
                            sb.Append((char)lowUnit);
                            i += 12;
                        }
                        else
                        {
                            sb.Append('\uFFFD');
                            i += 6;
                        }
                    }
                    else if (char.IsLowSurrogate(decoded))
                    {
                        sb.Append('\uFFFD');
                        i += 6;
                    }
                    else
                    {
                        sb.Append(decoded);
                        i += 6;
                    }
                    break;
                default:
                    sb.Append(esc);
                    i += 2;
                    break;
            }
        }

        return sb.ToString();
    }

    private static string SanitizeJsonUnpairedSurrogates(string json)
    {
        StringBuilder? sb = null;
        var flushed = 0;
        var i = 0;

        while (i < json.Length)
        {
            var ch = json[i];
            if (char.IsSurrogate(ch))
            {
                if (char.IsHighSurrogate(ch) && i + 1 < json.Length && char.IsLowSurrogate(json[i + 1]))
                {
                    i += 2;
                    continue;
                }

                sb ??= new StringBuilder(json.Length);
                sb.Append(json, flushed, i - flushed);
                sb.Append('\uFFFD');
                i++;
                flushed = i;
                continue;
            }

            if (ch != '\\')
            {
                i++;
                continue;
            }

            var runStart = i;
            while (i < json.Length && json[i] == '\\')
            {
                i++;
            }

            if ((i - runStart) % 2 == 1
                && i + 4 < json.Length
                && json[i] == 'u'
                && TryParseHex4(json.AsSpan(i + 1, 4), out var codeUnit))
            {
                var unitChar = (char)codeUnit;
                if (char.IsHighSurrogate(unitChar))
                {
                    if (i + 10 < json.Length
                        && json[i + 5] == '\\'
                        && json[i + 6] == 'u'
                        && TryParseHex4(json.AsSpan(i + 7, 4), out var lowUnit)
                        && char.IsLowSurrogate((char)lowUnit))
                    {
                        i += 11;
                        continue;
                    }

                    sb ??= new StringBuilder(json.Length);
                    sb.Append(json, flushed, i - flushed);
                    sb.Append("uFFFD");
                    i += 5;
                    flushed = i;
                    continue;
                }

                if (char.IsLowSurrogate(unitChar))
                {
                    sb ??= new StringBuilder(json.Length);
                    sb.Append(json, flushed, i - flushed);
                    sb.Append("uFFFD");
                    i += 5;
                    flushed = i;
                    continue;
                }

                i += 5;
            }
        }

        if (sb is null)
        {
            return json;
        }

        if (flushed < json.Length)
        {
            sb.Append(json, flushed, json.Length - flushed);
        }

        return sb.ToString();
    }

    private static bool TryParseHex4(ReadOnlySpan<char> hex, out ushort value)
    {
        value = 0;
        if (hex.Length != 4)
        {
            return false;
        }

        for (var i = 0; i < 4; i++)
        {
            var c = hex[i];
            int digit;
            if (c is >= '0' and <= '9')
            {
                digit = c - '0';
            }
            else if (c is >= 'a' and <= 'f')
            {
                digit = c - 'a' + 10;
            }
            else if (c is >= 'A' and <= 'F')
            {
                digit = c - 'A' + 10;
            }
            else
            {
                return false;
            }

            value = (ushort)((value << 4) | digit);
        }

        return true;
    }

    private static bool LooksLikeEscapedJsonStart(string text, int index)
    {
        var pos = index + 1;
        while (pos < text.Length && char.IsWhiteSpace(text[pos]))
        {
            pos++;
        }

        if (pos >= text.Length)
        {
            return false;
        }

        if (text[pos] == '\\')
        {
            return true;
        }

        return text[index] == '[' && (text[pos] == '{' || text[pos] == '[');
    }

    private bool TryRedactEscapedJsonAt(
        string text,
        int startIndex,
        int depth,
        int percentDepth,
        ref int failedScanBudget,
        ref int scanSteps,
        out int charLength,
        out string redactedEscaped)
    {
        charLength = 0;
        redactedEscaped = string.Empty;

        var openChar = text[startIndex];
        var closeChar = openChar == '{' ? '}' : ']';
        var limit = Math.Min(text.Length, startIndex + MaxEscapedSpanChars);
        var candidates = 0;
        var seenBackslash = false;

        for (var end = startIndex + 1; end < limit && candidates < MaxCloseCandidates && failedScanBudget > 0; end++)
        {
            scanSteps++;
            failedScanBudget--;
            var ch = text[end];
            if (ch == '\\')
            {
                seenBackslash = true;
                continue;
            }

            if (ch != closeChar)
            {
                continue;
            }

            if (!seenBackslash)
            {
                continue;
            }

            candidates++;
            var candidateLen = end - startIndex + 1;
            scanSteps += candidateLen;
            failedScanBudget -= Math.Min(failedScanBudget, candidateLen);
            var candidate = text.Substring(startIndex, candidateLen);
            if (TryUnwrapRedactAndRewrap(candidate, depth, percentDepth, ref scanSteps, out var redactedCandidate, out var changed))
            {
                charLength = candidate.Length;
                redactedEscaped = changed ? redactedCandidate : candidate;
                return changed;
            }
        }

        return false;
    }

    private bool TryUnwrapRedactAndRewrap(
        string candidate,
        int depth,
        int percentDepth,
        ref int scanSteps,
        out string redactedEscaped,
        out bool changed)
    {
        redactedEscaped = candidate;
        changed = false;

        var current = candidate;
        var layers = 0;
        var maxLayers = MaxJsonDepth - depth;

        while (layers < maxLayers)
        {
            string? unwrapped;
            try
            {
                unwrapped = JsonSerializer.Deserialize<string>("\"" + current + "\"");
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
            {
                var sanitizedCurrent = SanitizeJsonUnpairedSurrogates(current);
                if (string.Equals(sanitizedCurrent, current, StringComparison.Ordinal))
                {
                    return false;
                }

                try
                {
                    unwrapped = JsonSerializer.Deserialize<string>("\"" + sanitizedCurrent + "\"");
                }
                catch (Exception retryEx) when (retryEx is JsonException or InvalidOperationException or ArgumentException)
                {
                    return false;
                }
            }

            if (string.IsNullOrEmpty(unwrapped))
            {
                return false;
            }

            layers++;
            current = SanitizeUtf16(unwrapped);

            var trimmed = current.AsSpan().Trim();
            if (trimmed.Length >= 2
                && ((trimmed[0] == '{' && trimmed[^1] == '}') || (trimmed[0] == '[' && trimmed[^1] == ']'))
                && TryRedactJsonDocument(current, depth + layers, percentDepth, ref scanSteps, out var redactedJson, out changed))
            {
                if (!changed)
                {
                    return true;
                }

                var rewrapped = SanitizeUtf16(redactedJson);
                for (var layer = 0; layer < layers; layer++)
                {
                    var serialized = JsonSerializer.Serialize(SanitizeUtf16(rewrapped), RelaxedJsonStringOptions);
                    rewrapped = serialized[1..^1];
                }

                redactedEscaped = rewrapped;
                return true;
            }
        }

        return false;
    }

    private static bool ContainsPercentEncoding(string text, ref int scanSteps)
    {
        for (var i = 0; i + 2 < text.Length; i++)
        {
            scanSteps++;
            if (text[i] == '%' && IsHexDigit(text[i + 1]) && IsHexDigit(text[i + 2]))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsHexDigit(char c) =>
        c is (>= '0' and <= '9') or (>= 'a' and <= 'f') or (>= 'A' and <= 'F');

    private static bool TryParseHexByte(char hi, char lo, out byte value)
    {
        value = 0;
        if (!TryParseHexDigit(hi, out var highNibble) || !TryParseHexDigit(lo, out var lowNibble))
        {
            return false;
        }

        value = (byte)((highNibble << 4) | lowNibble);
        return true;
    }

    private static bool TryParseHexDigit(char c, out int digit)
    {
        if (c is >= '0' and <= '9')
        {
            digit = c - '0';
            return true;
        }

        if (c is >= 'a' and <= 'f')
        {
            digit = c - 'a' + 10;
            return true;
        }

        if (c is >= 'A' and <= 'F')
        {
            digit = c - 'A' + 10;
            return true;
        }

        digit = 0;
        return false;
    }

    private static string DecodePercentUtf8(string text, ref int scanSteps)
    {
        var sb = new StringBuilder(text.Length);
        var decoder = Encoding.UTF8.GetDecoder();
        Span<byte> byteBuffer = stackalloc byte[256];
        Span<char> charBuffer = stackalloc char[512];
        var byteCount = 0;

        for (var i = 0; i < text.Length; i++)
        {
            scanSteps++;
            if (text[i] == '%'
                && i + 2 < text.Length
                && TryParseHexByte(text[i + 1], text[i + 2], out var value))
            {
                byteBuffer[byteCount++] = value;
                i += 2;
                scanSteps += 2;

                if (byteCount == byteBuffer.Length)
                {
                    FlushUtf8Bytes(decoder, byteBuffer, byteCount, charBuffer, sb, flush: false);
                    byteCount = 0;
                }

                continue;
            }

            if (byteCount > 0)
            {
                FlushUtf8Bytes(decoder, byteBuffer, byteCount, charBuffer, sb, flush: true);
                byteCount = 0;
            }

            var ch = text[i];
            if (char.IsHighSurrogate(ch) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                sb.Append(ch);
                sb.Append(text[i + 1]);
                i++;
                scanSteps++;
                continue;
            }

            sb.Append(char.IsSurrogate(ch) ? '\uFFFD' : ch);
        }

        if (byteCount > 0)
        {
            FlushUtf8Bytes(decoder, byteBuffer, byteCount, charBuffer, sb, flush: true);
        }

        return sb.ToString();
    }

    private static void FlushUtf8Bytes(
        Decoder decoder,
        ReadOnlySpan<byte> byteBuffer,
        int byteCount,
        Span<char> charBuffer,
        StringBuilder sb,
        bool flush)
    {
        var bytes = byteBuffer[..byteCount];
        while (true)
        {
            decoder.Convert(bytes, charBuffer, flush, out var bytesUsed, out var charsUsed, out var completed);
            if (charsUsed > 0)
            {
                sb.Append(charBuffer[..charsUsed]);
            }

            if (completed)
            {
                break;
            }

            bytes = bytes[bytesUsed..];
        }
    }

    private static string RedactPercentEncodedUrlTokens(string text, ref int scanSteps)
    {
        StringBuilder? output = null;
        var flushed = 0;
        var i = 0;

        while (i < text.Length)
        {
            scanSteps++;
            if (IsPercentSpanDelimiter(text[i]))
            {
                i++;
                continue;
            }

            var spanStart = i;
            var hasPercent = false;
            while (i < text.Length && !IsPercentSpanDelimiter(text[i]))
            {
                scanSteps++;
                if (text[i] == '%'
                    && i + 2 < text.Length
                    && IsHexDigit(text[i + 1])
                    && IsHexDigit(text[i + 2]))
                {
                    hasPercent = true;
                }

                i++;
            }

            if (!hasPercent)
            {
                continue;
            }

            var span = text.Substring(spanStart, i - spanStart);
            var redactedSpan = RedactPercentUrlSpan(span, ref scanSteps);
            if (!string.Equals(redactedSpan, span, StringComparison.Ordinal))
            {
                output ??= new StringBuilder(text.Length);
                output.Append(text, flushed, spanStart - flushed);
                output.Append(redactedSpan);
                flushed = i;
            }
        }

        if (output is null)
        {
            return text;
        }

        if (flushed < text.Length)
        {
            output.Append(text, flushed, text.Length - flushed);
        }

        return output.ToString();
    }

    private static string RedactPercentUrlSpan(string span, ref int scanSteps)
    {
        var current = RedactPercentQuerySlices(span, ref scanSteps);

        if (ContainsPercentEncoding(current, ref scanSteps))
        {
            var decoded = DecodePercentUtf8(current, ref scanSteps);
            var streamRedacted = StreamPatternNoSpace().Replace(decoded, "${lead}" + Redacted);
            streamRedacted = RecPatternNoSpace().Replace(streamRedacted, "${lead}" + Redacted);
            if (!string.Equals(streamRedacted, decoded, StringComparison.Ordinal))
            {
                return streamRedacted;
            }
        }

        return current;
    }

    private static string RedactPercentQuerySlices(string span, ref int scanSteps)
    {
        StringBuilder? output = null;
        var flushed = 0;
        var sliceStart = 0;

        for (var i = 0; i <= span.Length; i++)
        {
            if (i < span.Length && span[i] != '&')
            {
                continue;
            }

            if (i > sliceStart)
            {
                var slice = span.Substring(sliceStart, i - sliceStart);
                if (ContainsPercentEncoding(slice, ref scanSteps))
                {
                    var decodedSlice = DecodePercentUtf8(slice, ref scanSteps);
                    var queryRedacted = QueryPatternNoAmpOrSpace().Replace(decodedSlice, "${lead}" + Redacted);
                    if (!string.Equals(queryRedacted, decodedSlice, StringComparison.Ordinal))
                    {
                        // Replacing a query slice decodes its percent-encoded spaces too, so redact any
                        // stream segment in the same decoded slice before spaces split it.
                        var sliceRedacted = StreamPatternNoSpace().Replace(queryRedacted, "${lead}" + Redacted);
                        sliceRedacted = RecPatternNoSpace().Replace(sliceRedacted, "${lead}" + Redacted);
                        output ??= new StringBuilder(span.Length);
                        output.Append(span, flushed, sliceStart - flushed);
                        output.Append(sliceRedacted);
                        flushed = i;
                    }
                }
            }

            sliceStart = i;
        }

        if (output is null)
        {
            return span;
        }

        if (flushed < span.Length)
        {
            output.Append(span, flushed, span.Length - flushed);
        }

        return output.ToString();
    }

    private static string RedactRemainingPercentSpans(string text, ref int scanSteps)
    {
        StringBuilder? output = null;
        var flushed = 0;
        var i = 0;

        while (i < text.Length)
        {
            scanSteps++;
            if (IsPercentSpanDelimiter(text[i]))
            {
                i++;
                continue;
            }

            var spanStart = i;
            var hasPercent = false;
            while (i < text.Length && !IsPercentSpanDelimiter(text[i]))
            {
                scanSteps++;
                if (text[i] == '%'
                    && i + 2 < text.Length
                    && IsHexDigit(text[i + 1])
                    && IsHexDigit(text[i + 2]))
                {
                    hasPercent = true;
                }

                i++;
            }

            if (hasPercent)
            {
                output ??= new StringBuilder(text.Length);
                output.Append(text, flushed, spanStart - flushed);
                output.Append(Redacted);
                flushed = i;
            }
        }

        if (output is null)
        {
            return text;
        }

        if (flushed < text.Length)
        {
            output.Append(text, flushed, text.Length - flushed);
        }

        return output.ToString();
    }

    private static bool IsPercentSpanDelimiter(char ch) =>
        char.IsWhiteSpace(ch) || ch is '"' or '\'' or '\\' or '#';

    private static string RedactQuotedHeaders(string text)
    {
        var matches = QuotedHeaderLeadPattern().Matches(text);
        if (matches.Count == 0)
        {
            return text;
        }

        return ReplaceQuotedMatches(text, matches, redactUnclosed: true, static (_, _) => true);
    }

    private static string RedactQuotedNameValueFragments(string text)
    {
        var result = text;

        var forwardMatches = QuotedNameThenValueLeadPattern().Matches(result);
        if (forwardMatches.Count > 0)
        {
            result = ReplaceQuotedMatches(result, forwardMatches, redactUnclosed: true, static (_, _) => true);
        }

        var reverseMatches = QuotedValueLeadPattern().Matches(result);
        if (reverseMatches.Count > 0)
        {
            result = ReplaceQuotedMatches(
                result,
                reverseMatches,
                redactUnclosed: false,
                static (source, closeEnd) => TrailingSensitiveNamePattern().IsMatch(source, closeEnd));
        }

        return result;
    }

    private static string ReplaceQuotedMatches(
        string text,
        MatchCollection matches,
        bool redactUnclosed,
        Func<string, int, bool> shouldRedactWhenClosed)
    {
        StringBuilder? output = null;
        var cursor = 0;

        foreach (Match match in matches)
        {
            if (match.Index < cursor)
            {
                continue;
            }

            var openGroup = match.Groups["open"];
            var valueStart = openGroup.Index + openGroup.Length;

            if (TryFindClosingQuote(text, valueStart, openGroup.Value, out var closeStart, out var closeEnd))
            {
                if (!shouldRedactWhenClosed(text, closeEnd))
                {
                    continue;
                }

                output ??= new StringBuilder(text.Length);
                output.Append(text, cursor, valueStart - cursor);
                output.Append(Redacted);
                output.Append(text, closeStart, closeEnd - closeStart);
                cursor = closeEnd;
            }
            else if (redactUnclosed)
            {
                var unclosedEnd = FindUnclosedLineEnd(text, valueStart);
                output ??= new StringBuilder(text.Length);
                output.Append(text, cursor, valueStart - cursor);
                output.Append(Redacted);
                cursor = unclosedEnd;
            }
        }

        if (output is null)
        {
            return text;
        }

        if (cursor < text.Length)
        {
            output.Append(text, cursor, text.Length - cursor);
        }

        return output.ToString();
    }

    private static bool TryFindClosingQuote(
        string text,
        int valueStart,
        string openQuote,
        out int closeStart,
        out int closeEnd)
    {
        closeStart = -1;
        closeEnd = -1;

        var isUnicodeDouble = openQuote.EndsWith("\\u0022", StringComparison.OrdinalIgnoreCase);
        var isUnicodeSingle = openQuote.EndsWith("\\u0027", StringComparison.OrdinalIgnoreCase);

        if (isUnicodeDouble || isUnicodeSingle)
        {
            var suffix = isUnicodeDouble ? "u0022" : "u0027";
            var totalBs = openQuote.Length - suffix.Length;
            var pos = valueStart;

            while (pos < text.Length)
            {
                if (text[pos] != '\\')
                {
                    pos++;
                    continue;
                }

                var runStart = pos;
                while (pos < text.Length && text[pos] == '\\')
                {
                    pos++;
                }

                var runLen = pos - runStart;
                if (pos + suffix.Length <= text.Length
                    && text.AsSpan(pos, suffix.Length).Equals(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    if (runLen >= totalBs && (runLen - totalBs) % (2 * totalBs) == 0)
                    {
                        closeStart = pos - totalBs;
                        closeEnd = pos + suffix.Length;
                        return true;
                    }

                    pos += suffix.Length;
                }
            }

            return false;
        }

        var quoteChar = openQuote[^1];
        var bs = openQuote.Length - 1;
        var index = valueStart;

        while (index < text.Length)
        {
            var ch = text[index];
            if (ch == quoteChar && bs == 0)
            {
                closeStart = index;
                closeEnd = index + 1;
                return true;
            }

            if (ch == '\\')
            {
                var runStart = index;
                while (index < text.Length && text[index] == '\\')
                {
                    index++;
                }

                var runLen = index - runStart;
                if (index < text.Length && text[index] == quoteChar)
                {
                    if (runLen >= bs && (runLen - bs) % (2 * (bs + 1)) == 0)
                    {
                        closeStart = index - bs;
                        closeEnd = index + 1;
                        return true;
                    }

                    index++;
                }

                continue;
            }

            index++;
        }

        return false;
    }

    private static int FindUnclosedLineEnd(string text, int start)
    {
        var pos = start;
        while (pos < text.Length && text[pos] is not ('\r' or '\n'))
        {
            pos++;
        }

        return pos;
    }

    [GeneratedRegex(
        "(?i)(?<lead>(?:(?:(?<![A-Za-z0-9_])|(?<=\\\\u002[27]))|(?:\\\\*(?:\"|'|\\\\u0022|\\\\u0027)))"
        + "(?:authorization|proxy-authorization|x-silo-token|x_silo_token|x-api-key)(?![A-Za-z0-9_-])"
        + "(?:\\\\*(?:\"|'|\\\\u0022|\\\\u0027))?\\s*(?::|=|\\\\u003[ad])\\s*)"
        + "(?:bearer\\s+)?"
        + "(?<open>\\\\*(?:\"|'|\\\\u0022|\\\\u0027))",
        RegexOptions.Compiled)]
    private static partial Regex QuotedHeaderLeadPattern();

    [GeneratedRegex(
        "(?i)(?<lead>\\\\*(?:\"|'|\\\\u0022|\\\\u0027)(?:name|key|header(?:_?name)?|field(?:_?name)?|param(?:eter|_?name)?)\\\\*(?:\"|'|\\\\u0022|\\\\u0027)"
        + "\\s*(?::|=|\\\\u003[ad])\\s*"
        + "\\\\*(?:\"|'|\\\\u0022|\\\\u0027)(?:authorization|proxy-authorization|x-silo-token|x_silo_token|silo_?token|access_?token|refresh_?token|api_?key|x-api-key|token)\\\\*(?:\"|'|\\\\u0022|\\\\u0027)"
        + "[^{}]{0,256},\\s*"
        + "\\\\*(?:\"|'|\\\\u0022|\\\\u0027)(?:value|values|val|header_?value|field_?value)\\\\*(?:\"|'|\\\\u0022|\\\\u0027)"
        + "\\s*(?::|=|\\\\u003[ad])\\s*)"
        + "(?<open>\\\\*(?:\"|'|\\\\u0022|\\\\u0027))",
        RegexOptions.Compiled)]
    private static partial Regex QuotedNameThenValueLeadPattern();

    [GeneratedRegex(
        "(?i)(?<lead>\\\\*(?:\"|'|\\\\u0022|\\\\u0027)(?:value|values|val|header_?value|field_?value)\\\\*(?:\"|'|\\\\u0022|\\\\u0027)"
        + "\\s*(?::|=|\\\\u003[ad])\\s*)"
        + "(?<open>\\\\*(?:\"|'|\\\\u0022|\\\\u0027))",
        RegexOptions.Compiled)]
    private static partial Regex QuotedValueLeadPattern();

    [GeneratedRegex(
        "\\G(?i)[^{}]{0,256},\\s*"
        + "\\\\*(?:\"|'|\\\\u0022|\\\\u0027)(?:name|key|header(?:_?name)?|field(?:_?name)?|param(?:eter|_?name)?)\\\\*(?:\"|'|\\\\u0022|\\\\u0027)"
        + "\\s*(?::|=|\\\\u003[ad])\\s*"
        + "\\\\*(?:\"|'|\\\\u0022|\\\\u0027)(?:authorization|proxy-authorization|x-silo-token|x_silo_token|silo_?token|access_?token|refresh_?token|api_?key|x-api-key|token)\\\\*(?:\"|'|\\\\u0022|\\\\u0027)",
        RegexOptions.Compiled)]
    private static partial Regex TrailingSensitiveNamePattern();

    [GeneratedRegex(
        "(?i)(?<lead>(?:(?:(?<![A-Za-z0-9_])|(?<=\\\\u002[27]))|(?:\\\\*(?:\"|'|\\\\u0022|\\\\u0027)))"
        + "(?:authorization|proxy-authorization|x-silo-token|x_silo_token|x-api-key)(?![A-Za-z0-9_-])"
        + "(?:\\\\*(?:\"|'|\\\\u0022|\\\\u0027))?\\s*(?::|=|\\\\u003[ad])\\s*)"
        + "(?:bearer\\s+)?"
        + "(?!\\\\*(?:\"|'|\\\\u0022|\\\\u0027))"
        + "(?<value>[^\\r\\n]+(?:\\r?\\n(?>[ \\t]+)(?!(?:at |--->? |--- End of ))[^\\r\\n]*)*)",
        RegexOptions.Compiled)]
    private static partial Regex UnquotedHeaderPattern();

    [GeneratedRegex("(?i)\\bbearer\\s+[A-Za-z0-9\\-._~+/]+=*", RegexOptions.Compiled)]
    private static partial Regex BearerPattern();

    [GeneratedRegex(
        "(?i)(?<lead>(?:[?&]|\\\\u0026|%3f|%26)(?:access_token|refresh_token|token|api_key|apikey|x-silo-token|x_silo_token|silo-token|silo_token|silotoken|accesstoken|refreshtoken|x-api-key)(?:=|\\\\u003d|%3d))[^&\\s\"'#\\\\]+",
        RegexOptions.Compiled)]
    private static partial Regex QueryPattern();

    [GeneratedRegex(
        "(?i)(?<lead>(?:[?&]|\\\\u0026)(?:access_token|refresh_token|token|api_key|apikey|x-silo-token|x_silo_token|silo-token|silo_token|silotoken|accesstoken|refreshtoken|x-api-key)(?:=|\\\\u003d))[^\"'#\\\\]+",
        RegexOptions.Compiled)]
    private static partial Regex QueryPatternNoAmpOrSpace();

    [GeneratedRegex("(?i)(?<lead>(?:\\\\/|/|\\\\|\\\\u002f|%2f|%5c)live(?:\\\\/|/|\\\\|\\\\u002f|%2f|%5c))[^\\s\"'?#\\\\/]+(?<sep>\\\\/|/|\\\\|\\\\u002f|%2f|%5c)[^\\s\"'?#\\\\/]+(?<sep2>\\\\/|/|\\\\|\\\\u002f|%2f|%5c)[^\\s\"'?#\\\\/]+", RegexOptions.Compiled)]
    private static partial Regex LiveUpstreamPattern();

    [GeneratedRegex("(?i)(?<lead>(?:\\\\/|/|\\\\|\\\\u002f|%2f|%5c)stream(?:\\\\/|/|\\\\|\\\\u002f|%2f|%5c))[^\\s\"'?#\\\\]+", RegexOptions.Compiled)]
    private static partial Regex StreamPattern();

    [GeneratedRegex("(?i)(?<lead>(?:\\\\/|/|\\\\|\\\\u002f)stream(?:\\\\/|/|\\\\|\\\\u002f))[^\"'?#\\\\]+", RegexOptions.Compiled)]
    private static partial Regex StreamPatternNoSpace();

    [GeneratedRegex("(?i)(?<lead>(?:\\\\/|/|\\\\|\\\\u002f|%2f|%5c)rec(?:\\\\/|/|\\\\|\\\\u002f|%2f|%5c))[^\\s\"'?#\\\\/]+", RegexOptions.Compiled)]
    private static partial Regex RecPattern();

    [GeneratedRegex("(?i)(?<lead>(?:\\\\/|/|\\\\|\\\\u002f)rec(?:\\\\/|/|\\\\|\\\\u002f))[^\"'?#\\\\/]+", RegexOptions.Compiled)]
    private static partial Regex RecPatternNoSpace();
}
