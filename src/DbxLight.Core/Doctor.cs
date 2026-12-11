namespace DbxLight.Core;

/// <summary>A warning never fails the check: callers keep starting and only tell the user.</summary>
public sealed record DoctorCheck(string Name, bool Passed, string Detail, bool Warning = false);

public static class Doctor
{
    /// <summary>The setup screen pins the version: a newer rclone has not been measured against the cache layout.</summary>
    public const string RcloneInstallCommand = "winget install --id Rclone.Rclone -e --version 1.74.3";
    /// <summary>First line of `rclone version`. Recovery's pending-cache comparison requires exactly this.</summary>
    public const string ExpectedRcloneVersion = "rclone v1.74.3";
    public const string RcloneVersionCheckName = "rclone version";
    internal static AsyncLocal<Func<string, string?>?> VersionReaderOverride { get; } = new();

    /// <summary>readVersion false skips `rclone version` (up to 5 s), for a quick first look on the UI thread.</summary>
    public static IReadOnlyList<DoctorCheck> Check(DbxConfig config, bool readVersion = true)
    {
        config = config.Validate();
        string? executable = FindExecutable(config.RclonePath);
        string? winfsp = FindWinFsp(ReadWinFspInstallDir, StandardWinFspLocations());
        bool available = MountPaths.IsAvailable(config.MountPoint);
        var checks = new List<DoctorCheck>
        {
            new("rclone", executable is not null, executable ?? "rclone executable not found: " + config.RclonePath),
            new("WinFsp", winfsp is not null, winfsp ?? "WinFsp x64 runtime DLL was not found in standard installation folders."),
            new("mountPoint", available, config.MountPoint + (available ? " is available." : " is in use."))
        };
        if (executable is not null && readVersion) checks.Insert(1, VersionCheck(ReadRcloneVersion(executable)));
        try
        {
            string root = Path.GetPathRoot(Path.GetFullPath(config.CacheDir))!;
            var drive = new DriveInfo(root);
            checks.Add(new("cache NTFS", drive.IsReady && drive.DriveFormat.Equals("NTFS", StringComparison.OrdinalIgnoreCase), config.CacheDir + " -> " + drive.DriveFormat));
        }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException)
        {
            checks.Add(new("cache NTFS", false, e.Message));
        }
        return checks;
    }

    /// <summary>A different or unreadable rclone version is only a warning: the check still passes and start-up continues.</summary>
    internal static DoctorCheck VersionCheck(string? output)
    {
        string line = (output ?? "").Replace("\r", "").Split('\n')[0].Trim();
        if (line == ExpectedRcloneVersion) return new(RcloneVersionCheckName, true, line);
        string found = line.Length == 0 ? "the version could not be read" : "found " + line;
        return new(RcloneVersionCheckName, true, $"{found}; DbxLight is verified only with {ExpectedRcloneVersion}. Start-up continues.", Warning: true);
    }

    private static string? ReadRcloneVersion(string executable)
    {
        if (VersionReaderOverride.Value is { } read) return read(executable);
        try
        {
            using var process = JobProcess.Start(RcloneArguments.ProcessInfo(executable, ["version"]));
            Task<string> output = process.StandardOutput.ReadToEndAsync();
            Task error = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
            if (!process.WaitForExit(5000)) { process.Kill(); return null; }
            string text = output.GetAwaiter().GetResult(); error.GetAwaiter().GetResult();
            return text;
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        { return null; }
    }

    private const string WinFspDll = "winfsp-x64.dll";

    private static string[] StandardWinFspLocations() => new[]
    {
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)
    }.Select(p => Path.Combine(p, "WinFsp", "bin", WinFspDll)).ToArray();

    // WinFsp records its installation directory under the 32-bit registry view (WOW6432Node) as InstallDir.
    // That is read first; the two standard Program Files locations are only the fallback.
    internal static string? FindWinFsp(Func<string?> installDir, IEnumerable<string> fallbacks)
    {
        string? registered = null;
        try { registered = installDir(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        if (!string.IsNullOrWhiteSpace(registered) && registered.All(c => !char.IsControl(c)))
        {
            try
            {
                string dll = Path.Combine(registered, "bin", WinFspDll);
                if (File.Exists(dll)) return Path.GetFullPath(dll);
            }
            catch (ArgumentException) { }
        }
        return fallbacks.FirstOrDefault(File.Exists);
    }

    private static string? ReadWinFspInstallDir()
    {
        using var hive = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry64);
        using var key = hive.OpenSubKey(@"SOFTWARE\WOW6432Node\WinFsp");
        return key?.GetValue("InstallDir") as string;
    }

    private static string? FindExecutable(string path) => ExecutableResolver.Find(path);
}
