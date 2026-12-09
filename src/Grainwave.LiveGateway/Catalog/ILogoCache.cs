// SPDX-License-Identifier: AGPL-3.0-or-later
using Grainwave.LiveGateway.Provisioning;

namespace Grainwave.LiveGateway.Catalog;

public enum LogoFetchStatus
{
    Found,
    NotFound,
    Unavailable,
}

public sealed record LogoFetchResult(
    LogoFetchStatus Status,
    byte[]? Content,
    string? ContentType)
{
    public static LogoFetchResult Found(byte[] content, string contentType) =>
        new(LogoFetchStatus.Found, content, contentType);

    public static LogoFetchResult NotFound() =>
        new(LogoFetchStatus.NotFound, null, null);

    public static LogoFetchResult Unavailable() =>
        new(LogoFetchStatus.Unavailable, null, null);
}

public interface ILogoCache
{
    Task<LogoFetchResult> GetLogoAsync(
        DispatcharrBackendConfig backend,
        int logoId,
        CancellationToken cancellationToken = default);
}
