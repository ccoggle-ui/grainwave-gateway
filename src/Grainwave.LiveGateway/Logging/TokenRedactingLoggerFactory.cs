// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Collections;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace Grainwave.LiveGateway.Logging;

/// <summary>
/// Applies <see cref="TokenRedactionEnricher"/> to the formatted message, every
/// structured scope value and the exception text. Structured providers serialize scope
/// state and exceptions themselves, so redacting only the message would leak a token in
/// a request-path scope or an exception message.
/// </summary>
internal sealed class RedactingLogger(ILogger inner, TokenRedactionEnricher enricher) : ILogger
{
    private const int MaxScopeEntries = 64;

    private const int MaxScopeValueLength = 4096;

    private static readonly JsonSerializerOptions ScopeValueJson = new()
    {
        MaxDepth = 8,
        ReferenceHandler = ReferenceHandler.IgnoreCycles,
    };

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => inner.BeginScope(RedactScope(state));

    public bool IsEnabled(LogLevel logLevel) => inner.IsEnabled(logLevel);

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        var message = enricher.Enrich(formatter(state, exception));
        var safeException = RedactException(exception, ref message);

        inner.Log(logLevel, eventId, message, safeException, static (value, _) => value);
    }

    /// <summary>
    /// Returns the exception unchanged when it carries no credential. Otherwise the
    /// exception object is withheld and its redacted text is folded into the message, so
    /// the stack trace is still logged without the credential.
    /// </summary>
    private Exception? RedactException(Exception? exception, ref string message)
    {
        if (exception is null)
        {
            return null;
        }

        var text = exception.ToString();
        var redacted = enricher.Enrich(text);
        if (string.Equals(text, redacted, StringComparison.Ordinal))
        {
            return exception;
        }

        message = message + Environment.NewLine + redacted;
        return null;
    }

    /// <summary>
    /// Converts structured scope state into a key/value list whose values are already
    /// redacted strings. Structured providers serialize whatever they receive, so an
    /// arbitrary object (a Uri, a path, a nested dictionary or an anonymous type) is
    /// flattened to its JSON text, redacted and bounded instead of being handed through.
    /// Non-structured state is redacted as text.
    /// </summary>
    private object RedactScope<TState>(TState state)
        where TState : notnull
    {
        if (state is not IEnumerable<KeyValuePair<string, object?>> pairs)
        {
            return RedactScopeValue(state) ?? string.Empty;
        }

        var rawEntries = new List<KeyValuePair<string, object?>>();
        var truncated = false;
        var hasSensitiveDescriptor = false;

        foreach (var pair in pairs)
        {
            if (rawEntries.Count == MaxScopeEntries)
            {
                truncated = true;
                break;
            }

            if (TokenRedactionEnricher.IsNameDescriptorKey(pair.Key)
                && IsSensitiveDescriptorValue(pair.Value))
            {
                hasSensitiveDescriptor = true;
            }

            rawEntries.Add(pair);
        }

        var redacted = new List<KeyValuePair<string, object?>>(rawEntries.Count + (truncated ? 1 : 0));
        foreach (var pair in rawEntries)
        {
            var safeKey = enricher.Enrich(pair.Key);
            var safeValue = TokenRedactionEnricher.IsSensitiveKey(pair.Key)
                || (hasSensitiveDescriptor && TokenRedactionEnricher.IsValueDescriptorKey(pair.Key))
                    ? (pair.Value is null ? null : TokenRedactionEnricher.Redacted)
                    : RedactScopeValue(pair.Value);

            redacted.Add(new(safeKey, safeValue));
        }

        if (truncated)
        {
            redacted.Add(new("[scope-truncated]", true));
        }

        return new RedactedScopeState(redacted.ToArray());
    }

    private static bool IsSensitiveDescriptorValue(object? value) => value switch
    {
        null => false,
        string name => TokenRedactionEnricher.IsSensitiveKey(name),
        StringValues values => AnySensitive(values),
        IEnumerable<string?> names => names.Any(TokenRedactionEnricher.IsSensitiveKey),
        _ => false,
    };

    private static bool AnySensitive(StringValues values)
    {
        for (var i = 0; i < values.Count; i++)
        {
            if (TokenRedactionEnricher.IsSensitiveKey(values[i]))
            {
                return true;
            }
        }

        return false;
    }

    private string? RedactScopeValue(object? value) => value switch
    {
        null => null,
        string text => BoundScopeValue(enricher.Enrich(text)),
        // A byte payload can carry a credential in a form no text pattern recognises.
        byte[] bytes => $"[{bytes.Length} bytes]",
        ReadOnlyMemory<byte> bytes => $"[{bytes.Length} bytes]",
        Memory<byte> bytes => $"[{bytes.Length} bytes]",
        ArraySegment<byte> bytes => $"[{bytes.Count} bytes]",
        _ => BoundScopeValue(enricher.Enrich(DescribeScopeValue(value))),
    };

    /// <summary>
    /// Renders an arbitrary value as text without ever calling into it more than once per
    /// step: a throwing serializer or ToString degrades to a constant instead of breaking
    /// the caller's log statement.
    /// </summary>
    private static string DescribeScopeValue(object value)
    {
        try
        {
            var json = JsonSerializer.Serialize(value, value.GetType(), ScopeValueJson);

            // Types that serialize as a single JSON string (Uri, Guid, timestamps) read
            // better without the surrounding JSON quotes; everything else keeps its JSON
            // shape so nested keys stay visible for redaction.
            return json.Length >= 2 && json[0] == '"' && json[^1] == '"'
                ? JsonSerializer.Deserialize<string>(json) ?? json
                : json;
        }
        catch (Exception)
        {
            try
            {
                return value.ToString() ?? string.Empty;
            }
            catch (Exception)
            {
                return "[unreadable scope value]";
            }
        }
    }

    private static string BoundScopeValue(string text) =>
        text.Length <= MaxScopeValueLength
            ? text
            : text[..MaxScopeValueLength] + "[truncated]";

    private sealed class RedactedScopeState(KeyValuePair<string, object?>[] values)
        : IReadOnlyList<KeyValuePair<string, object?>>
    {
        public KeyValuePair<string, object?> this[int index] => values[index];

        public int Count => values.Length;

        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator() =>
            ((IEnumerable<KeyValuePair<string, object?>>)values).GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => values.GetEnumerator();

        public override string ToString() =>
            string.Join(", ", values.Select(pair => $"{pair.Key}: {pair.Value}"));
    }
}

/// <summary>
/// Wraps every registered <see cref="ILoggerProvider"/> so no log line can carry a
/// Silo token, regardless of which component wrote it.
/// </summary>
public sealed class TokenRedactingLoggerFactory : ILoggerFactory
{
    private readonly ILoggerFactory _inner;
    private readonly TokenRedactionEnricher _enricher;

    public TokenRedactingLoggerFactory(
        IEnumerable<ILoggerProvider> providers,
        IOptionsMonitor<LoggerFilterOptions> filterOptions,
        TokenRedactionEnricher enricher)
    {
        _inner = new LoggerFactory(providers, filterOptions);
        _enricher = enricher;
    }

    public ILogger CreateLogger(string categoryName) =>
        new RedactingLogger(_inner.CreateLogger(categoryName), _enricher);

    public void AddProvider(ILoggerProvider provider) => _inner.AddProvider(provider);

    public void Dispose() => _inner.Dispose();
}
