using System.IO;

namespace FastExplorer.App;

/// <summary>
/// The verbs Explorer passes to FastExplorer.exe (registered by
/// <c>installer/install.ps1</c> and the MSI):
/// <code>
/// FastExplorer.exe                                  open the window
/// FastExplorer.exe "C:\folder"                      open the window there
/// FastExplorer.exe --copy-to C:\dest C:\a.txt       copy (headless)
/// FastExplorer.exe --move-to C:\dest C:\a.txt       move (headless)
/// FastExplorer.exe --copy-here C:\dest              paste into the window
/// FastExplorer.exe --move-here C:\dest
/// </code>
/// Explorer launches one process per selected item, so a five-file copy arrives
/// as five <c>--copy-to</c> launches; the running window collects them.
/// </summary>
public static class ShellVerbs
{
    public const string CopyTo = "--copy-to";
    public const string MoveTo = "--move-to";
    public const string CopyHere = "--copy-here";
    public const string MoveHere = "--move-here";

    public static readonly string[] All = [CopyTo, MoveTo, CopyHere, MoveHere];

    /// <summary>A parsed verb: what to do, where, and with which items.</summary>
    public readonly record struct Invocation(string Verb, string Operation, string Destination, string[] Sources);

    /// <summary>True for a verb that works without opening a window.</summary>
    public static bool IsHeadless(IReadOnlyList<string> args) => IsHeadlessVerb(args.Count > 0 ? args[0] : null);

    public static bool IsHeadlessVerb(string? verb) =>
        string.Equals(verb, CopyTo, StringComparison.OrdinalIgnoreCase)
        || string.Equals(verb, MoveTo, StringComparison.OrdinalIgnoreCase);

    /// <summary>"copy" or "move"; null when <paramref name="verb"/> is not a shell verb.</summary>
    public static string? Operation(string? verb) => verb?.ToLowerInvariant() switch
    {
        CopyTo or CopyHere => "copy",
        MoveTo or MoveHere => "move",
        _ => null,
    };

    /// <summary>
    /// Parses <c>[$verb, $destination, $sources...]</c>. Explorer passes <c>%V</c>
    /// and <c>%1</c> without quotes, so bare paths are the normal case; quoted
    /// ones are accepted because hand-run test commands use them.
    /// </summary>
    public static bool TryParse(IReadOnlyList<string> args, out Invocation invocation)
    {
        invocation = default;
        if (args.Count < 3)
        {
            return false;
        }

        var verb = args[0].Trim('"').ToLowerInvariant();
        if (Operation(verb) is not { } operation || !All.Contains(verb, StringComparer.OrdinalIgnoreCase))
        {
            return false;
        }

        var destination = args[1].Trim('"');
        var sources = args.Skip(2).Select(a => a.Trim('"')).Where(a => a.Length > 0).ToArray();
        if (destination.Length == 0 || sources.Length == 0)
        {
            return false;
        }

        invocation = new Invocation(verb, operation, destination, sources);
        return true;
    }

    /// <summary>What the progress line says while the verb runs.</summary>
    public static string Describe(string operation, string destination) =>
        $"{(operation == "move" ? "Moving" : "Copying")} to {Path.TrimEndingDirectorySeparator(destination)}";
}
