using System.Text.Json;

namespace DbxLight.Tests;

internal static class TestNotifications
{
    internal static void Record(string title, string message, System.Windows.Forms.ToolTipIcon icon) =>
        Console.WriteLine("Recorded notification: " + JsonSerializer.Serialize(new { title, message, icon }));
}

// A single pre-existing group per invocation. The forwarding test launches the installed-style
// tray executable, so it is intentionally outside this entry point.
internal static class SmallBaseline
{
    internal static void Run(TestRunner runner, string group)
    {
        DesktopProof.CheckNonInput();
        switch (group)
        {
            case "basics": UnitTests.Run(runner); break;
            case "unit3a": Unit3aTests.Run(runner); break;
            case "unit3b": Unit3bTests.Run(runner); break;
            case "unit3c": Unit3cTests.Run(runner); break;
            case "unit4": Unit4Tests.Run(runner); break;
            case "unit5": Unit5Tests.Run(runner); break;
            case "unit5c": Unit5cTests.Run(runner); break;
            case "unit5d": Unit5dTests.Run(runner); break;
            case "unit6a": Unit6aTests.Run(runner); break;
            case "unit6b": Unit6bTests.Run(runner); break;
            case "unit6c": Unit6cTests.Run(runner); break;
            case "unit6d": Unit6dTests.Run(runner); break;
            case "unit6e": Unit6eTests.Run(runner); break;
            case "unit6f": Unit6fTests.Run(runner); break;
            case "unit6g": Unit6gTests.Run(runner); break;
            case "unit6h": Unit6hTests.Run(runner); break;
            case "unit6l": Unit6iTests.RunUnit6l(runner); break;
            case "unit6m": Unit6iTests.RunUnit6m(runner); break;
            case "unit6n": Unit6nTests.Run(runner); break;
            case "unit6o": Unit6oTests.Run(runner); break;
            case "unit6q": Unit6qTests.Run(runner); break;
            case "unit6s": Unit6sTests.Run(runner); break;
            case "unit6s7r": Unit6s7rTests.Run(runner); break;
            case "unit6s7rb": Unit6s7rTests.RunReview2(runner); break;
            case "unit6s7rc": Unit6s7rTests.RunReview3(runner); break;
            case "unit7": Unit7Tests.Run(runner); break;
            case "unit8-core":
                foreach (string part in new[] { "T1", "T2", "T3", "T4", "T5", "T6", "T7" }) Unit8Tests.Run(runner, part);
                break;
            case "unit10b-display": Unit10bDownloadTests.Run(runner); break;
            default: throw new ArgumentException("Unknown baseline test group: " + group);
        }
    }
}
