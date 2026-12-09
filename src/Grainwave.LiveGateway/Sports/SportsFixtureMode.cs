// SPDX-License-Identifier: AGPL-3.0-or-later

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace Grainwave.LiveGateway.Sports;

/// <summary>
/// The test-only fixture mode: when <c>GRAINWAVE_SPORTS_FIXTURE_DIR</c> is set, the sports
/// endpoints read the captured Dispatcharr, Teamarr and ESPN files instead of live sources.
/// </summary>
/// <remarks>
/// Fixture mode is a development aid, never a deployment option: startup refuses the flag
/// unless the host environment is <see cref="AllowedEnvironment"/>, so a production container
/// can never silently serve captured data.
/// </remarks>
public sealed class SportsFixtureMode
{
    /// <summary>The configuration key (and environment variable) that enables fixture mode.</summary>
    public const string ConfigKey = "GRAINWAVE_SPORTS_FIXTURE_DIR";

    /// <summary>The <c>/info.features</c> entry that advertises fixture mode.</summary>
    public const string FeatureName = "fixture-mode";

    /// <summary>The only host environment fixture mode is allowed in.</summary>
    public const string AllowedEnvironment = "Development";

    private SportsFixtureMode(bool enabled, string? directory)
    {
        Enabled = enabled;
        Directory = directory;
    }

    /// <summary>Gets the disabled instance, registered when the flag is unset.</summary>
    public static SportsFixtureMode Disabled { get; } = new(false, null);

    /// <summary>Gets a value indicating whether fixture mode is on.</summary>
    public bool Enabled { get; }

    /// <summary>Gets the fixture directory, when enabled.</summary>
    public string? Directory { get; }

    /// <summary>
    /// Reads and validates the fixture flag.
    /// </summary>
    /// <param name="configuration">The application configuration.</param>
    /// <param name="environment">The host environment, which must be Development when the flag is set.</param>
    /// <returns>The resolved mode; disabled when the flag is unset.</returns>
    /// <exception cref="InvalidOperationException">
    /// The flag is set outside Development, or points at a directory that does not exist.
    /// </exception>
    public static SportsFixtureMode Resolve(IConfiguration configuration, IHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(environment);

        var raw = configuration[ConfigKey];
        if (string.IsNullOrWhiteSpace(raw))
        {
            return Disabled;
        }

        if (!string.Equals(environment.EnvironmentName, AllowedEnvironment, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"{ConfigKey} is a development-only switch and is refused while the environment is " +
                $"'{environment.EnvironmentName}'. Unset it, or start the gateway with " +
                $"ASPNETCORE_ENVIRONMENT={AllowedEnvironment}.");
        }

        var directory = Path.GetFullPath(raw.Trim());
        if (!System.IO.Directory.Exists(directory))
        {
            throw new InvalidOperationException(
                $"{ConfigKey} points at '{directory}', which does not exist.");
        }

        return new SportsFixtureMode(true, directory);
    }
}
