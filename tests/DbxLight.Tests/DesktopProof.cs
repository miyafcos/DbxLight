using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using DbxLight.Tray;

namespace DbxLight.Tests;

internal static class DesktopProof
{
    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")]
    private static extern nint GetThreadDesktop(uint id);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll")]
    private static extern bool CloseDesktop(nint desktop);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetUserObjectInformation(nint handle, int index, StringBuilder name, int bytes, out int needed);

    internal static void CheckNonInput()
    {
        static string Name(nint handle)
        {
            var text = new StringBuilder(256);
            TestRunner.Assert(handle != 0 && GetUserObjectInformation(handle, 2, text, text.Capacity * 2, out _),
                "Cannot identify the test desktop.");
            return text.ToString();
        }
        string actual = Name(GetThreadDesktop(GetCurrentThreadId()));
        TestRunner.Assert(actual.StartsWith("DbxSmallTest-", StringComparison.Ordinal), "Expected a private test desktop.");
        nint input = OpenInputDesktop(0, false, 1);
        try { TestRunner.Assert(actual != Name(input), "The test desktop is the input desktop."); }
        finally { if (input != 0) CloseDesktop(input); }
    }

    internal static void CheckOutlet() => FormTests.Sta(() =>
    {
        CheckNonInput();
        string root = Path.Combine(TestPaths.WorkRoot, "copy-outlet-" + Guid.NewGuid().ToString("N"));
        var options = new AppOptions(Path.Combine(root, "config.json"), Path.Combine(root, "state.json"));
        using var instance = new SingleInstance(options.StatePath);
        var records = new List<(string Title, string Message, ToolTipIcon Icon)>();
        using var resident = new ResidentContext(options, instance, displayNotice: (title, message, icon) => records.Add((title, message, icon)));
        TestRunner.Assert(!FormTests.Field<NotifyIcon>(resident, "tray").Visible);
        TestRunner.Assert(resident.Notify("Record this", "body", ToolTipIcon.Warning, "private-test"));
        TestRunner.Equal(("Record this", "body", ToolTipIcon.Warning), records.Single());
    });
}
