// SPDX-License-Identifier: AGPL-3.0-or-later
// Ported from W-Live TV (owner-authored)

using System;
using System.Collections.Generic;

namespace Grainwave.Sports;

/// <summary>
/// Gateway settings for the ESPN schedule layer.
/// </summary>
/// <remarks>
/// Replaces the plugin's file-backed <c>PluginConfiguration</c>. The gateway binds these
/// once at startup and injects the instance, so no sports code reads a global config.
/// </remarks>
public sealed class SportsOptions
{
    /// <summary>Minimum allowed <see cref="ScheduleDays"/> value.</summary>
    public const int MinScheduleDays = 1;

    /// <summary>Maximum allowed <see cref="ScheduleDays"/> value.</summary>
    public const int MaxScheduleDays = 7;

    /// <summary>Default <see cref="ScheduleDays"/> value.</summary>
    public const int DefaultScheduleDays = 7;

    private List<string> _espnDisabledLeagues = new();
    private int _scheduleDays = DefaultScheduleDays;

    /// <summary>
    /// Gets or sets a value indicating whether ESPN schedule and score enrichment is enabled.
    /// </summary>
    public bool EnableEspnEnrichment { get; set; } = true;

    /// <summary>
    /// Gets or sets the league ids for which ESPN enrichment is skipped even when it is enabled globally.
    /// </summary>
    public List<string> EspnDisabledLeagues
    {
        get => _espnDisabledLeagues;
        set => _espnDisabledLeagues = value ?? new List<string>();
    }

    /// <summary>
    /// Gets or sets how many days of league schedules to load, clamped to
    /// <see cref="MinScheduleDays"/>..<see cref="MaxScheduleDays"/>.
    /// </summary>
    public int ScheduleDays
    {
        get => _scheduleDays;
        set => _scheduleDays = Math.Clamp(value, MinScheduleDays, MaxScheduleDays);
    }

    /// <summary>
    /// Gets or sets the directory for sports state files, from <c>GRAINWAVE_DATA_DIR</c>.
    /// </summary>
    public string? DataDirectory { get; set; }
}
