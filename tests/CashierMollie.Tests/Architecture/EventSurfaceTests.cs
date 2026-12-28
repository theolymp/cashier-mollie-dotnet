using System.Reflection;
using System.Text.RegularExpressions;
using CashierMollie.Events;

namespace CashierMollie.Tests.Architecture;

/// <summary>
/// Every declared event is raised by production code. There is no list of exceptions: an event a
/// consumer can write a handler for, and that never fires, is not allowed to exist.
/// <para>
/// This reads the repository, so a broken path would turn every zero into a pass. The
/// known-positive and known-negative run in the same test.
/// </para>
/// </summary>
public class EventSurfaceTests
{
    private static readonly Assembly LibraryAssembly = typeof(OrderPaymentPaid<>).Assembly;

    [Fact]
    public void EveryDeclaredEvent_IsRaisedByProductionCode()
    {
        Dictionary<string, string> sources = ReadProductionSources();
        List<string> declared = DeclaredEventNames();

        Assert.NotEmpty(declared);
        Assert.NotEmpty(FilesMentioning("SubscriptionCreated", sources));
        Assert.Empty(FilesMentioning("QqzzzNichtVorhanden1017", sources));

        List<string> silent = declared.Where(name => FilesMentioning(name, sources).Count == 0).ToList();
        Assert.True(silent.Count == 0, $"Declared but raised nowhere: {string.Join(", ", silent)}. Raise it or remove it.");
    }

    [Fact]
    public void EveryDeclaredEvent_HasOneReadmeRow()
    {
        string readme = RepositoryDocs.Read("README.md");
        List<string> declared = DeclaredEventNames();

        Assert.NotEmpty(declared);
        Assert.Empty(TableRowsFor("QqzzzNichtVorhanden1017", readme));
        foreach (string name in declared)
        {
            Assert.True(TableRowsFor(name, readme).Count == 1, $"{name} needs exactly one README table row.");
        }
    }

    [Fact]
    public void ReadmeEventCount_MatchesTheDeclaredSet()
    {
        // "23 domain events" is a count of a set the code owns, in the document that ships inside
        // the package. It is right today -- measured, not assumed -- and it is right for the same
        // reason the backlog's counts were right once.
        List<string> declared = DeclaredEventNames();
        Assert.NotEmpty(declared);

        foreach (int claimed in RepositoryDocs.ClaimedCounts("domain events"))
        {
            Assert.Equal(declared.Count, claimed);
        }
    }

    private static List<string> DeclaredEventNames() =>
        LibraryAssembly.GetExportedTypes()
            .Where(t => t.Namespace == "CashierMollie.Events")
            .Select(t => t.Name.Split('`')[0])
            .Distinct()
            .ToList();

    private static List<string> TableRowsFor(string eventName, string readme) =>
        readme.Split('\n')
            .Where(l => l.StartsWith('|') && l.Contains($"`{eventName}<TKey>`", StringComparison.Ordinal))
            .ToList();

    private static List<string> FilesMentioning(string name, Dictionary<string, string> sources)
    {
        // Word boundaries matter: "OrderPaymentFailed" is a prefix of
        // "OrderPaymentFailedDueToInvalidMandate", so a substring match would report the planned
        // long name's occurrences as dispatch sites for the live short one.
        Regex pattern = new($@"\b{Regex.Escape(name)}\b", RegexOptions.CultureInvariant);
        return sources.Where(kv => pattern.IsMatch(kv.Value)).Select(kv => kv.Key).ToList();
    }

    private static Dictionary<string, string> ReadProductionSources()
    {
        DirectoryInfo root = RepositoryDocs.Root();
        string declarationFile = Path.Combine(
            root.FullName, "src", "CashierMollie", "Events", "CashierEvents.cs");

        Dictionary<string, string> sources = Directory
            .EnumerateFiles(Path.Combine(root.FullName, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}",
                            StringComparison.Ordinal)
                        && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}",
                            StringComparison.Ordinal)
                        && !string.Equals(f, declarationFile, StringComparison.Ordinal))
            .ToDictionary(
                f => Path.GetRelativePath(root.FullName, f),
                f => File.ReadAllText(f));

        // Guard: production sources were found. An empty set would make every lookup return zero.
        Assert.NotEmpty(sources);
        return sources;
    }
}
