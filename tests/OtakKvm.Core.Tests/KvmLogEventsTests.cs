using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using OtakKvm.Core.Diagnostics;

namespace OtakKvm.Core.Tests;

/// <summary>
/// Guards the EventId catalogue: ids are stable, unique and in their range,
/// every id appears in docs/LOGGING.md and nothing in the catalogue is dead.
/// </summary>
public partial class KvmLogEventsTests
{
    private static readonly (int From, int To, string Area)[] Ranges =
    [
        (1000, 1999, "session / transport"),
        (2000, 2999, "routing"),
        (3000, 3999, "switching / ownership / edge"),
        (4000, 4999, "matrix"),
        (5000, 5999, "IPC"),
        (6000, 6999, "clipboard"),
        (9000, 9999, "health"),
    ];

    private static IReadOnlyList<(string Field, EventId Id)> Catalogue() =>
    [
        .. typeof(KvmLogEvents)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.FieldType == typeof(EventId))
            .Select(f => (f.Name, (EventId)f.GetValue(null)!)),
    ];

    [Fact]
    public void Catalogue_IsNotEmpty()
    {
        Catalogue().Count.ShouldBeGreaterThan(20);
    }

    [Fact]
    public void Ids_AreUnique()
    {
        var duplicates = Catalogue()
            .GroupBy(e => e.Id.Id)
            .Where(g => g.Count() > 1)
            .Select(g => $"{g.Key}: {string.Join(", ", g.Select(e => e.Field))}")
            .ToArray();

        duplicates.ShouldBeEmpty();
    }

    [Fact]
    public void Names_MatchTheFieldNames()
    {
        var mismatches = Catalogue()
            .Where(e => e.Id.Name != e.Field)
            .Select(e => $"{e.Field} has Name '{e.Id.Name}'")
            .ToArray();

        mismatches.ShouldBeEmpty();
    }

    [Fact]
    public void Ids_AreInsideOneOfTheDocumentedRanges()
    {
        var outside = Catalogue()
            .Where(e => !Ranges.Any(r => e.Id.Id >= r.From && e.Id.Id <= r.To))
            .Select(e => $"{e.Field} = {e.Id.Id}")
            .ToArray();

        outside.ShouldBeEmpty();
    }

    [Fact]
    public void EveryId_IsDocumentedInLoggingMd()
    {
        var doc = File.ReadAllText(Path.Combine(RepositoryRoot(), "docs", "LOGGING.md"));
        var missing = Catalogue()
            .Where(e => !Regex.IsMatch(
                doc, $@"^\|\s*{e.Id.Id}\s*\|\s*{Regex.Escape(e.Field)}\s*\|", RegexOptions.Multiline))
            .Select(e => $"{e.Id.Id} {e.Field}")
            .ToArray();

        missing.ShouldBeEmpty();
    }

    [Fact]
    public void LoggingMd_ListsNoIdThatTheCatalogueLacks()
    {
        var doc = File.ReadAllText(Path.Combine(RepositoryRoot(), "docs", "LOGGING.md"));
        var known = Catalogue().Select(e => (e.Id.Id, e.Field)).ToHashSet();
        var stale = DocRow().Matches(doc)
            .Select(m => (Id: int.Parse(m.Groups["id"].Value), Name: m.Groups["name"].Value))
            .Where(row => !known.Contains(row))
            .Select(row => $"{row.Id} {row.Name}")
            .ToArray();

        stale.ShouldBeEmpty();
    }

    [Fact]
    public void EveryId_IsUsedByProductionCode()
    {
        var sources = Directory
            .EnumerateFiles(Path.Combine(RepositoryRoot(), "src"), "*.cs", SearchOption.AllDirectories)
            .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                && !p.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")
                && Path.GetFileName(p) != "KvmLogEvents.cs")
            .Select(File.ReadAllText)
            .ToArray();

        var unused = Catalogue()
            .Where(e => !sources.Any(s => s.Contains($"KvmLogEvents.{e.Field}", StringComparison.Ordinal)))
            .Select(e => $"{e.Id.Id} {e.Field}")
            .ToArray();

        unused.ShouldBeEmpty();
    }

    [GeneratedRegex(@"^\|\s*(?<id>\d{4})\s*\|\s*(?<name>[A-Za-z0-9_]+)\s*\|", RegexOptions.Multiline)]
    private static partial Regex DocRow();

    private static string RepositoryRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "otak-kvm.sln")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException(
            $"otak-kvm.sln not found above {AppContext.BaseDirectory}; run the tests from a repository checkout.");
    }
}
