using System.Globalization;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Text.Json;

namespace DbxLight.Core;

internal static class RenameRescue
{
    internal static bool LocalError(Exception error) =>
        error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or InvalidOperationException or JsonException;

    internal static RenameNotice Copy(RuntimeState state, RenameLogLine folder, IEnumerable<RenameLogLine> history,
        bool logGap, CancellationToken token, Func<string, long>? freeSpace = null, Action<string>? beforeCopy = null)
    {
        DbxConfig config = state.ActiveConfig;
        string cache = RescuePaths.Full(Path.Combine(config.CacheDir, "vfs"));
        string? dataRoot = state.CacheDataRoot;
        string old = folder.Path, next = folder.Destination!;
        int copied = 0, failed = 0;
        string? firstPath = null, firstReason = null;
        string oldPrefix = old + "/", newPrefix = next + "/";
        var expected = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        freeSpace ??= path => new DriveInfo(Path.GetPathRoot(path)!).AvailableFreeSpace;

        void Report(string path, string reason)
        {
            failed++;
            firstPath ??= path;
            firstReason ??= reason;
            MountController.LogEvent(config, $"改名時のコピー {path} | {reason}", false);
        }

        // History identifies names whose cache body may have already disappeared. The scan below
        // copies bodies regardless of their upload history or any apparent cloud success.
        foreach (var line in history)
        {
            string? suffix = line.Path.StartsWith(oldPrefix, StringComparison.OrdinalIgnoreCase) ? line.Path[oldPrefix.Length..] : null;
            if (suffix is null || line.Destination is { } into && !into.Equals(newPrefix + suffix, StringComparison.OrdinalIgnoreCase))
                continue;
            try { expected.TryAdd(Disk(suffix), suffix); }
            catch (Exception e) when (LocalError(e)) { Report(newPrefix + suffix, Problem(e)); }
        }

        void Save(string path, string suffix, string? problem = null)
        {
            string from = string.IsNullOrEmpty(suffix) ? old : oldPrefix + suffix;
            string to = string.IsNullOrEmpty(suffix) ? next : newPrefix + suffix;
            var info = new RenameRescueInfo(from, to);
            RescueRecord? plan = null;
            try
            {
                string relative = Path.GetRelativePath(cache, path);
                if (!MountPaths.IsSameOrBelow(path, cache)) throw new IOException("The cache name escaped its root.");
                var entry = new CacheEntry(relative, path, Path.Combine(config.CacheDir, "vfsMeta", relative),
                    true, false, false, null, null, null, null, false, null);
                plan = RescueStore.Plan(config, entry, null, "folder_rename_copy", copy: info);
                if (problem is null)
                {
                    token.ThrowIfCancellationRequested();
                    WriteCopy(plan, dataRoot!, freeSpace, token, beforeCopy);
                    copied++;
                    return;
                }
            }
            catch (Exception e) when (LocalError(e)) { problem = Problem(e); }
            if (problem is null) return;
            if (plan is not null)
            {
                try
                {
                    var observed = RescueStore.Read(plan.RecordPath, config);
                    if (observed.RecordStatus == "verified") plan = observed;
                    RescueStore.Save(plan with { MoveCompleted = true, Reason = problem, RenameCopy = info with { Failure = problem } });
                }
                catch (Exception e) when (LocalError(e)) { problem += "（退避記録も保存できませんでした）"; }
            }
            else problem += "（退避記録も保存できませんでした）";
            Report(to, problem);
        }

        void Walk(string path, string top)
        {
            try
            {
                RescuePaths.Ancestors(path);
                foreach (string item in Directory.EnumerateFileSystemEntries(path))
                {
                    token.ThrowIfCancellationRequested();
                    string relative = Path.GetRelativePath(top, item).Replace('\\', '/');
                    string suffix = expected.GetValueOrDefault(relative) ??
                        (RecoveryCacheNames.TryDecode(relative, out string decoded) ? decoded : relative);
                    try
                    {
                        var attributes = File.GetAttributes(item);
                        if ((attributes & FileAttributes.ReparsePoint) != 0) Save(item, suffix, "別の場所を参照するリンクです。");
                        else if ((attributes & FileAttributes.Directory) != 0) { Walk(item, top); continue; }
                        else Save(item, suffix);
                    }
                    catch (Exception e) when (LocalError(e)) { Save(item, suffix, Problem(e)); }
                    expected.Remove(relative);
                }
            }
            catch (DirectoryNotFoundException) { } // The old directory may have moved as a whole.
            catch (Exception e) when (LocalError(e)) { Save(path, path == top ? "" : Path.GetRelativePath(top, path).Replace('\\', '/'), Problem(e)); }
        }

        try
        {
            if (dataRoot is null || !MountPaths.IsSameOrBelow(RescuePaths.Full(dataRoot), cache))
                Report(next, "キャッシュ本体の場所を確認できません。");
            else
            {
                string from = Path.Combine(dataRoot, Disk(old)), to = Path.Combine(dataRoot, Disk(next));
                if (!RescuePaths.Same(from, to)) Walk(from, from);
                Walk(to, to);
                foreach (var (relative, suffix) in expected)
                {
                    token.ThrowIfCancellationRequested();
                    string at = Path.Combine(to, relative), former = Path.Combine(from, relative);
                    if (File.Exists(at)) Save(at, suffix);
                    else if (File.Exists(former)) Save(former, suffix);
                    else Save(at, suffix, "旧名と新名のどちらにもキャッシュ本体が見つかりません。");
                }
            }
        }
        catch (Exception e) when (LocalError(e)) { Report(next, Problem(e)); }
        if (logGap) Report(next, "ログの一部から候補を特定できませんでした。");

        string message = $"フォルダの改名に伴い {copied} 件を手元に写しました。ドライブの新しい名前にそろっているか確認してください。";
        if (firstPath is not null)
            message += $"\n確認が必要な {failed} 件: {(firstPath.Length <= 70 ? firstPath : firstPath[..69] + "…")}。{firstReason}";
        message += "\n保存先と理由は dbxl rescue list --all";
        return new("フォルダ改名時のファイルの写し", message, copied, failed);
    }

    private static string Disk(string path) => RescueStore.SafeRelative(RecoveryCacheNames.EncodeForDisk(path));

    private static void WriteCopy(RescueRecord plan, string cacheRoot, Func<string, long> freeSpace, CancellationToken token, Action<string>? beforeCopy)
    {
        RescuePaths.Ancestors(plan.OriginalPath);
        using var input = PendingCacheInspector.OpenObservation(plan.OriginalPath);
        long length = input.Length;
        DateTime modified = File.GetLastWriteTimeUtc(input.SafeFileHandle);
        double floor = MinFree(plan.Origin.CacheMinFreeSpace);
        if (freeSpace(cacheRoot) < floor || freeSpace(plan.DestinationPath) - length < floor)
            throw new LowSpaceException();

        bool complete = CompleteMetadata(plan.OriginalMetadataPath, length);
        RescueStore.Save(plan with { ModifiedUtc = modified, Size = length }); // An interrupted copy remains listed with its destination.
        PrivateStateFiles.EnsureParent(plan.DestinationPath);
        using var parent = PrivateStateFiles.LockParent(plan.DestinationPath);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[64 * 1024];
        long written = 0;
        using (var target = new FileInfo(plan.DestinationPath).Create(FileMode.CreateNew, FileSystemRights.Write,
            FileShare.Read | FileShare.Delete, buffer.Length, FileOptions.SequentialScan, PrivateStateFiles.FileSecurity()))
        {
            beforeCopy?.Invoke(plan.OriginalPath);
            while (written < length)
            {
                token.ThrowIfCancellationRequested();
                int count = input.Read(buffer, 0, (int)Math.Min(length - written, buffer.Length));
                if (count == 0) break;
                target.Write(buffer, 0, count);
                hash.AppendData(buffer, 0, count);
                written += count;
            }
            target.Flush(flushToDisk: true);
        }
        complete &= written == length && input.Length == length && File.GetLastWriteTimeUtc(input.SafeFileHandle) == modified &&
            CompleteMetadata(plan.OriginalMetadataPath, length);
        RescueStore.Save(plan with { ModifiedUtc = modified, Size = written, CompleteData = complete, MoveCompleted = true,
            RenameCopy = plan.RenameCopy! with { Sha256 = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant() } });
    }

    private static bool CompleteMetadata(string path, long length)
    {
        try
        {
            RescuePaths.Ancestors(path);
            using var source = PendingCacheInspector.OpenObservation(path);
            if (source.Length > 256 * 1024) return false;
            using var doc = JsonDocument.Parse(source);
            var metadata = doc.RootElement;
            if (metadata.GetProperty("Dirty").GetBoolean() || metadata.GetProperty("Size").GetInt64() != length) return false;
            if (length == 0) return true;
            long end = 0;
            foreach (var range in metadata.GetProperty("Rs").EnumerateArray())
            {
                long offset = range.GetProperty("Pos").GetInt64(), size = range.GetProperty("Size").GetInt64();
                if (offset < 0 || offset > end || size < 0 || size > length - offset) return false;
                end = Math.Max(end, offset + size);
            }
            return end == length;
        }
        catch (Exception e) when (LocalError(e) || e is KeyNotFoundException) { return false; }
    }

    private static double MinFree(string value)
    {
        DbxConfig.ValidateSize(value, nameof(DbxConfig.CacheMinFreeSpace));
        int unit = value.IndexOfAny("bBkKmMgGtTpP".ToCharArray());
        int power = "BKMGTP".IndexOf(char.ToUpperInvariant(value[unit]));
        return double.Parse(value[..unit], CultureInfo.InvariantCulture) * Math.Pow(1024, power);
    }

    private sealed class LowSpaceException() : IOException;
    private static string Problem(Exception e) => e switch
    {
        LowSpaceException => "空き容量が退避に必要な下限を下回ります。",
        FileNotFoundException or DirectoryNotFoundException => "キャッシュ本体が見つかりません。",
        UnauthorizedAccessException => "読み取りまたは保存の権限がありません。",
        _ => $"本体を開くか保存できません（エラー {e.HResult}）。"
    };
}
