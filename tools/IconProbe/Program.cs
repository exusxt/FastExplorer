// Prints which Fluent icon names exist in the WPF-UI SymbolRegular enumeration.
// Usage: dotnet run --project tools/IconProbe -- Folder Open Copy ...
//        dotnet run --project tools/IconProbe -- --all Folder

using Wpf.Ui.Controls;

var candidates = args.Where(a => !a.Contains('*')).ToArray();
var filters = args.Where(a => a.Contains('*')).Select(a => a.Trim('*')).ToArray();

if (candidates.Length == 0)
{
    var all = Enum.GetNames<SymbolRegular>();
    foreach (var name in all.Where(n => filters.Length == 0 || filters.Any(f => n.Contains(f, StringComparison.OrdinalIgnoreCase))))
    {
        Console.WriteLine(name);
    }

    return filters.Length == 0 ? 1 : 0;
}

foreach (var name in candidates)
{
    Console.WriteLine($"{(Enum.IsDefined(typeof(SymbolRegular), name) ? "yes" : "no ")} {name}");
}

return 0;
