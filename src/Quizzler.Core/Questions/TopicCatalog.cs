namespace Quizzler.Core.Questions;

/// <summary>A broad grouping of topics, e.g. "Computer science" over the dsa/* topics.</summary>
/// <param name="Areas">The content folders (the part of a topic before the slash) that belong to it.</param>
public sealed record TopicCategory(string Key, string Name, IReadOnlyList<string> Areas);

/// <summary>
/// How topics are grouped and named for choosing what to study: category (broad) → topic (one content file,
/// e.g. "design/microservices"). Questions only carry their topic; the category comes from the topic's area.
/// When adding a content folder, add its area to a category here; when adding a topic file, give it a name.
/// ContentBankTests fails if either is missing.
/// </summary>
public static class TopicCatalog
{
    public const string OtherKey = "other";

    public static IReadOnlyList<TopicCategory> Categories { get; } =
    [
        new("cs", "Computer science", ["dsa"]),
        new("dotnet", "C# & .NET", ["csharp", "dotnet"]),
        new("design", "Architecture & design", ["design"]),
        new("data", "Databases", ["sql"]),
        new("web", "Web & tools", ["web", "git"]),
    ];

    private static readonly Dictionary<string, string> Names = new(StringComparer.OrdinalIgnoreCase)
    {
        ["csharp/async"] = "Async & await",
        ["csharp/collections"] = "Collections",
        ["csharp/delegates"] = "Delegates & events",
        ["csharp/exceptions"] = "Exceptions",
        ["csharp/exercises"] = "C# coding exercises",
        ["csharp/generics"] = "Generics",
        ["csharp/linq"] = "LINQ",
        ["csharp/oop"] = "Object-oriented C#",
        ["csharp/strings"] = "Strings",
        ["csharp/threading"] = "Threading",
        ["csharp/types"] = "Types & memory",
        ["dotnet/efcore"] = "EF Core",
        ["dotnet/modern"] = ".NET 8 & 9",
        ["dotnet/runtime"] = "Runtime & GC",
        ["design/architecture"] = "Architecture",
        ["design/microservices"] = "Microservices",
        ["design/patterns"] = "Design patterns",
        ["design/solid"] = "SOLID",
        ["design/system-design"] = "System design",
        ["dsa/algorithms"] = "Algorithms",
        ["dsa/complexity"] = "Complexity & Big-O",
        ["dsa/exercises"] = "Algorithm exercises",
        ["sql/exercises"] = "SQL exercises",
        ["sql/performance"] = "Indexes & performance",
        ["sql/queries"] = "Queries",
        ["web/aspnetcore"] = "ASP.NET Core",
        ["git/basics"] = "Git",
    };

    public static string AreaOf(string topic)
    {
        var slash = topic.IndexOf('/');
        return slash < 0 ? topic : topic[..slash];
    }

    /// <summary>The category key for a topic; <see cref="OtherKey"/> when its area isn't listed.</summary>
    public static string CategoryOf(string topic)
    {
        var area = AreaOf(topic);
        return Categories.FirstOrDefault(c => c.Areas.Contains(area, StringComparer.OrdinalIgnoreCase))?.Key ?? OtherKey;
    }

    public static string CategoryName(string key) =>
        Categories.FirstOrDefault(c => c.Key == key)?.Name ?? "Other";

    /// <summary>A readable name: the catalog's, else the file name tidied up ("system-design" → "System design").</summary>
    public static string Name(string topic)
    {
        if (Names.TryGetValue(topic, out var name)) return name;
        var file = topic[(topic.IndexOf('/') + 1)..].Replace('-', ' ');
        return file.Length == 0 ? topic : char.ToUpperInvariant(file[0]) + file[1..];
    }

    public static bool HasName(string topic) => Names.ContainsKey(topic);

    private static int AreaRank(TopicCategory category, string topic)
    {
        var i = category.Areas.ToList().FindIndex(a => a.Equals(AreaOf(topic), StringComparison.OrdinalIgnoreCase));
        return i < 0 ? int.MaxValue : i;
    }

    /// <summary>The categories in display order, each with its topics (by area as listed, then by name), for the topics that exist.</summary>
    public static IReadOnlyList<(TopicCategory Category, IReadOnlyList<string> Topics)> Group(IEnumerable<string> topics)
    {
        var distinct = topics.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var categories = Categories.Append(new TopicCategory(OtherKey, "Other", []));
        return categories
            .Select(c => (c, (IReadOnlyList<string>)distinct.Where(t => CategoryOf(t) == c.Key)
                .OrderBy(t => AreaRank(c, t)).ThenBy(Name, StringComparer.CurrentCultureIgnoreCase).ToList()))
            .Where(g => g.Item2.Count > 0)
            .ToList();
    }
}
