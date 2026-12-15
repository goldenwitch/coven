// SPDX-License-Identifier: BUSL-1.1

using Xunit;

namespace Coven.E2E.Tests.Infrastructure;

/// <summary>
/// A fact that only applies on Linux. Reported as skipped, with the reason, on other platforms.
/// </summary>
public sealed class LinuxFactAttribute : FactAttribute
{
    /// <summary>
    /// Initializes the attribute, skipping the test unless it runs on Linux.
    /// </summary>
    public LinuxFactAttribute()
    {
        if (!OperatingSystem.IsLinux())
        {
            Skip = "Runs only on Linux, where path comparison is case-sensitive.";
        }
    }
}
