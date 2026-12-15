// SPDX-License-Identifier: BUSL-1.1

using Xunit;

namespace Coven.E2E.Tests.Infrastructure;

/// <summary>
/// A fact that needs to create directory symbolic links. Reported as skipped, with the reason,
/// where the current user cannot create them (for example Windows without Developer Mode).
/// </summary>
public sealed class SymlinkFactAttribute : FactAttribute
{
    /// <summary>
    /// Initializes the attribute, probing once whether symbolic links can be created.
    /// </summary>
    public SymlinkFactAttribute()
    {
        if (!_canCreateSymlinks.Value)
        {
            Skip = "Symbolic links cannot be created here (on Windows, enable Developer Mode or run elevated).";
        }
    }

    private static readonly Lazy<bool> _canCreateSymlinks = new(ProbeSymlinkCreation);

    private static bool ProbeSymlinkCreation()
    {
        string probeRoot = Path.Combine(Path.GetTempPath(), $"coven-symlink-probe-{Guid.NewGuid():N}");
        Directory.CreateDirectory(probeRoot);
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(probeRoot, "link"), probeRoot);
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or PlatformNotSupportedException or IOException)
        {
            return false;
        }
        finally
        {
            try { Directory.Delete(probeRoot, recursive: true); }
            catch { /* best-effort cleanup */ }
        }
    }
}
