using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace DbxLight.Core;

internal sealed record RenameNotice(string Title, string Message, int Copied, int Failed);
internal sealed record RenameLogLine(DateTimeOffset Time, string Path, string? Destination, bool Folder);

internal sealed class RenameRescueWatch(RuntimeState mount, Action<RenameNotice> notify, Action<string>? beforeCopy)
{
    private sealed record Cursor(string Generation, string? File, long Offset, DateTimeOffset Time);
    private const int HistoryLimit = 8192, LineLimit = 256 * 1024;
    private static readonly TimeSpan Recent = TimeSpan.FromMinutes(30);
    private readonly string folder = mount.LogCapture.Directory!;
    private readonly Queue<RenameLogLine> recent = new();
    private DateTimeOffset lostThrough;
    private Cursor? cursor;
    private bool logGap;

    internal static Task RunAsync(string configPath, string statePath, Action<RenameNotice> notify, CancellationToken token,
        Action<string>? beforeCopy = null) => Task.Run(async () =>
    {
        RenameRescueWatch? watch = null;
        string? generation = null;
        while (!token.IsCancellationRequested)
        {
            try
            {
                var state = PrivateJsonFile.Read<RuntimeState>(statePath);
                if (state is { LogCapture.Captured: true, LogCapture.Directory: { } directory } &&
                    RescuePaths.Same(state.ConfigPath, configPath) &&
                    RescuePaths.Same(directory, MountLogStore.Folder(configPath, state.ActiveConfig)))
                {
                    if (watch is null || generation != state.GenerationId)
                    {
                        watch = new(state, notify, beforeCopy);
                        generation = state.GenerationId;
                    }
                    watch.Poll(state, token);
                }
            }
            catch (Exception e) when (RenameRescue.LocalError(e))
            {
                watch?.MarkLogGap();
            }
            await Task.Delay(250, token).ConfigureAwait(false);
        }
    }, token);

    private string CursorPath => Path.Combine(folder, "rename-copy-cursor.json");

    private void MarkLogGap()
    {
        if (logGap) return;
        logGap = true;
        MountController.LogEvent(mount.ActiveConfig, "フォルダ改名のログを続けて読めません。一部の候補を特定できない場合があります。", false);
    }

    private void Poll(RuntimeState observed, CancellationToken token)
    {
        mount = observed;
        if (cursor is null)
        {
            Cursor? restored = null;
            try { restored = PrivateJsonFile.Read<Cursor>(CursorPath); }
            catch (Exception e) when (RenameRescue.LocalError(e)) { MarkLogGap(); }
            cursor = restored?.Generation == mount.GenerationId && restored.Offset >= 0 ? restored :
                new(mount.GenerationId, mount.LogCapture.InitialFileId, mount.LogCapture.Bytes,
                    mount.LogCapture.StartedUtc?.AddSeconds(-1) ?? DateTimeOffset.UtcNow);
        }

        string active = MountLogStore.FilePath(mount.LogCapture);
        using var current = OpenLog(active);
        string currentId = FileId(current) ?? throw new IOException("Cannot identify the mount log.");
        if (cursor.File == currentId)
        {
            Read(current, currentId, token);
            return;
        }

        bool found = false;
        foreach (string path in MountLogStore.RotatedFiles(folder).TakeLast(4))
        {
            try
            {
                using var previous = OpenLog(path);
                string? id = FileId(previous);
                if (id == currentId) break;
                if (id is null || !found && id != cursor.File) continue;
                found = true;
                if (!Read(previous, id, token)) MarkLogGap();
                if (token.IsCancellationRequested) return;
            }
            catch (FileNotFoundException) { MarkLogGap(); }
        }
        if (!found && cursor.File is not null) MarkLogGap();
        Read(current, currentId, token);
    }

    private static FileStream OpenLog(string path)
    {
        RescuePaths.Ancestors(path);
        return PendingCacheInspector.OpenObservation(path);
    }

    // A partially written last line stays at its last complete byte until the next observation.
    private bool Read(FileStream file, string id, CancellationToken token)
    {
        long start = cursor!.File == id ? cursor.Offset : 0;
        if (start > file.Length) { MarkLogGap(); start = 0; }
        file.Position = start;
        using var line = new MemoryStream();
        int octet;
        while (!token.IsCancellationRequested && (octet = file.ReadByte()) >= 0)
        {
            if (octet != '\n')
            {
                if (line.Length <= LineLimit) line.WriteByte((byte)octet);
                continue;
            }
            cursor = cursor with { File = id, Offset = file.Position };
            bool oversized = line.Length > LineLimit;
            string text = oversized ? "" : Encoding.UTF8.GetString(line.GetBuffer(), 0, (int)line.Length).TrimEnd('\r');
            RenameLogLine? entry = Parse(text);
            line.SetLength(0);
            if (oversized || entry is null && text.Contains("vfs cache: renamed dir in cache", StringComparison.Ordinal)) MarkLogGap();
            if (entry is null || entry.Time < (mount.LogCapture.StartedUtc?.AddSeconds(-1) ?? cursor.Time)) continue;
            if (!entry.Folder)
            {
                if (recent.Count == HistoryLimit) lostThrough = recent.Dequeue().Time;
                recent.Enqueue(entry);
                continue;
            }

            var result = RenameRescue.Copy(mount, entry, recent.Where(fact => entry.Time - fact.Time <= Recent),
                logGap || lostThrough > entry.Time - Recent, token, beforeCopy: beforeCopy);
            if (token.IsCancellationRequested) return false;
            cursor = cursor with { Time = entry.Time };
            try { PrivateJsonFile.Write(CursorPath, cursor); }
            catch (Exception e) when (RenameRescue.LocalError(e)) { MarkLogGap(); }
            notify(result);
        }
        cursor = cursor with { File = id, Offset = cursor.File == id ? cursor.Offset : 0 };
        return line.Length == 0;
    }

    internal static RenameLogLine? Parse(string line)
    {
        const string info = "INFO  : ", marker = ": vfs cache: ";
        const string directory = "renamed dir in cache to ", file = "renamed in cache to ";
        if (line.Length <= 20 || !DateTimeOffset.TryParseExact(line[..19], "yyyy/MM/dd HH:mm:ss",
            CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var time)) return null;
        int level = line.IndexOf(info, 19, StringComparison.Ordinal);
        if (level < 0) return null;
        int name = level + info.Length;
        int message = line.IndexOf(marker, name, StringComparison.Ordinal);
        if (message < 0) return null;
        string what = line[(message + marker.Length)..];
        bool folder = what.StartsWith(directory, StringComparison.Ordinal);
        bool moved = folder || what.StartsWith(file, StringComparison.Ordinal);
        if (!moved && !what.StartsWith("queuing for upload", StringComparison.Ordinal) &&
            !what.StartsWith("upload succeeded try #", StringComparison.Ordinal) &&
            !what.Equals("upload canceled", StringComparison.Ordinal)) return null;
        string old = line[name..message].TrimEnd('/');
        string? next = moved ? GoQuoted.TryUnquote(what[(folder ? directory.Length : file.Length)..])?.TrimEnd('/') : null;
        return Usable(old) && (!moved || Usable(next)) ? new(time, old, next, folder) : null;
    }

    private static bool Usable(string? path) => !string.IsNullOrEmpty(path) &&
        !path.Any(char.IsControl) && path.Split('/').All(part => part is not ("" or "." or ".."));

    [StructLayout(LayoutKind.Sequential)]
    private struct FileIdentity { public ulong Volume; public Guid Id; }
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int kind, out FileIdentity value, int size);
    internal static string? FileId(FileStream open) =>
        GetFileInformationByHandleEx(open.SafeFileHandle, 18, out var value, Marshal.SizeOf<FileIdentity>())
        ? $"{value.Volume:X16}{value.Id:N}" : null;
}

internal static class GoQuoted
{
    // Parses a Go interpreted string literal as produced by strconv.Quote.
    internal static string? TryUnquote(string quoted)
    {
        if (quoted.Length < 2 || quoted[0] != '"' || quoted[^1] != '"') return null;
        var bytes = new List<byte>(quoted.Length);
        Span<byte> scratch = stackalloc byte[4];
        for (int i = 1; i < quoted.Length - 1; i++)
        {
            char c = quoted[i];
            if (c == '"' || c == '\n') return null;
            if (c != '\\')
            {
                int count;
                if (char.IsHighSurrogate(c) && i + 1 < quoted.Length - 1 && char.IsLowSurrogate(quoted[i + 1]))
                { count = Encoding.UTF8.GetBytes(quoted.AsSpan(i, 2), scratch); i++; }
                else count = Encoding.UTF8.GetBytes(quoted.AsSpan(i, 1), scratch);
                for (int k = 0; k < count; k++) bytes.Add(scratch[k]);
                continue;
            }
            if (++i >= quoted.Length - 1) return null;
            char e = quoted[i];
            switch (e)
            {
                case 'a': bytes.Add(7); break;
                case 'b': bytes.Add(8); break;
                case 'f': bytes.Add(12); break;
                case 'n': bytes.Add(10); break;
                case 'r': bytes.Add(13); break;
                case 't': bytes.Add(9); break;
                case 'v': bytes.Add(11); break;
                case '\\': bytes.Add((byte)'\\'); break;
                case '"': bytes.Add((byte)'"'); break;
                case '\'': bytes.Add((byte)'\''); break;
                case 'x':
                    if (!Hex(quoted, i + 1, 2, out int b)) return null;
                    bytes.Add((byte)b); i += 2; break;
                case 'u':
                case 'U':
                    int width = e == 'u' ? 4 : 8;
                    if (!Hex(quoted, i + 1, width, out int rune) || rune > 0x10FFFF || rune is >= 0xD800 and <= 0xDFFF) return null;
                    int written = new Rune(rune).EncodeToUtf8(scratch);
                    for (int k = 0; k < written; k++) bytes.Add(scratch[k]);
                    i += width; break;
                case >= '0' and <= '7':
                    if (i + 2 >= quoted.Length - 1) return null;
                    int value = 0;
                    for (int k = 0; k < 3; k++)
                    {
                        char digit = quoted[i + k];
                        if (digit is < '0' or > '7') return null;
                        value = value * 8 + (digit - '0');
                    }
                    if (value > 255) return null;
                    bytes.Add((byte)value); i += 2; break;
                default: return null;
            }
        }
        try { return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes.ToArray()); }
        catch (ArgumentException) { return null; }
    }

    private static bool Hex(string text, int start, int length, out int value)
    {
        value = 0;
        if (start + length > text.Length - 1) return false;
        return int.TryParse(text.AsSpan(start, length), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value);
    }
}
