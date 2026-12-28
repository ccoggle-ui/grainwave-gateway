// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;

namespace Grainwave.LiveGateway.Backends;

/// <summary>
/// An immutable, ordered list of unique provider ids. Empty lists are invalid;
/// corrupt stored text surfaces as <see cref="DenyAll"/> so it never means unrestricted.
/// </summary>
public sealed class ProviderList : IEquatable<ProviderList>
{
    public static ProviderList DenyAll { get; } = new([], allowsNothing: true);

    private readonly string[] _ids;
    private readonly ReadOnlyCollection<string> _readOnlyIds;
    private readonly int _hashCode;

    private ProviderList(string[] ids, bool allowsNothing)
    {
        _ids = ids;
        _readOnlyIds = Array.AsReadOnly(ids);
        AllowsNothing = allowsNothing;

        var hash = new HashCode();
        hash.Add(allowsNothing);
        for (var i = 0; i < ids.Length; i++)
        {
            hash.Add(ids[i], StringComparer.Ordinal);
        }

        _hashCode = hash.ToHashCode();
    }

    public IReadOnlyList<string> Ids => _readOnlyIds;

    public int Count => _ids.Length;

    public bool AllowsNothing { get; }

    public static ProviderList Create(IEnumerable<string> ids)
    {
        if (!TryCreate(ids, out var list))
        {
            throw new ArgumentException(
                "A provider list must contain at least one non-empty, unique provider id.",
                nameof(ids));
        }

        return list;
    }

    public static bool TryCreate(
        IEnumerable<string>? ids,
        [NotNullWhen(true)] out ProviderList? list)
    {
        list = null;
        if (ids is null)
        {
            return false;
        }

        var items = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in ids)
        {
            if (!IsValidId(id) || !seen.Add(id))
            {
                return false;
            }

            items.Add(id);
        }

        if (items.Count == 0)
        {
            return false;
        }

        list = new ProviderList(items.ToArray(), allowsNothing: false);
        return true;
    }

    public static ProviderList ParseJson(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        if (!TryParseJson(json, out var list))
        {
            throw new FormatException(
                "Provider list JSON must be a non-empty array of unique non-empty provider ids.");
        }

        return list;
    }

    public static bool TryParseJson(
        string? json,
        [NotNullWhen(true)] out ProviderList? list)
    {
        list = null;
        if (string.IsNullOrWhiteSpace(json))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            var length = document.RootElement.GetArrayLength();
            if (length == 0)
            {
                return false;
            }

            var items = new string[length];
            var seen = new HashSet<string>(length, StringComparer.Ordinal);
            var index = 0;
            foreach (var element in document.RootElement.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.String)
                {
                    return false;
                }

                var value = element.GetString();
                if (!IsValidId(value) || !seen.Add(value))
                {
                    return false;
                }

                items[index++] = value;
            }

            list = new ProviderList(items, allowsNothing: false);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Parses a stored SQLite <c>provider_list</c> column. SQL <see langword="null"/> means
    /// unset/inherit (<see langword="null"/>); any non-null text that cannot be parsed as a
    /// valid non-empty provider list surfaces as <see cref="DenyAll"/>.
    /// </summary>
    public static ProviderList? ParseStored(string? json) =>
        json is null
            ? null
            : TryParseJson(json, out var list)
                ? list
                : DenyAll;

    public static ProviderList? ResolveEffective(
        ProviderList? userList,
        ProviderList? groupList) =>
        userList ?? groupList;

    public string ToJson()
    {
        if (AllowsNothing)
        {
            throw new InvalidOperationException("A deny-all provider list cannot be serialized.");
        }

        return JsonSerializer.Serialize(_ids);
    }

    public bool Equals(ProviderList? other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        if (other is null || AllowsNothing != other.AllowsNothing)
        {
            return false;
        }

        return _ids.AsSpan().SequenceEqual(other._ids, StringComparer.Ordinal);
    }

    public override bool Equals(object? obj) =>
        obj is ProviderList other && Equals(other);

    public override int GetHashCode() => _hashCode;

    public static bool operator ==(ProviderList? left, ProviderList? right) =>
        Equals(left, right);

    public static bool operator !=(ProviderList? left, ProviderList? right) =>
        !Equals(left, right);

    public override string ToString() =>
        AllowsNothing ? "<deny-all>" : ToJson();

    private static bool IsValidId([NotNullWhen(true)] string? id) =>
        !string.IsNullOrWhiteSpace(id)
        && string.Equals(id, id.Trim(), StringComparison.Ordinal);
}
