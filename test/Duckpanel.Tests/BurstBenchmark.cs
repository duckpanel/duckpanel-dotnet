#if BURST_BENCHMARK
using System.Diagnostics;
using Xunit.Abstractions;

namespace Duckpanel.Tests;

// dotnet test test/Duckpanel.Tests -c Release -p:DefineConstants=BURST_BENCHMARK --filter FullyQualifiedName~BurstBenchmark --logger "console;verbosity=detailed"
public sealed class BurstBenchmark(ITestOutputHelper output)
{
    [Fact]
    public async Task SaveBurst()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            await using var client = new DuckpanelClient("burst", new DuckpanelOptions
            {
                Endpoint = "http://127.0.0.1:0",
                StorageDirectory = directory.FullName,
                FlushAt = 500
            });
            client.SaveAndFlush(); // Exclude startup and disposal writes.
            int start = client.FullWrites;
            int trackedWithWrite = 0;
            var timer = Stopwatch.StartNew();
            for (int i = 0; i < 5000; i++)
            {
                int before = client.FullWrites;
                client.Track("burst");
                if (client.FullWrites > before) trackedWithWrite++;
            }
            timer.Stop();
            output.WriteLine($"5000 tracks in {timer.Elapsed.TotalMilliseconds:F3} ms, {client.FullWrites - start} full writes, {client.JournalAppends} journal appends, {trackedWithWrite} calls with a write");
        }
        finally
        {
            directory.Delete(true);
        }
    }
}
#endif
