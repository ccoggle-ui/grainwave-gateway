// SPDX-License-Identifier: AGPL-3.0-or-later
using Grainwave.LiveGateway.Guide;

namespace Grainwave.LiveGateway.Tests;

public sealed class GuideTitleMarkersTests
{
    // ᴺᵉʷ = U+1D3A U+1D49 U+02B7
    private const string NewMarker = "\u1D3A\u1D49\u02B7";

    // ᴸᶦᵛᵉ = U+1D38 U+1DA6 U+1D5B U+1D49
    private const string LiveMarker = "\u1D38\u1DA6\u1D5B\u1D49";

    // ᴾʳᵉᵐᶦᵉʳᵉ = U+1D3E U+02B3 U+1D49 U+1D50 U+1DA6 U+1D49 U+02B3 U+1D49
    private const string PremiereMarker = "\u1D3E\u02B3\u1D49\u1D50\u1DA6\u1D49\u02B3\u1D49";

    [Fact]
    public void StripTrailingMarkers_NewMarker_SetsIsNewAndStripsTitle()
    {
        var result = GuideTitleMarkers.StripTrailingMarkers($"ABC World News Now  {NewMarker}");

        Assert.Equal("ABC World News Now", result.Title);
        Assert.True(result.IsNew);
        Assert.False(result.IsLive);
        Assert.False(result.IsPremiere);
    }

    [Fact]
    public void StripTrailingMarkers_LiveMarker_SetsIsLiveAndStripsTitle()
    {
        var result = GuideTitleMarkers.StripTrailingMarkers($"Good Morning Tri-State at 6am  {LiveMarker}");

        Assert.Equal("Good Morning Tri-State at 6am", result.Title);
        Assert.False(result.IsNew);
        Assert.True(result.IsLive);
        Assert.False(result.IsPremiere);
    }

    [Fact]
    public void StripTrailingMarkers_PremiereMarker_SetsIsPremiereAndStripsTitle()
    {
        var result = GuideTitleMarkers.StripTrailingMarkers($"Some Premiere Movie {PremiereMarker}");

        Assert.Equal("Some Premiere Movie", result.Title);
        Assert.False(result.IsNew);
        Assert.False(result.IsLive);
        Assert.True(result.IsPremiere);
    }

    [Theory]
    [InlineData("Title " + NewMarker + " " + LiveMarker)]
    [InlineData("Title " + LiveMarker + " " + NewMarker)]
    [InlineData("Title  " + NewMarker + "  " + LiveMarker)]
    public void StripTrailingMarkers_BothMarkersInAnyOrder_AreStrippedAndSetBothFlags(string title)
    {
        var result = GuideTitleMarkers.StripTrailingMarkers(title);

        Assert.Equal("Title", result.Title);
        Assert.True(result.IsNew);
        Assert.True(result.IsLive);
        Assert.False(result.IsPremiere);
    }

    [Fact]
    public void StripTrailingMarkers_MarkerOnlyTitle_KeepsOriginalTitle()
    {
        var result = GuideTitleMarkers.StripTrailingMarkers(NewMarker);

        Assert.Equal(NewMarker, result.Title);
        Assert.NotEmpty(result.Title);
        Assert.True(result.IsNew);
    }

    [Fact]
    public void StripTrailingMarkers_MarkerInMiddleOfTitle_IsUntouched()
    {
        var title = $"{NewMarker} Tonight Show";
        var result = GuideTitleMarkers.StripTrailingMarkers(title);

        Assert.Equal(title, result.Title);
        Assert.False(result.IsNew);
        Assert.False(result.IsLive);
        Assert.False(result.IsPremiere);
    }

    [Fact]
    public void StripTrailingMarkers_MarkerGluedToPrecedingWord_IsUntouched()
    {
        var title = $"Show{NewMarker}";
        var result = GuideTitleMarkers.StripTrailingMarkers(title);

        Assert.Equal(title, result.Title);
        Assert.False(result.IsNew);
    }

    [Theory]
    [InlineData("Plain Title")]
    [InlineData("Plain Title  ")]
    [InlineData("")]
    public void StripTrailingMarkers_NoMarkerTitle_IsByteIdentical(string title)
    {
        var result = GuideTitleMarkers.StripTrailingMarkers(title);

        Assert.Equal(title, result.Title);
        Assert.False(result.IsNew);
        Assert.False(result.IsLive);
        Assert.False(result.IsPremiere);
    }
}
