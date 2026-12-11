using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DbxLight.Core;

namespace DbxLight.Tests;

internal static class RenameSmallTests
{
    internal static void Run(TestRunner runner)
    {
        runner.Test("rename copy uses the recording outlet on a non-input desktop", DesktopProof.CheckOutlet);
        runner.Test("rename copy parses a folder completion, a move, and an ordinary file line", Parses);
        runner.Test("rename copy keeps queued, uploading and recently uploaded bodies at either name", CopiesBothNames);
        runner.Test("rename copy hashes the saved image and marks a body changed while open", Writer);
        runner.Test("rename copy records missing, unreadable and low-capacity paths in the notice and store", Failures);
        runner.Test("rename copy survives log rotation, waits for a complete line and records only one notice", Once);
        runner.Test("rename copy leaves a readable incomplete plan when the background copy is canceled", Interrupted);
        runner.Test("rename copy retains manual acknowledgement and leaves the regular rescue queue unchanged", Acknowledge);
        runner.Test("rename copy does not hold status, stop or restart while its output is still open", Lifecycle);
    }

    private static string Info(string name, string message) =>
        DateTime.Now.ToString("yyyy/MM/dd HH:mm:ss", CultureInfo.InvariantCulture) + $" INFO  : {name}: vfs cache: {message}";
    private static string Renamed(string from, string to) => Info(from + "/", "renamed dir in cache to " + JsonSerializer.Serialize(to + "/"));

    private static void Parses()
    {
        var folder = RenameRescueWatch.Parse(Renamed("a/前", "b/後"))!;
        TestRunner.Assert(folder.Folder);
        TestRunner.Equal("a/前", folder.Path);
        TestRunner.Equal("b/後", folder.Destination!);
        var child = RenameRescueWatch.Parse(Info("a/前/child.bin", "renamed in cache to \"b/後/child.bin\""))!;
        TestRunner.Assert(!child.Folder);
        TestRunner.Equal("b/後/child.bin", child.Destination!);
        TestRunner.Equal("b/あ", RenameRescueWatch.Parse(Info("a/", """renamed dir in cache to "b/\xe3\x81\x82/" """.TrimEnd()))!.Destination!);
        TestRunner.Assert(RenameRescueWatch.Parse(Renamed("../bad", "b")) is null);
        TestRunner.Assert(RenameRescueWatch.Parse(Info("outside", "some unrelated activity")) is null);
    }

    private static void CopiesBothNames()
    {
        var f = new Cache();
        string queued = f.Body("before/waiting.dat", "queued", dirty: true);
        string uploading = f.Body("after/sending.dat", "sending", dirty: true);
        string recently = f.Body("after/finished.dat", "finished");
        string earlier = f.Body("before/finished.dat", "earlier edition");
        f.Body("outside/unrelated.dat", "outside");
        var notice = f.Copy("before", "after", ["before/waiting.dat", "before/sending.dat", "before/finished.dat"]);
        TestRunner.Equal(4, notice.Copied);
        TestRunner.Equal(0, notice.Failed);
        var items = f.Records();
        TestRunner.Equal(4, items.Length);
        foreach (string source in new[] { queued, uploading, recently, earlier })
        {
            var row = items.Single(r => r.OriginalPath == source);
            TestRunner.Equal(File.ReadAllText(source), File.ReadAllText(row.DestinationPath));
            TestRunner.Equal(Hash(row.DestinationPath), row.RenameCopy!.Sha256!);
            TestRunner.Equal(new FileInfo(source).Length, row.Size);
        }
        TestRunner.Assert(items.Single(r => r.OriginalPath == recently).CompleteData);
        TestRunner.Assert(!items.Single(r => r.OriginalPath == uploading).CompleteData);
        TestRunner.Equal(0, RescueStore.Pending(f.Config).Count);
    }

    private static void Writer()
    {
        var f = new Cache();
        string source = f.Body("after/body.bin", "old bytes");
        using var writer = new FileStream(source, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        var notice = f.Copy("before", "after", [], beforeCopy: _ =>
        {
            writer.Write(Encoding.UTF8.GetBytes("a newer, longer image"));
            writer.Flush(flushToDisk: true);
        });
        TestRunner.Equal(1, notice.Copied);
        var copy = f.Records().Single();
        writer.Dispose();
        TestRunner.Equal("a newer, longer image", File.ReadAllText(source));
        TestRunner.Assert(!copy.CompleteData && copy.MoveCompleted);
        TestRunner.Equal(Hash(copy.DestinationPath), copy.RenameCopy!.Sha256!);
        TestRunner.Equal(9L, copy.Size);
    }

    private static void Failures()
    {
        var f = new Cache();
        string source = f.Body("after/busy.bin", "busy");
        using (new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var notice = f.Copy("before", "after", ["before/not-found.bin", "before/busy.bin"]);
            TestRunner.Equal(2, notice.Failed);
            TestRunner.Assert(notice.Message.Contains("after/busy.bin", StringComparison.Ordinal));
        }
        var problems = f.Records().Select(r => r.RenameCopy!).ToArray();
        TestRunner.Assert(problems.Any(p => p.NewPath == "after/not-found.bin" && p.Failure!.Contains("見つかりません")));
        TestRunner.Assert(problems.Any(p => p.NewPath == "after/busy.bin" && p.Failure!.Contains("開くか保存")));
        var low = f.Copy("before", "after", [], _ => 1024 * 1024 - 1);
        TestRunner.Equal(0, low.Copied);
        TestRunner.Equal(1, low.Failed);
        TestRunner.Assert(low.Message.Contains("空き容量") && low.Message.Contains("after/busy.bin"));
        TestRunner.Assert(f.Records().All(r => !File.Exists(r.DestinationPath)));
        TestRunner.Equal("busy", File.ReadAllText(source));
        TestRunner.Equal(1, f.Copy("before", "after", [], _ => 1024 * 1024 + 4).Copied);
    }

    private static void Once()
    {
        var f = new Cache();
        f.Body("after/body.bin", "body");
        string log = MountLogStore.FilePath(f.State.LogCapture);
        var notices = new ConcurrentQueue<RenameNotice>();
        using (var stopping = new CancellationTokenSource())
        {
            var watch = RenameRescueWatch.RunAsync(f.ConfigPath, f.StatePath, notices.Enqueue, stopping.Token);
            try
            {
                File.AppendAllText(log, Info("before/body.bin", "upload succeeded try #1") + "\n" + Renamed("before", "after"), Encoding.UTF8);
                Thread.Sleep(600);
                TestRunner.Equal(0, notices.Count);
                File.AppendAllText(log, "\n", Encoding.UTF8);
                File.Move(log, Path.Combine(Path.GetDirectoryName(log)!, "mount-2026-01-02T03-04-05.000.log"));
                File.WriteAllText(log, Info("before/body.bin", "some unrelated activity") + "\n", new UTF8Encoding(false));
                Unit5Fixture.Wait(() => notices.Count != 0, "The rename was not observed after rotation.", 10);
                TestRunner.Equal(1, notices.Single().Copied);
            }
            finally { Stop(watch, stopping); }
        }
        using var reopened = new CancellationTokenSource();
        var retry = RenameRescueWatch.RunAsync(f.ConfigPath, f.StatePath, notices.Enqueue, reopened.Token);
        try { Thread.Sleep(650); TestRunner.Equal(1, notices.Count); TestRunner.Equal(1, f.Records().Length); }
        finally { Stop(retry, reopened); }
    }

    private static void Interrupted()
    {
        var f = new Cache();
        f.Body("after/body.bin", "will remain");
        using var stopping = new CancellationTokenSource();
        TestRunner.Throws<OperationCanceledException>(() =>
            f.Copy("before", "after", [], beforeCopy: _ => stopping.Cancel(), token: stopping.Token));
        var row = f.Records().Single();
        TestRunner.Assert(!row.MoveCompleted && !row.CompleteData && File.Exists(row.DestinationPath));
        TestRunner.Assert(row.NextAction.Contains("途中"));
        TestRunner.Equal("will remain", File.ReadAllText(row.OriginalPath));
    }

    private static void Acknowledge()
    {
        var f = new Cache();
        f.Body("after/body.bin", "keep");
        f.Copy("before", "after", []);
        var controller = new MountController(new ConfigStore(f.ConfigPath),
            new StateStore(Path.Combine(Path.GetDirectoryName(f.StatePath)!, "stopped.json")));
        TestRunner.Equal(0, controller.RescueList().Count);
        var row = controller.RescueList(includeRenameCopies: true).Single();
        controller.AcknowledgeRescue(row.Id);
        TestRunner.Equal(0, controller.RescueList(includeRenameCopies: true).Count);
        TestRunner.Assert(File.Exists(row.DestinationPath) && File.Exists(row.RecordPath));
    }

    private static void Lifecycle()
    {
        using var mount = new Unit5Fixture("rename-copy-lifecycle");
        mount.Start();
        var f = new Cache();
        f.Body("after/body.bin", "copy");
        using var copying = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        Task<RenameNotice> work = Task.Run(() => f.Copy("before", "after", [], beforeCopy: _ =>
        {
            copying.Set();
            TestRunner.Assert(release.Wait(TimeSpan.FromSeconds(45)), "Copy barrier not released.");
        }));
        try
        {
            TestRunner.Assert(copying.Wait(TimeSpan.FromSeconds(8)), "No copy opened.");
            TestRunner.Assert(mount.Controller.Status().Running && !work.IsCompleted);
            var restarted = Task.Run(mount.Controller.Restart).WaitAsync(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
            TestRunner.Assert(restarted.Pid > 0 && !work.IsCompleted);
            var stopped = Task.Run(() => mount.Controller.Stop()).WaitAsync(TimeSpan.FromSeconds(15)).GetAwaiter().GetResult();
            TestRunner.Assert(stopped.WasRunning && !work.IsCompleted);
        }
        finally { release.Set(); }
        TestRunner.Equal(1, work.GetAwaiter().GetResult().Copied);
    }

    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();

    private static void Stop(Task watch, CancellationTokenSource stop)
    {
        stop.Cancel();
        try { watch.GetAwaiter().GetResult(); } catch (OperationCanceledException) { }
    }

    // The test executable is the only process that chooses this outlet. It has no window or tray instance.
    internal static int Record(string config, string state, string output, string finish)
    {
        using var stop = new CancellationTokenSource();
        using var record = new StreamWriter(output, append: false, new UTF8Encoding(false)) { AutoFlush = true };
        record.WriteLine(JsonSerializer.Serialize(new { mode = "recording", windows = false }));
        var watch = RenameRescueWatch.RunAsync(config, state, notice => record.WriteLine(JsonSerializer.Serialize(notice)), stop.Token);
        try
        {
            Unit5Fixture.Wait(() => File.Exists(finish) || watch.IsCompleted, "The live recorder did not receive its finish signal.", 1800);
            if (watch.IsCompleted) watch.GetAwaiter().GetResult();
        }
        finally { Stop(watch, stop); }
        return 0;
    }

    private sealed class Cache
    {
        private readonly string root = Path.Combine(TestPaths.WorkRoot, "rename-small-" + Guid.NewGuid().ToString("N"));
        internal DbxConfig Config { get; }
        internal RuntimeState State { get; }
        internal string ConfigPath => Path.Combine(root, "settings", "config.json");
        internal string StatePath => Path.Combine(root, "state", "state.json");

        internal Cache()
        {
            Config = new()
            {
                Remote = "local:", CacheDir = Path.Combine(root, "cache"), LogDir = Path.Combine(root, "logs"),
                RescueDir = Path.Combine(root, "rescue"), CacheMinFreeSpace = "1M", UpdateCheck = false
            };
            new ConfigStore(ConfigPath).Save(Config);
            State = new()
            {
                ActiveConfig = Config, ConfigPath = ConfigPath, GenerationId = Guid.NewGuid().ToString("N"),
                CacheDataRoot = Path.Combine(Config.CacheDir, "vfs", "local"),
                CacheMetadataRoot = Path.Combine(Config.CacheDir, "vfsMeta", "local"),
                LogCapture = MountLogStore.Prepare(ConfigPath, Config)
            };
            TestRunner.Assert(State.LogCapture.Captured && State.LogCapture.InitialFileId is not null);
            new StateStore(StatePath).Save(State);
        }

        internal string Body(string relative, string content, bool dirty = false)
        {
            string path = Path.Combine(State.CacheDataRoot!, relative);
            string info = Path.Combine(State.CacheMetadataRoot!, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            Directory.CreateDirectory(Path.GetDirectoryName(info)!);
            File.WriteAllText(path, content, new UTF8Encoding(false));
            int bytes = Encoding.UTF8.GetByteCount(content);
            File.WriteAllText(info, JsonSerializer.Serialize(new { Dirty = dirty, Size = bytes, Rs = new[] { new { Pos = 0, Size = bytes } } }));
            return Path.GetFullPath(path);
        }

        internal RenameNotice Copy(string old, string next, string[] expected, Func<string, long>? freeSpace = null,
            Action<string>? beforeCopy = null, CancellationToken token = default) =>
            RenameRescue.Copy(State, RenameRescueWatch.Parse(Renamed(old, next))!,
                expected.Select(path => RenameRescueWatch.Parse(Info(path, "upload succeeded try #1"))!),
                false, token, freeSpace, beforeCopy);

        internal RescueRecord[] Records() => RescueStore.List(Config, includeCopies: true).ToArray();
    }
}
