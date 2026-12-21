using Duckpanel;

var client = DuckpanelClient.Init("journal", new DuckpanelOptions
{
    Endpoint = "http://127.0.0.1:0",
    StorageDirectory = args[0]
}) ?? throw new InvalidOperationException();
// Wait for startup to finish, then prevent the next atomic snapshot.
client.Register(new { ready = true });
Directory.CreateDirectory(Directory.GetFiles(args[0], "*.json").Single() + ".tmp");
client.Track("survivor");
Console.WriteLine("tracked");
Thread.Sleep(Timeout.Infinite);
