using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Windows.Forms;
using DbxLight.Core;
using DbxLight.Tray;

namespace DbxLight.Tests;

/// <summary>Focused checks for the documentation review fixes (ctx7, 2026-12-08).</summary>
internal static class Ctx7ReviewTests
{
    internal static void Run(TestRunner runner)
    {
        runner.Test("ctx7 F1: setup shows the winget command pinned to rclone 1.74.3", SetupCommandIsPinned);
        runner.Test("ctx7 F6: listremotes keeps names with plus and at signs", RemoteNamesWithPlusAndAt);
        runner.Test("ctx7 F2: cache sizes need a documented unit suffix and the defaults still pass", SizeSuffixRequired);
        runner.Test("ctx7 F2: older size values load on every path that reads config JSON", LegacySizesOnEveryReadPath);
        runner.Test("ctx7 F12: WinFsp is found through the registered InstallDir before the standard folders", WinFspInstallDir);
        runner.Test("ctx7 F15: executable lookup uses PATH directories that are absolute and ignores the current directory", ExecutableLookup);
        runner.Test("ctx7 F15: rclone is launched by its resolved absolute path and never from the current directory", LaunchByAbsolutePath);
        runner.Test("ctx7 F15: an unresolved executable is not launched", UnresolvedIsNotLaunched);
        runner.Test("ctx7 N1: only the verified rclone version passes without a warning", VersionCheckText);
        runner.Test("ctx7 N1: Doctor warns about another rclone version but still passes", DoctorWarnsOnVersion);
        runner.Test("ctx7 N1: setup tells about a different rclone version and still lets the user continue", SetupWarnsOnVersion);
        runner.Test("ctx7 N1: the setup form opens without waiting for rclone version", SetupOpensWithoutVersionRead);
        runner.Test("ctx7 F10: the tray sets per-monitor DPI in one place, Program.Main, and the project file does not repeat it", HighDpiInOnePlace);
        runner.Test("ctx7 F13: release check sends the GitHub API version header", UpdateSendsApiVersion);
    }

    private static IEnumerable<Control> ControlsOf(Control root)
    {
        foreach (Control child in root.Controls)
        {
            yield return child;
            foreach (Control nested in ControlsOf(child)) yield return nested;
        }
    }

    private static void SetupCommandIsPinned()
    {
        TestRunner.Equal("winget install --id Rclone.Rclone -e --version 1.74.3", Doctor.RcloneInstallCommand);
        using var f = new LoginFixture();
        using var session = new SetupSession(f.Controller, new RcloneLogin(Path.Combine(f.Root, "missing", "rclone.exe"), f.Conf));
        session.CheckRequirements();
        TestRunner.Assert(!session.Checks.Any(c => c.Name == "rclone" && c.Passed), "rclone should be reported missing.");
        FormTests.Sta(() =>
        {
            using var form = new SetupForm(session);
            string[] commands = ControlsOf(form).OfType<TextBox>().Where(t => t.ReadOnly && t.Text.StartsWith("winget install", StringComparison.Ordinal))
                .Select(t => t.Text).ToArray();
            TestRunner.Assert(commands.Contains(Doctor.RcloneInstallCommand), "Pinned rclone command was not shown: " + string.Join(" | ", commands));
            TestRunner.Assert(!commands.Contains("winget install --id Rclone.Rclone -e"), "Unpinned rclone command is still shown.");
        });
    }

    private static void RemoteNamesWithPlusAndAt()
    {
        string output = "a+b:\r\nx@y:\nplain:\nmy remote:\n\u30c9\u30ed\u30c3\u30d7:\nbad/name:\nbad*name:\nno-colon\nplain:\n";
        TestRunner.Equal("a+b:|my remote:|plain:|x@y:|\u30c9\u30ed\u30c3\u30d7:", string.Join('|', RcloneLogin.ParseRemotes(output)));
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => Task.FromResult(respond(request));
    }

    private static void UpdateSendsApiVersion()
    {
        string root = Path.Combine(TestPaths.WorkRoot, "ctx7-f13-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var seen = new List<string[]>();
        var handler = new Handler(request =>
        {
            seen.Add(request.Headers.TryGetValues("X-GitHub-Api-Version", out var values) ? values.ToArray() : []);
            return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new ByteArrayContent([]) };
        });
        using var client = new UpdateClient(new UpdateStore(Path.Combine(root, "state.json")), new UpdateSource("http://127.0.0.1:34567/"), handler, "0.1.0");
        TestRunner.Throws<HttpRequestException>(() => client.CheckAsync(root).GetAwaiter().GetResult());
        TestRunner.Equal(1, seen.Count);
        TestRunner.Equal("2022-11-28", string.Join(",", seen[0]));
    }

    private static void SizeSuffixRequired()
    {
        var defaults = new DbxConfig();
        TestRunner.Equal("5G", defaults.CacheMaxSize); TestRunner.Equal("20G", defaults.CacheMinFreeSpace);
        _ = defaults.Validate();
        // rclone 1.74.3 measured on 2026-12-09: 5G, 5g, 5GiB, 5Gi, 64M, 1.5G, 5B and 5000 parse; 5GB and 5gb are refused.
        foreach (string good in new[] { "5G", "20G", "5g", "64M", "64m", "512k", "512K", "2T", "1p", "1P", "100B", "100b", "1.5G", "0M", "5GiB", "5MiB", "5Gi", "5gib" })
        {
            _ = defaults.Sized(good, "20G").Validate(); _ = defaults.Sized("5G", good).Validate();
        }
        foreach (string bad in new[] { "5000", "5", "0", "", " ", "G", "5GB", "5gb", "5kB", "5 G", "5G ", "-5G", "5E", "5.G", ".5G", "1e3G", "5G5", "off", "5Gb5" })
        {
            TestRunner.Throws<ArgumentException>(() => defaults.Sized(bad, "20G").Validate());
            TestRunner.Throws<ArgumentException>(() => defaults.Sized("5G", bad).Validate());
        }
        TestRunner.Throws<ArgumentException>(() => (defaults with { CacheMaxSize = null! }).Validate());
        // A config saved by an older version still loads: a bare number keeps rclone's KiB, "GB" reads as "G".
        string legacyRoot = Path.Combine(TestPaths.WorkRoot, "ctx7-f2-legacy-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(legacyRoot);
        string legacyPath = Path.Combine(legacyRoot, "config.json");
        JsonFiles.Write(legacyPath, defaults.Sized("5000", "20GB"));
        DbxConfig loaded = new ConfigStore(legacyPath).Load();
        TestRunner.Equal("5000K", loaded.CacheMaxSize); TestRunner.Equal("20G", loaded.CacheMinFreeSpace);
        JsonFiles.Write(legacyPath, defaults.Sized("5GiB", "1.5G"));
        loaded = new ConfigStore(legacyPath).Load();
        TestRunner.Equal("5GiB", loaded.CacheMaxSize); TestRunner.Equal("1.5G", loaded.CacheMinFreeSpace);
        // New input (dbxl config set and the settings form) still needs a unit.
        TestRunner.Throws<ArgumentException>(() => ConfigStore.Set(defaults, "cacheMaxSize", "5000"));
        TestRunner.Throws<ArgumentException>(() => ConfigStore.Set(defaults, "cacheMinFreeSpace", "20GB"));
        TestRunner.Equal("5GiB", ConfigStore.Set(defaults, "cacheMaxSize", "5GiB").CacheMaxSize);
        FormTests.Sta(() =>
        {
            string root = Path.Combine(TestPaths.WorkRoot, "ctx7-f2-" + Guid.NewGuid().ToString("N"));
            var options = new AppOptions(Path.Combine(root, "config.json"), Path.Combine(root, "state.json"),
                RegistryRoot: RegistrationService.TestHive + @"\Ctx7F2-" + Guid.NewGuid().ToString("N"));
            using var form = new SettingsForm(defaults, new RegistrationService(options.RegistryRoot), Environment.ProcessPath!, options, _ => Task.CompletedTask);
            TestRunner.Assert(ControlsOf(form).OfType<Label>().Any(l => l.Text.Contains("5G", StringComparison.Ordinal) && l.Text.Contains("\u5358\u4f4d", StringComparison.Ordinal)),
                "Settings did not tell that the cache limit needs a unit.");
        });
    }

    private static DbxConfig Sized(this DbxConfig config, string max, string free) => config with { CacheMaxSize = max, CacheMinFreeSpace = free };

    // The snapshot reader (copy path, share, agent snapshot), the active config in state.json and the credential
    // transaction read config JSON without ConfigStore.Load. Each must accept a value an older version saved.
    private static void LegacySizesOnEveryReadPath()
    {
        string root = Path.Combine(TestPaths.WorkRoot, "ctx7-f2-paths-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string path = Path.Combine(root, "config.json");
        JsonFiles.Write(path, new DbxConfig { Remote = "dbx:" }.Sized("5000", "20GB"));
        TestRunner.Assert(File.ReadAllText(path).Contains("\"5000\"", StringComparison.Ordinal), "The legacy value was not written as is.");
        // CredentialTransaction reads the file like this.
        DbxConfig raw = JsonFiles.Read<DbxConfig>(path).Validate();
        TestRunner.Equal("5000K", raw.CacheMaxSize); TestRunner.Equal("20G", raw.CacheMinFreeSpace);
        DbxConfig snapshot = DropboxSnapshotReader.ReadConfiguration(path);
        TestRunner.Equal("5000K", snapshot.CacheMaxSize); TestRunner.Equal("20G", snapshot.CacheMinFreeSpace);
        string state = JsonSerializer.Serialize(new RuntimeState { ActiveConfig = new DbxConfig() }, JsonFiles.Options);
        const string saved = "\"cacheMaxSize\": \"5G\"";
        TestRunner.Equal(2, state.Split(saved).Length);
        RuntimeState legacy = JsonSerializer.Deserialize<RuntimeState>(state.Replace(saved, "\"cacheMaxSize\": \"5000\""), JsonFiles.Options)!;
        TestRunner.Equal("5000K", legacy.ActiveConfig.Validate().CacheMaxSize);
        // A size that is not a string is still refused, as before.
        TestRunner.Throws<JsonException>(() => JsonSerializer.Deserialize<DbxConfig>("{\"cacheMaxSize\": 5000}", JsonFiles.Options));
    }

    private static void WinFspInstallDir()
    {
        string root = Path.Combine(TestPaths.WorkRoot, "ctx7-f12-" + Guid.NewGuid().ToString("N"));
        string custom = Path.Combine(root, "custom WinFsp"), standard = Path.Combine(root, "standard");
        foreach (string dir in new[] { custom, standard }) Directory.CreateDirectory(Path.Combine(dir, "bin"));
        string customDll = Path.Combine(custom, "bin", "winfsp-x64.dll"), standardDll = Path.Combine(standard, "bin", "winfsp-x64.dll");
        File.WriteAllText(customDll, "x"); File.WriteAllText(standardDll, "x");
        // The registered directory wins even when a standard location also exists.
        TestRunner.Equal(customDll, Doctor.FindWinFsp(() => custom + @"\", [standardDll]));
        // No registered value, an unreadable key, a missing DLL under it or garbage: only then the standard places.
        TestRunner.Equal(standardDll, Doctor.FindWinFsp(() => null, [standardDll]));
        TestRunner.Equal(standardDll, Doctor.FindWinFsp(() => "", [standardDll]));
        TestRunner.Equal(standardDll, Doctor.FindWinFsp(() => throw new UnauthorizedAccessException(), [standardDll]));
        TestRunner.Equal(standardDll, Doctor.FindWinFsp(() => Path.Combine(root, "gone"), [standardDll]));
        TestRunner.Equal(standardDll, Doctor.FindWinFsp(() => "bad\0dir", [standardDll]));
        TestRunner.Equal(null, Doctor.FindWinFsp(() => null, [Path.Combine(root, "nowhere", "winfsp-x64.dll")]));
    }

    private static string FakeCopy(string root, string name)
    {
        string source = Path.Combine(UnitTests.RepositoryRoot(), "tests", "DbxLight.FakeRclone", "bin", "Release", "net8.0-windows");
        Directory.CreateDirectory(root);
        foreach (string path in Directory.GetFiles(source)) File.Copy(path, Path.Combine(root, Path.GetFileName(path)));
        string renamed = Path.Combine(root, name);
        File.Move(Path.Combine(root, "DbxLight.FakeRclone.exe"), renamed);
        return renamed;
    }

    private static void ExecutableLookup()
    {
        string root = Path.Combine(TestPaths.WorkRoot, "ctx7-f15a-" + Guid.NewGuid().ToString("N"));
        string onPath = Path.Combine(root, "bin dir"), elsewhere = Path.Combine(root, "elsewhere");
        Directory.CreateDirectory(onPath); Directory.CreateDirectory(elsewhere);
        File.WriteAllText(Path.Combine(onPath, "ctx7-tool.exe"), "x"); File.WriteAllText(Path.Combine(elsewhere, "ctx7-other.exe"), "x");
        string search = string.Join(Path.PathSeparator, ["", ".", "relative", "\"" + onPath + "\""]);
        TestRunner.Equal(Path.Combine(onPath, "ctx7-tool.exe"), ExecutableResolver.Find("ctx7-tool.exe", search));
        TestRunner.Equal(null, ExecutableResolver.Find("ctx7-other.exe", search));
        TestRunner.Equal(null, ExecutableResolver.Find("ctx7-absent.exe", search));
        // Rooted paths must exist and come back absolute; empty PATH finds nothing.
        TestRunner.Equal(Path.Combine(elsewhere, "ctx7-other.exe"), ExecutableResolver.Find(Path.Combine(elsewhere, "ctx7-other.exe"), ""));
        TestRunner.Equal(null, ExecutableResolver.Find(Path.Combine(elsewhere, "ctx7-absent.exe"), search));
        TestRunner.Equal(null, ExecutableResolver.Find("ctx7-tool.exe", ""));
        // Relative and empty entries mean the current directory: a file there is not found.
        string saved = Directory.GetCurrentDirectory();
        try
        {
            Directory.SetCurrentDirectory(elsewhere);
            TestRunner.Equal(null, ExecutableResolver.Find("ctx7-other.exe", search));
            // Drive-relative ("D:ctx7-other.exe") and root-relative ("\...\ctx7-other.exe") paths name a real file
            // here, but only through the current directory or drive, so they are refused.
            string full = Path.GetFullPath(elsewhere);
            TestRunner.Assert(File.Exists(full[..2] + "ctx7-other.exe") && File.Exists(full[2..] + @"\ctx7-other.exe"), "Setup: relative forms do not reach the file.");
            TestRunner.Equal(null, ExecutableResolver.Find(full[..2] + "ctx7-other.exe", search));
            TestRunner.Equal(null, ExecutableResolver.Find(full[2..] + @"\ctx7-other.exe", search));
        }
        finally { Directory.SetCurrentDirectory(saved); }
        // A name without an extension finds name.exe, as CreateProcess did, and name.exe wins over a file without one.
        TestRunner.Equal(Path.Combine(onPath, "ctx7-tool.exe"), ExecutableResolver.Find("ctx7-tool", search));
        TestRunner.Equal(Path.Combine(elsewhere, "ctx7-other.exe"), ExecutableResolver.Find(Path.Combine(elsewhere, "ctx7-other"), ""));
        File.WriteAllText(Path.Combine(onPath, "ctx7-tool"), "shim");
        TestRunner.Equal(Path.Combine(onPath, "ctx7-tool.exe"), ExecutableResolver.Find("ctx7-tool", search));
    }

    private static void LaunchByAbsolutePath()
    {
        string root = Path.Combine(TestPaths.WorkRoot, "ctx7-f15b-" + Guid.NewGuid().ToString("N"));
        string onPath = Path.Combine(root, "on path"), decoyDir = Path.Combine(root, "decoy");
        FakeCopy(onPath, "ctx7-found.exe"); FakeCopy(decoyDir, "ctx7-decoy.exe");
        string savedPath = Environment.GetEnvironmentVariable("PATH") ?? "", savedDirectory = Directory.GetCurrentDirectory();
        try
        {
            Environment.SetEnvironmentVariable("PATH", onPath + Path.PathSeparator + savedPath);
            Directory.SetCurrentDirectory(decoyDir);
            // Found on PATH: launched, and it is the PATH copy that ran.
            using (var child = JobProcess.Start(RcloneArguments.ProcessInfo("ctx7-found.exe", ["version"])))
                TestRunner.Assert(child.WaitForExit(20000), "PATH copy did not finish.");
            TestRunner.Assert(File.Exists(Path.Combine(onPath, "calls.jsonl")), "The copy found through PATH did not run.");
            // Only in the current directory: CreateProcess would have started it, the resolver must refuse.
            TestRunner.Throws<Win32Exception>(() => JobProcess.Start(RcloneArguments.ProcessInfo("ctx7-decoy.exe", ["version"])).Dispose());
            TestRunner.Throws<DetachedProcess.NoChildCreatedException>(() => DetachedProcess.CreateSuspended(RcloneArguments.ProcessInfo("ctx7-decoy.exe", ["version"])).Dispose());
            Thread.Sleep(300);
            TestRunner.Assert(!File.Exists(Path.Combine(decoyDir, "calls.jsonl")), "The decoy in the current directory was launched.");
        }
        finally
        {
            Directory.SetCurrentDirectory(savedDirectory);
            Environment.SetEnvironmentVariable("PATH", savedPath);
        }
    }

    private static void UnresolvedIsNotLaunched()
    {
        string root = Path.Combine(TestPaths.WorkRoot, "ctx7-f15c-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        foreach (string missing in new[] { "ctx7-absent-on-path.exe", Path.Combine(root, "absent.exe") })
        {
            var job = Assert.ThrowsWin32(() => JobProcess.Start(RcloneArguments.ProcessInfo(missing, ["version"])).Dispose());
            TestRunner.Equal(2, job.NativeErrorCode);
            var detached = Assert.ThrowsWin32(() => DetachedProcess.CreateSuspended(RcloneArguments.ProcessInfo(missing, ["version"])).Dispose());
            TestRunner.Equal(2, detached.NativeErrorCode);
        }
        // Doctor reports the same lookup result.
        var checks = Doctor.Check(new DbxConfig { RclonePath = Path.Combine(root, "absent.exe") });
        TestRunner.Assert(checks.Any(c => c.Name == "rclone" && !c.Passed));
    }

    private static class Assert
    {
        internal static Win32Exception ThrowsWin32(Action action)
        {
            try { action(); }
            catch (Win32Exception e) { return e; }
            throw new InvalidOperationException("Expected Win32Exception");
        }
    }

    private static void VersionCheckText()
    {
        foreach (string good in new[] { "rclone v1.74.3", "rclone v1.74.3\n- os/version: windows 11\n", "rclone v1.74.3\r\n- os/arch: amd64\r\n", "  rclone v1.74.3  \n" })
        {
            var check = Doctor.VersionCheck(good);
            TestRunner.Assert(check is { Name: "rclone version", Passed: true, Warning: false }, "Verified version warned: " + good);
        }
        foreach (string odd in new[] { "rclone v1.75.0\n- os/arch: amd64\n", "rclone v1.74.30", "rclone v1.74.3-beta.1", "rclone v1.74.2", "rclone 1.74.3", "v1.74.3", "RCLONE V1.74.3", "", "\n", "error text" })
        {
            var check = Doctor.VersionCheck(odd);
            TestRunner.Assert(check is { Name: "rclone version", Passed: true, Warning: true }, "Other version did not warn: " + odd);
            TestRunner.Assert(check.Detail.Contains(Doctor.ExpectedRcloneVersion, StringComparison.Ordinal), "Warning omits the verified version.");
        }
        TestRunner.Assert(Doctor.VersionCheck(null) is { Passed: true, Warning: true } unread && unread.Detail.Contains("could not be read", StringComparison.Ordinal));
        TestRunner.Assert(Doctor.VersionCheck("rclone v1.75.0\n").Detail.Contains("rclone v1.75.0", StringComparison.Ordinal));
    }

    private static void DoctorWarnsOnVersion()
    {
        var config = new DbxConfig { RclonePath = Environment.ProcessPath! };
        try
        {
            string? asked = null;
            Doctor.VersionReaderOverride.Value = path => { asked = path; return "rclone v1.75.0\n- os/arch: amd64\n"; };
            var checks = Doctor.Check(config);
            TestRunner.Equal(Environment.ProcessPath!, asked);
            DoctorCheck version = checks.Single(c => c.Name == "rclone version");
            TestRunner.Assert(version.Passed && version.Warning && version.Detail.Contains("rclone v1.75.0", StringComparison.Ordinal));
            TestRunner.Assert(checks.Single(c => c.Name == "rclone").Passed, "A version warning must not fail the rclone check.");
            TestRunner.Equal("rclone", checks[0].Name); TestRunner.Equal("rclone version", checks[1].Name);

            Doctor.VersionReaderOverride.Value = _ => "rclone v1.74.3\n";
            DoctorCheck verified = Doctor.Check(config).Single(c => c.Name == "rclone version");
            TestRunner.Assert(verified.Passed && !verified.Warning);

            // An rclone that cannot be found has no version to read: only the failing rclone check appears.
            Doctor.VersionReaderOverride.Value = _ => throw new InvalidOperationException("must not be read");
            var missing = Doctor.Check(config with { RclonePath = Path.Combine(TestPaths.WorkRoot, "ctx7-n1-missing", "rclone.exe") });
            TestRunner.Assert(missing.Any(c => c.Name == "rclone" && !c.Passed) && !missing.Any(c => c.Name == "rclone version"));
        }
        finally { Doctor.VersionReaderOverride.Value = null; }
    }

    private static void SetupWarnsOnVersion()
    {
        using var f = new LoginFixture();
        using var session = f.Session();
        try
        {
            Doctor.VersionReaderOverride.Value = _ => "rclone v1.75.0";
            session.CheckRequirements();
        }
        finally { Doctor.VersionReaderOverride.Value = null; }
        TestRunner.Assert(session.Checks.Any(c => c.Name == "rclone version" && c.Warning));
        TestRunner.Assert(session.Next(), "A version warning must not block the setup.");
        session.Back();
        FormTests.Sta(() =>
        {
            using var form = new SetupForm(session);
            var controls = ControlsOf(form).ToArray();
            TestRunner.Assert(controls.OfType<Label>().Any(l => l.Text.Contains(Doctor.ExpectedRcloneVersion, StringComparison.Ordinal)), "No version warning in setup.");
            TestRunner.Assert(controls.OfType<TextBox>().Any(t => t.ReadOnly && t.Text == Doctor.RcloneInstallCommand), "Setup omits the pinned command next to the warning.");
        });
    }

    private static void SetupOpensWithoutVersionRead()
    {
        using var f = new LoginFixture();
        using var session = f.Session();
        int reads = 0;
        FormTests.Sta(() =>
        {
            Doctor.VersionReaderOverride.Value = _ => { Interlocked.Increment(ref reads); return "rclone v1.75.0"; };
            try
            {
                using var form = new SetupForm(session);
                TestRunner.Equal(0, Volatile.Read(ref reads));
                TestRunner.Assert(session.Checks.Any(c => c.Name == "rclone"), "The quick check did not run.");
                TestRunner.Assert(!session.Checks.Any(c => c.Name == "rclone version"), "The constructor read the rclone version.");
            }
            finally { Doctor.VersionReaderOverride.Value = null; }
        });
    }

    private static void HighDpiInOnePlace()
    {
        string tray = Path.Combine(UnitTests.RepositoryRoot(), "src", "DbxLight.Tray");
        string project = File.ReadAllText(Path.Combine(tray, "DbxLight.Tray.csproj")), program = File.ReadAllText(Path.Combine(tray, "Program.cs"));
        TestRunner.Assert(!project.Contains("ApplicationHighDpiMode", StringComparison.Ordinal), "The project file still sets ApplicationHighDpiMode.");
        const string call = "Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);";
        TestRunner.Equal(1, program.Split(call).Length - 1);
        TestRunner.Assert(!program.Contains("ApplicationConfiguration.Initialize", StringComparison.Ordinal), "Initialize() would apply a different DPI mode.");
        // The call has to come before anything creates a window or enables visual styles.
        int at = program.IndexOf(call, StringComparison.Ordinal);
        TestRunner.Assert(at > 0 && at < program.IndexOf("Application.EnableVisualStyles", StringComparison.Ordinal) && at < program.IndexOf("Application.Run", StringComparison.Ordinal));
    }
}
