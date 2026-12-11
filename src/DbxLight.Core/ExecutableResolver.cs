namespace DbxLight.Core;

/// <summary>
/// Turns an executable name into an absolute path before launch. A bare name given to CreateProcessW is searched in
/// the application directory and the current directory before PATH, so any other rclone.exe there would win.
/// Doctor and every launch use this one lookup: absolute paths must exist, bare names are searched in PATH only.
/// A name without an extension also matches name.exe, as CreateProcessW would have added it.
/// </summary>
internal static class ExecutableResolver
{
    internal static string? Find(string path, string? searchPath = null)
    {
        try
        {
            if (Path.IsPathFullyQualified(path)) return Existing(path);
            // "C:rclone.exe" and "\rclone.exe" are rooted but still depend on the current directory or drive.
            if (Path.IsPathRooted(path)) return null;
            foreach (string directory in (searchPath ?? Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            {
                string trimmed = directory.Trim().Trim('"');
                // An empty or relative PATH entry means the current directory, which is the search this lookup avoids.
                if (!Path.IsPathFullyQualified(trimmed)) continue;
                if (Existing(Path.Combine(trimmed, path)) is { } found) return found;
            }
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { }
        return null;
    }

    // Without an extension CreateProcessW looks for name.exe, so that comes first (a shim named "rclone" beside
    // rclone.exe must not win). The exact name stays the fallback, as this lookup did before.
    private static string? Existing(string candidate)
    {
        if (Path.GetExtension(candidate).Length == 0 && File.Exists(candidate + ".exe")) return Path.GetFullPath(candidate + ".exe");
        return File.Exists(candidate) ? Path.GetFullPath(candidate) : null;
    }
}
