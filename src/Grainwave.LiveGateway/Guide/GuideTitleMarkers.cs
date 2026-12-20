// SPDX-License-Identifier: AGPL-3.0-or-later

namespace Grainwave.LiveGateway.Guide;

/// <summary>
/// Strips trailing superscript flag words that some providers append to programme
/// titles instead of using XMLTV <c>&lt;new/&gt;</c>/<c>&lt;live/&gt;</c> tags, e.g.
/// "ABC World News Now  ᴺᵉʷ" or "Good Morning Tri-State at 6am  ᴸᶦᵛᵉ".
/// </summary>
internal static class GuideTitleMarkers
{
    // ᴺᵉʷ = U+1D3A U+1D49 U+02B7
    private const string NewMarker = "\u1D3A\u1D49\u02B7";

    // ᴸᶦᵛᵉ = U+1D38 U+1DA6 U+1D5B U+1D49
    private const string LiveMarker = "\u1D38\u1DA6\u1D5B\u1D49";

    // ᴾʳᵉᵐᶦᵉʳᵉ = U+1D3E U+02B3 U+1D49 U+1D50 U+1DA6 U+1D49 U+02B3 U+1D49
    private const string PremiereMarker = "\u1D3E\u02B3\u1D49\u1D50\u1DA6\u1D49\u02B3\u1D49";

    /// <summary>
    /// Removes any number of trailing recognized markers (in any order), trims the
    /// whitespace that separated them, and reports the flags they carry. Titles
    /// without a trailing marker are returned byte-identical, a marker in the
    /// middle of a title is left alone, and a title consisting only of markers
    /// is kept unchanged rather than returned empty.
    /// </summary>
    public static (string Title, bool IsLive, bool IsNew, bool IsPremiere) StripTrailingMarkers(string title)
    {
        ArgumentNullException.ThrowIfNull(title);

        var end = title.Length;
        var isLive = false;
        var isNew = false;
        var isPremiere = false;
        var stripped = false;

        while (true)
        {
            var trimmedEnd = end;
            while (trimmedEnd > 0 && char.IsWhiteSpace(title[trimmedEnd - 1]))
            {
                trimmedEnd--;
            }

            if (trimmedEnd == 0)
            {
                break;
            }

            if (TryMatchMarker(title, trimmedEnd, NewMarker))
            {
                isNew = true;
                end = trimmedEnd - NewMarker.Length;
            }
            else if (TryMatchMarker(title, trimmedEnd, LiveMarker))
            {
                isLive = true;
                end = trimmedEnd - LiveMarker.Length;
            }
            else if (TryMatchMarker(title, trimmedEnd, PremiereMarker))
            {
                isPremiere = true;
                end = trimmedEnd - PremiereMarker.Length;
            }
            else
            {
                break;
            }

            stripped = true;
        }

        if (!stripped)
        {
            return (title, isLive, isNew, isPremiere);
        }

        var remainingEnd = end;
        while (remainingEnd > 0 && char.IsWhiteSpace(title[remainingEnd - 1]))
        {
            remainingEnd--;
        }

        // Never return an empty title: a title of only markers is kept as-is.
        return remainingEnd == 0
            ? (title, isLive, isNew, isPremiere)
            : (title[..remainingEnd], isLive, isNew, isPremiere);
    }

    private static bool TryMatchMarker(string title, int trimmedEnd, string marker)
    {
        var start = trimmedEnd - marker.Length;
        if (start < 0)
        {
            return false;
        }

        // The marker must be a whole trailing word: preceded by whitespace or
        // the start of the title, never glued to preceding text.
        if (start > 0 && !char.IsWhiteSpace(title[start - 1]))
        {
            return false;
        }

        return title.AsSpan(start, marker.Length).SequenceEqual(marker.AsSpan());
    }
}
