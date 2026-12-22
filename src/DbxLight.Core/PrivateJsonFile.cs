using System.Security.AccessControl;
using System.Text;
using System.Text.Json;

namespace DbxLight.Core;

internal static class PrivateJsonFile
{
    internal static T? Read<T>(string path) where T : class
    {
        try { _ = File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        using var directory = PrivateStateFiles.LockParent(path);
        PrivateStateFiles.ValidateExisting(path);
        return JsonFiles.Read<T>(path);
    }

    internal static void Write<T>(string path, T value)
    {
        PrivateStateFiles.EnsureParent(path);
        using var directory = PrivateStateFiles.LockParent(path);
        PrivateStateFiles.ValidateExisting(path);
        string pending = path + ".pending-" + Guid.NewGuid().ToString("N");
        bool created = false;
        try
        {
            using (FileStream stream = new FileInfo(pending).Create(FileMode.CreateNew, FileSystemRights.Write,
                FileShare.Read, 4096, FileOptions.WriteThrough, PrivateStateFiles.FileSecurity()))
            {
                created = true;
                byte[] bytes = new UTF8Encoding(false).GetBytes(JsonSerializer.Serialize(value, JsonFiles.Options) + "\n");
                stream.Write(bytes); stream.Flush(true);
            }
            ReplaceWithRetry(pending, path);
            created = false;
        }
        finally { if (created) File.Delete(pending); }
    }

    // Antivirus scanners and other readers briefly open a freshly written file without
    // FILE_SHARE_DELETE, so the replace can fail with ERROR_ACCESS_DENIED or a sharing
    // violation for a few milliseconds. Retry for about five seconds before giving up.
    internal const int ReplaceAttempts = 60;
    internal static void ReplaceWithRetry(string pending, string path)
    {
        for (int attempt = 1; ; attempt++)
        {
            try { File.Move(pending, path, overwrite: true); return; }
            catch (Exception e) when (attempt < ReplaceAttempts && IsTransientReplaceFailure(e))
            { Thread.Sleep(Math.Min(100, 10 * attempt)); }
        }
    }
    internal static bool IsTransientReplaceFailure(Exception e) => e switch
    {
        UnauthorizedAccessException => true,
        IOException io => (io.HResult & 0xFFFF) is 32 or 33, // ERROR_SHARING_VIOLATION / ERROR_LOCK_VIOLATION
        _ => false,
    };
}
