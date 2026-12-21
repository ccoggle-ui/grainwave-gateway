// SPDX-License-Identifier: AGPL-3.0-or-later

namespace Grainwave.LiveGateway.Sports;

/// <summary>
/// Requests an asynchronous rebuild of the sports game index after configuration such as
/// per-backend sports channel overrides changes.
/// </summary>
public interface ISportsRebuildTrigger
{
    void RequestRebuild();
}

/// <summary>
/// Default no-op implementation used until the real hosted service hook is bound.
/// </summary>
public sealed class NoOpSportsRebuildTrigger : ISportsRebuildTrigger
{
    public void RequestRebuild()
    {
    }
}
