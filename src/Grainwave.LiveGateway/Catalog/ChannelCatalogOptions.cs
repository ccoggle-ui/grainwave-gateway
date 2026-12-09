// SPDX-License-Identifier: AGPL-3.0-or-later
namespace Grainwave.LiveGateway.Catalog;

public sealed class ChannelCatalogOptions
{
    public const long DefaultLogoCacheMaxBytes = 200L * 1024 * 1024;
    public const int DefaultLogoMaxAgeSeconds = 86400;

    public TimeSpan RefreshInterval { get; set; } = TimeSpan.FromMinutes(10);

    public TimeSpan StartupWaitTimeout { get; set; } = TimeSpan.FromSeconds(2);

    public long LogoCacheMaxBytes { get; set; } = DefaultLogoCacheMaxBytes;

    public int LogoMaxAgeSeconds { get; set; } = DefaultLogoMaxAgeSeconds;
}
