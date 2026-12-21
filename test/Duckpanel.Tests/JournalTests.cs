using System.Diagnostics;

namespace Duckpanel.Tests;

public sealed class JournalTests : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory();
    private readonly List<string> warnings = new();
    private readonly Storage storage;
    private readonly string path;
    private string Journal => path + ".journal";

    public JournalTests()
    {
        storage = new Storage("journal", directory.FullName, warnings.Add);
        storage.Save(new DeliveryState());
        path = directory.GetFiles("*.json").Single().FullName;
    }

    public void Dispose() => directory.Delete(true);

    private static JsonValue Item(int seq) => Wire.Event($"event{seq}", seq, "id", new { });
    private static string Line(int seq) => Json.Write(new { seq, @event = Item(seq) }) + "\n";

    [Fact]
    public async Task HardKillAfterTrackRestoresOnce()
    {
        using var child = Process.Start(new ProcessStartInfo("dotnet")
        {
            ArgumentList = { Path.Combine(AppContext.BaseDirectory, "JournalChild.dll"), directory.FullName },
            RedirectStandardOutput = true
        })!;
        try
        {
            Assert.Equal("tracked", await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15)));
        }
        finally
        {
            if (!child.HasExited) child.Kill();
            await child.WaitForExitAsync();
        }
        Directory.Delete(path + ".tmp");
        Assert.DoesNotContain("survivor", File.ReadAllText(path));
        Assert.Contains("survivor", File.ReadAllText(Journal));
        await Restart();
        Assert.Contains("survivor", Assert.Single(storage.Load().Outbox).Body);
        Assert.Equal(1, storage.Load().Outbox.Single().Count);
        Assert.Empty(File.ReadAllText(Journal));
    }

    private async Task Restart()
    {
        await using var client = new DuckpanelClient("journal", new DuckpanelOptions
        {
            Endpoint = "http://127.0.0.1:0",
            StorageDirectory = directory.FullName,
            FlushAt = 500,
            MaxQueuedEvents = 100
        });
    }

    [Fact]
    public void TornTailIsSilent()
    {
        File.WriteAllText(Journal, Line(1) + "{\"seq\":2");
        Assert.Equal(Item(1).GetRawText(), Assert.Single(storage.Load().Pending).GetRawText());
        Assert.Empty(warnings);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(8192)]
    public void AppendAfterTornTailSurvivesFailedSnapshot(int padding)
    {
        File.WriteAllText(Journal, Line(1) + "{\"seq\":2" + new string(' ', padding));
        var state = storage.Load();
        Directory.CreateDirectory(path + ".tmp");
        storage.Save(state);
        Assert.Single(warnings);
        storage.Append(state, Item(2));

        var restored = new Storage("journal", directory.FullName, warnings.Add).Load();
        Assert.Equal(new[] { Item(1).GetRawText(), Item(2).GetRawText() },
            restored.Pending.Select(e => e.GetRawText()));
    }

    [Fact]
    public void SnapshotBeforeTruncationSkipsCoveredLines()
    {
        var state = new DeliveryState { journal_seq = 2 };
        state.Pending.Enqueue(Item(2));
        File.WriteAllText(path, Json.Write(state));
        File.WriteAllText(Journal, Line(1) + Line(2) + Line(3));
        Assert.Equal(new[] { Item(2).GetRawText(), Item(3).GetRawText() },
            storage.Load().Pending.Select(e => e.GetRawText()));
    }

    [Fact]
    public void BadEntriesWarnOnceAndReplayContinues()
    {
        File.WriteAllText(Journal, "{}\n{\"seq\":1,\"event\":{}}\n" + Line(2));
        Assert.Single(storage.Load().Pending);
        Assert.Equal("duckpanel: unreadable journal entry", Assert.Single(warnings));
    }

    [Fact]
    public async Task ReplayTrimsOldest()
    {
        File.WriteAllText(Journal, string.Concat(Enumerable.Range(1, 101).Select(Line)));
        await Restart();
        var batch = Assert.Single(storage.Load().Outbox);
        Assert.Equal(100, batch.Count);
        Assert.DoesNotContain("\"event1\"", batch.Body);
        Assert.Contains("\"dropped\":1", batch.Body);
    }

    [Fact]
    public void UnreadableJournalPreservesSnapshot()
    {
        var id = storage.Load().DistinctId;
        using var locked = File.Create(Journal);
        Assert.Equal(id, storage.Load().DistinctId);
        Assert.Single(warnings);
    }

    [Fact]
    public void FailedJournalWarnsOnceAcrossSaves()
    {
        Directory.CreateDirectory(Journal);
        var state = storage.Load();
        for (int i = 1; i <= 2; i++)
        {
            storage.Append(state, Item(i));
            storage.Save(state);
        }
        Assert.Equal("duckpanel: cannot save state, keeping events in memory", Assert.Single(warnings));
    }

    [Fact]
    public void LegacySnapshotLoads()
    {
        File.WriteAllText(path, """
            {"DistinctId":"old","AnonymousId":"anon","OptedOut":false,"Super":{},"Dropped":3,"Pending":[],"Outbox":[]}
            """);
        var state = storage.Load();
        Assert.Equal("old", state.DistinctId);
        Assert.Equal(3, state.Dropped);
        Assert.Empty(warnings);
    }
}
