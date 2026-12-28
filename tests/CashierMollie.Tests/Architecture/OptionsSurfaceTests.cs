using System.Reflection;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using CashierMollie;
using CashierMollie.Models;

namespace CashierMollie.Tests.Architecture;

/// <summary>
/// A settable option THIS LIBRARY never reads may still be a silent no-op: the value is accepted, the
/// documentation describes an effect, and nothing happens. This class has now bitten five times —
/// SwapOptions.Prorate (made to throw in eb8cd7f), never-dispatched events, unread
/// settings, and CouponCode/Metadata — so it is worth a detector rather than another round of
/// noticing.
///
/// CouponCode and Metadata were on the unread list for exactly one commit: this test is what forced
/// their XML summaries to be rewritten when they were wired up, which is the direction it was built
/// to work in. It failed the moment the engines started reading them, and the fix was to correct the
/// documentation rather than the test.
///
/// THE DETECTOR ITSELF LET TWO THROUGH, and the reason is worth more than the finding: it counted
/// every MENTION outside a comment as a read. CouponCode and Metadata each have exactly one mention
/// in production code, and it is the builder WRITING the value on its way to an engine that ignores
/// it — so a write certified the option as read, for months, in the very test built to catch silent
/// no-ops. A read goes through an instance, so the pattern now requires the dot and rejects a
/// following single '=' (== stays a read). <see cref="ReadDetector_IgnoresWritesAndDeclarations"/>
/// pins that, because the fix is worthless if someone later "simplifies" the pattern back.
///
/// Unlike <see cref="EventSurfaceTests"/>, this scan MUST ignore comments. A comment mentioning an
/// option would credit it with a read site and grant a silent all-clear, which is the dangerous
/// direction; over there a comment mention produces a loud false alarm instead. The stripper
/// therefore has its own test below, against constructed input. This is not hypothetical: the
/// sentences added to ISubscriptionBuilder to say that CouponCode and Metadata are unread MENTION
/// both names with a dot, and without the stripper they would have credited both as read — the
/// documentation of the gap would have hidden the gap.
///
/// Scanning is by NAME, so an option name shared by two option types is credited to both. Prorate
/// is exactly that case (SwapOptions reads it to throw, SubscriptionOptions does not read it at
/// all) — acceptable, because both entrances now fail loudly either way.
///
/// The repository-reading helpers moved to <see cref="RepositoryDocs"/> on 2026-11-07, when the
/// backlog reader made a third copy of them -- which is the condition the old note here named.
/// </summary>
public class OptionsSurfaceTests
{
    private static readonly Type[] OptionTypes =
        [typeof(CashierMollieOptions), typeof(SwapOptions), typeof(SubscriptionOptions), typeof(DunningOptions)];

    [Fact]
    public void CommentStripper_DropsCommentsAndKeepsCode()
    {
        // The guard that makes every zero below mean something. Without it, a comment counts as a
        // read site and an unread option passes silently.
        string stripped = StripComments(
            "var a = _options.Locale;   // _options.OrderNumberFormat\n"
            + "/* _options.Currency */\n"
            + "/// <summary>_options.ApiKey</summary>\n");

        Assert.Contains("Locale", stripped, StringComparison.Ordinal);
        Assert.DoesNotContain("OrderNumberFormat", stripped, StringComparison.Ordinal);
        Assert.DoesNotContain("Currency", stripped, StringComparison.Ordinal);
        Assert.DoesNotContain("ApiKey", stripped, StringComparison.Ordinal);
    }

    [Fact]
    public void ReadDetector_IgnoresWritesAndDeclarations()
    {
        // Constructed input, not the repository: a fixture built from today's sources would be the
        // fixture of today. Each line below is a shape that actually occurs in src/.
        Assert.Empty(Matches("CouponCode", "            CouponCode = _coupon,"));          // initializer write
        Assert.Empty(Matches("CouponCode", "public record CouponApplied<TKey>(string CouponCode, int X);"));
        Assert.Empty(Matches("Quantity", "        subscription.Quantity = quantity;"));     // member write
        Assert.Empty(Matches("WebhookUrl", "    public string WebhookUrl { get; set; } = string.Empty;"));

        // Known-positives: the shapes that ARE reads must still be found, or the fix would have
        // traded a silent all-clear for a silent alarm.
        Assert.NotEmpty(Matches("TrialDays", "        if (options.TrialDays > 0)"));
        Assert.NotEmpty(Matches("Prorate", "        if (options?.Prorate == true)"));       // == is a read
        Assert.NotEmpty(Matches("Quantity", "        int current = (int)(sub.Quantity ?? 1);"));
        Assert.NotEmpty(Matches("BillingEngine", "        if (opts.BillingEngine == BillingEngineType.Managed)"));

        static List<string> Matches(string name, string line) =>
            FilesReading(name, new Dictionary<string, string> { ["f.cs"] = line });
    }

    [Fact]
    public void EverySettableOption_IsReadSomewhere()
    {
        Dictionary<string, string> sources = ReadProductionSources();

        // Known-positive: a setting whose read site is MEASURED, not assumed. The first attempt
        // here used a setting whose only other mention was a comment, and failed.
        Assert.NotEmpty(FilesReading("ProcessingInterval", sources));

        // Known-negative: an invented name must not be found.
        Assert.Empty(FilesReading("QqzzzNichtVorhanden1017", sources));

        List<string> settable = SettableOptionNames();
        Assert.NotEmpty(settable);

        foreach (string name in settable)
        {
            Assert.True(
                FilesReading(name, sources).Count > 0,
                $"Option '{name}' is settable but no code reads it. Wire it up or remove it.");
        }
    }

    [Fact]
    public void EverySettableOption_HasAtMostOneReadmeRow()
    {
        // Scoped to the options table: Currency is also a column in the schema tables.
        List<string> table = OptionsTableRows(RepositoryDocs.Read("README.md"));
        Assert.Contains(table, l => l.Contains("| `Currency` |", StringComparison.Ordinal));
        Assert.DoesNotContain(table, l => l.Contains("| `MolliePaymentStatus` |", StringComparison.Ordinal));

        List<string> settable = SettableOptionNames();
        foreach (string row in table)
        {
            string key = row.Split('`')[1];
            Assert.True(settable.Any(n => key == n || key.EndsWith(":" + n, StringComparison.Ordinal)),
                $"README documents option '{key}', which does not exist.");
            Assert.Single(ReadmeRowsFor(key, table));
        }
    }

    private static List<string> ReadmeRowsFor(string key, List<string> optionsTable) =>
        optionsTable.Where(l => l.Contains($"| `{key}` |", StringComparison.Ordinal)).ToList();

    /// <summary>
    /// The contiguous block of rows under the options table's header. Anchored on the header text
    /// rather than a line number, so the table can move.
    /// </summary>
    private static List<string> OptionsTableRows(string readme)
    {
        string[] lines = readme.Split('\n');
        int header = Array.FindIndex(
            lines, l => l.StartsWith("| Key | Type | Default | Description |", StringComparison.Ordinal));
        Assert.True(header >= 0, "Options table header not found in README.md");

        List<string> rows = [];
        for (int i = header + 2; i < lines.Length && lines[i].StartsWith('|'); i++)
        {
            rows.Add(lines[i]);
        }

        Assert.NotEmpty(rows);
        return rows;
    }

    private static List<string> SettableOptionNames() =>
        OptionTypes
            .SelectMany(t => t.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            .Where(p => p.CanWrite)
            .Select(p => p.Name)
            .Distinct()
            .ToList();

    /// <summary>
    /// Files that READ the option — not files that mention it. Three kinds of mention are not
    /// reads: a comment (stripped), an assignment, and a declaration. Requiring the instance dot
    /// excludes declarations and object-initializer writes in one stroke; the lookahead excludes
    /// member-access writes (<c>x.Foo = 1</c>) while keeping comparisons (<c>x.Foo == 1</c>) and
    /// compound assignments, which do read.
    ///
    /// The old filename filter for "Options.cs" is gone: it existed to skip the declaration, which
    /// no longer matches anyway, and it blinded the scan to a genuine read inside the declaring
    /// file. One fewer special case, and nothing depends on it — every live option has a dotted
    /// read elsewhere, measured.
    /// </summary>
    private static List<string> FilesReading(string name, Dictionary<string, string> sources)
    {
        Regex pattern = ReadPattern(name);
        return sources
            .Where(kv => pattern.IsMatch(StripComments(kv.Value)))
            .Select(kv => kv.Key)
            .ToList();
    }

    private static Regex ReadPattern(string name) =>
        new($@"\.{Regex.Escape(name)}\b(?!\s*=[^=])", RegexOptions.CultureInvariant);

    private static string StripComments(string source)
    {
        string withoutBlocks = Regex.Replace(source, @"/\*.*?\*/", " ", RegexOptions.Singleline);
        return Regex.Replace(withoutBlocks, @"//.*?$", " ", RegexOptions.Multiline);
    }

    private static Dictionary<string, string> ReadProductionSources()
    {
        DirectoryInfo root = RepositoryDocs.Root();
        Dictionary<string, string> sources = Directory
            .EnumerateFiles(Path.Combine(root.FullName, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}",
                            StringComparison.Ordinal)
                        && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}",
                            StringComparison.Ordinal))
            .ToDictionary(f => Path.GetRelativePath(root.FullName, f), File.ReadAllText);

        Assert.NotEmpty(sources);
        return sources;
    }

}
