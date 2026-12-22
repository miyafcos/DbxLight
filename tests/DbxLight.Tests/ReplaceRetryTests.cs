using System.Diagnostics;
using System.Text.Json;
using DbxLight.Core;

namespace DbxLight.Tests;

/// <summary>Focused checks for the 0.3.1 startup fix: state replaces survive brief foreign handles.</summary>
internal static class ReplaceRetryTests
{
    internal static int Run()
    {
        int failed = 0;
        void Check(string name, Action body)
        {
            try { body(); Console.WriteLine("PASS " + name); }
            catch (Exception e) { failed++; Console.WriteLine("FAIL " + name + ": " + e.GetType().Name + ": " + e.Message); }
        }
        string root = Path.Combine(UnitTests.RepositoryRoot(), "_test-work", "replace-" + Guid.NewGuid().ToString("N"));
        PrivateStateFiles.EnsureParent(Path.Combine(root, "x.json"));
        try
        {
            Check("replace waits for a brief reader without delete sharing", () =>
            {
                string path = Path.Combine(root, "a.json");
                PrivateJsonFile.Write(path, new { n = 1 });
                var reader = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                var release = Task.Run(() => { Thread.Sleep(400); reader.Dispose(); });
                var sw = Stopwatch.StartNew();
                PrivateJsonFile.Write(path, new { n = 2 });
                release.Wait();
                if (sw.ElapsedMilliseconds < 300) throw new Exception("Replace did not wait for the reader.");
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                if (doc.RootElement.GetProperty("n").GetInt32() != 2) throw new Exception("Value was not replaced.");
                if (Directory.GetFiles(root, "a.json.pending-*").Length != 0) throw new Exception("Pending file left behind.");
            });
            Check("replace still fails when the reader never lets go", () =>
            {
                string path = Path.Combine(root, "b.json");
                PrivateJsonFile.Write(path, new { n = 1 });
                using var reader = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                try { PrivateJsonFile.Write(path, new { n = 2 }); throw new Exception("Replace unexpectedly succeeded."); }
                catch (Exception e) when (PrivateJsonFile.IsTransientReplaceFailure(e)) { }
                if (Directory.GetFiles(root, "b.json.pending-*").Length != 0) throw new Exception("Pending file left behind.");
            });
            Check("runtime state save waits for a brief reader without delete sharing", () =>
            {
                var store = new StateStore(Path.Combine(root, "runtime.json"));
                store.Save(new RuntimeState { RestartCount = 1 });
                var reader = new FileStream(store.PathName, FileMode.Open, FileAccess.Read, FileShare.Read);
                var release = Task.Run(() => { Thread.Sleep(400); reader.Dispose(); });
                var sw = Stopwatch.StartNew();
                store.Save(new RuntimeState { RestartCount = 2 });
                release.Wait();
                if (sw.ElapsedMilliseconds < 300) throw new Exception("Save did not wait for the reader.");
                if (store.Load()!.RestartCount != 2) throw new Exception("State was not replaced.");
                if (Directory.GetFiles(root, "runtime.json.pending-*").Length != 0) throw new Exception("Pending file left behind.");
            });
            Check("runtime state save fails cleanly when the reader never lets go", () =>
            {
                var store = new StateStore(Path.Combine(root, "held.json"));
                store.Save(new RuntimeState { RestartCount = 1 });
                using (new FileStream(store.PathName, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    bool refused = false;
                    try { store.Save(new RuntimeState { RestartCount = 2 }); }
                    catch (Exception e) when (PrivateJsonFile.IsTransientReplaceFailure(e)) { refused = true; }
                    if (!refused) throw new Exception("Save unexpectedly succeeded.");
                }
                if (store.Load()!.RestartCount != 1) throw new Exception("Failed save changed the state.");
                if (Directory.GetFiles(root, "held.json.pending-*").Length != 0) throw new Exception("Pending file left behind.");
            });
            Check("progress saves are thinned but stage changes and the last item are kept", () =>
            {
                string state = Path.Combine(root, "s.state.json");
                using var prep = StartupPreparation.Begin(state, Path.Combine(root, "c.json"));
                string file = state + ".preparation.json";
                var sw = Stopwatch.StartNew();
                for (int i = 1; i <= 5000; i++) prep.Update("退避", i, 5000);
                if (sw.Elapsed > TimeSpan.FromSeconds(10)) throw new Exception("Updates are not thinned: " + sw.Elapsed);
                string text = File.ReadAllText(file);
                if (!text.Contains("\"completed\": 5000") && !text.Contains("\"completed\":5000")) throw new Exception("Last item not saved: " + text);
                prep.Update("照合", 0, 10);
                text = File.ReadAllText(file);
                if (!text.Contains("照合") && !text.Contains("\\u7167\\u5408")) throw new Exception("Stage change not saved: " + text);
            });
        }
        finally { try { Directory.Delete(root, true); } catch { } }
        Console.WriteLine(failed == 0 ? "ALL PASS" : failed + " FAILED");
        return failed == 0 ? 0 : 1;
    }
}
