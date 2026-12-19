using System.Xml.Linq;

namespace PlainCommander.Core.ShellHost;

/// <summary>
/// One command a packaged app (Notepad's "Edit in Notepad", Terminal's "Open in Terminal") adds to Explorer's menu.
/// The app declares it in its manifest (<c>windows.fileExplorerContextMenus</c>): a COM class that implements
/// IExplorerCommand, and the item types it applies to.
/// </summary>
/// <param name="ClassId">The COM class of the command.</param>
/// <param name="Verb">The id the manifest gives the verb; passed to the command's IInitializeCommand.</param>
/// <param name="Package">The package's full name, which tells the apps apart.</param>
/// <param name="AppName">What the menu calls the app when it has more than one command.</param>
public readonly record struct PackagedMenuCommand(Guid ClassId, string Verb, string Package, string AppName);

/// <summary>
/// The commands of the installed apps, by the item types they are registered for ("*", ".txt", "Directory", "Drive",
/// "Directory\Background"). Pure data: finding the packages and creating the commands is the app's job.
/// </summary>
public sealed class PackagedMenuCatalog
{
    private const string Category = "windows.fileExplorerContextMenus";

    private readonly Dictionary<string, HashSet<PackagedMenuCommand>> _byType = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>True when the manifest text mentions the extension at all: the cheap test before parsing it.</summary>
    public static bool MayHaveCommands(string manifest) => manifest.Contains(Category, StringComparison.Ordinal);

    /// <summary>The registrations of one manifest: (item type, verb id, class id). Unreadable or odd entries are left out.</summary>
    public static IReadOnlyList<(string ItemType, string Verb, Guid ClassId)> ReadManifest(string manifest)
    {
        var result = new List<(string, string, Guid)>();
        XDocument document;
        try
        {
            document = XDocument.Parse(manifest);
        }
        catch (System.Xml.XmlException)
        {
            return result;
        }

        foreach (var extension in document.Descendants().Where(e => e.Name.LocalName == "Extension" && (string?)e.Attribute("Category") == Category))
        {
            foreach (var itemType in extension.Descendants().Where(e => e.Name.LocalName == "ItemType"))
            {
                var type = (string?)itemType.Attribute("Type");
                if (string.IsNullOrEmpty(type))
                {
                    continue;
                }

                foreach (var verb in itemType.Elements().Where(e => e.Name.LocalName == "Verb"))
                {
                    if (Guid.TryParse((string?)verb.Attribute("Clsid"), out var classId) && classId != Guid.Empty)
                    {
                        result.Add((type, (string?)verb.Attribute("Id") ?? string.Empty, classId));
                    }
                }
            }
        }

        return result;
    }

    /// <summary>Adds the commands one package registers.</summary>
    public void Add(string package, string appName, IEnumerable<(string ItemType, string Verb, Guid ClassId)> registrations)
    {
        foreach (var (itemType, verb, classId) in registrations)
        {
            if (!_byType.TryGetValue(itemType, out var set))
            {
                _byType[itemType] = set = [];
            }

            set.Add(new PackagedMenuCommand(classId, verb, package, appName));
        }
    }

    /// <summary>The kind of item a path is, in the words of the registrations: its extension, "Directory" or "Drive".</summary>
    public static string ItemType(string path, bool isFolder)
    {
        if (!isFolder)
        {
            return Path.GetExtension(path);
        }

        var root = Path.GetPathRoot(path);
        return root is { Length: 3 } && root[1] == ':' && string.Equals(path, root, StringComparison.OrdinalIgnoreCase) ? "Drive" : "Directory";
    }

    /// <summary>
    /// The commands that apply to every selected item (as Explorer does), grouped by app and ordered by the app's name.
    /// Each item type is the extension of a file, "Directory" or "Drive".
    /// </summary>
    public IReadOnlyList<IGrouping<string, PackagedMenuCommand>> Match(IEnumerable<string> itemTypes)
    {
        HashSet<PackagedMenuCommand>? common = null;
        foreach (var type in itemTypes.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var matches = new HashSet<PackagedMenuCommand>();
            var keys = type switch
            {
                "Directory" or "Drive" => new[] { type, "AllFileSystemObjects" },
                @"Directory\Background" => [type],
                "" => ["*", "AllFileSystemObjects"],
                _ => ["*", type, "AllFileSystemObjects"],
            };
            foreach (var key in keys)
            {
                if (_byType.TryGetValue(key, out var set))
                {
                    matches.UnionWith(set);
                }
            }

            if (common is null)
            {
                common = matches;
            }
            else
            {
                common.IntersectWith(matches);
            }
        }

        return (common ?? [])
            .GroupBy(c => c.Package)
            .OrderBy(g => g.First().AppName, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(g => g.Key, StringComparer.Ordinal)
            .ToList();
    }
}
