// SPDX-License-Identifier: AGPL-3.0-or-later
// Ported from W-Live TV (owner-authored)
// Ported from vantaflow/ultra-tv 837b94e7 (MIT), android-native/app/src/test/kotlin/com/ultratv/tv/nativeapp/data/sport/SportLogicTest.kt

using Grainwave.Sports;
using Xunit;

namespace Grainwave.Sports.Tests;

public sealed class SportPlaceholdersTests
{
    [Fact]
    public void ChainesReserveesEcartees()
    {
        Assert.True(SportPlaceholders.IsPlaceholderChannel("NO EVENT STREAMING NOW - I EXTRA 12"));
        Assert.True(SportPlaceholders.IsPlaceholderChannel("DAZN 3: No Events"));
        Assert.True(SportPlaceholders.IsPlaceholderChannel("PPV 4 | Event Offline"));
        Assert.False(SportPlaceholders.IsPlaceholderChannel("beIN Sports 1"));
        Assert.False(SportPlaceholders.IsPlaceholderChannel("Eventos Deportivos"));
    }

    [Fact]
    public void Placeholder_HandlesAdditionalVariantsAndNullOrEmpty()
    {
        Assert.True(SportPlaceholders.IsPlaceholderChannel("PPV 1: No Live Event"));
        Assert.True(SportPlaceholders.IsPlaceholderChannel("Channel 5 | Event Not Started"));
        Assert.True(SportPlaceholders.IsPlaceholderChannel("Stream 2 - No Streaming"));
        Assert.True(SportPlaceholders.IsPlaceholderChannel("NFL | NO GAME TODAY"));
        Assert.True(SportPlaceholders.IsPlaceholderChannel("No Games Today"));
        Assert.False(SportPlaceholders.IsPlaceholderChannel(null));
        Assert.False(SportPlaceholders.IsPlaceholderChannel("   "));
    }
}
