using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Duckpanel;

internal sealed class Batch
{
    public string Body { get; set; } = "";
    public int Count { get; set; }
    public int Attempts { get; set; }
    internal List<string> Attachments { get; } = new();
    internal long Due { get; set; }
}

internal sealed class DeliveryState
{
    public long journal_seq { get; set; }
    private volatile string distinctId = Guid.NewGuid().ToString();
    public string DistinctId { get => distinctId; set => distinctId = value; }
    public string? AnonymousId { get; set; }
    public double? Sample { get; set; }
    public bool? OptedOut { get; set; }
    public Dictionary<string, string> Groups { get; set; } = new();
    public Dictionary<string, object?> Super { get; set; } = new();
    public Queue<JsonValue> Pending { get; set; } = new();
    public List<Batch> Outbox { get; set; } = new();
    public int Dropped { get; set; }

    private static IEnumerable<string> AttachmentIds(JsonValue item)
    {
        if (item.Data is Dictionary<string, object?> e && e.GetValueOrDefault("event") is "$error"
            && e.GetValueOrDefault("props") is Dictionary<string, object?> props
            && props.GetValueOrDefault("$attachments") is List<object?> entries)
            foreach (var entry in entries)
                if (entry is Dictionary<string, object?> map && map.GetValueOrDefault("id") is string id)
                    yield return id;
    }

    internal void Trim(int limit, Action<string>? delete = null)
    {
        int excess = Pending.Count + Outbox.Sum(b => b.Count) - limit;
        while (excess > 0 && Outbox.Count > 0)
        {
            Dropped += Outbox[0].Count;
            excess -= Outbox[0].Count;
            foreach (var id in Outbox[0].Attachments) delete?.Invoke(id);
            Outbox.RemoveAt(0);
        }
        while (excess-- > 0)
        {
            foreach (var id in AttachmentIds(Pending.Dequeue())) delete?.Invoke(id);
            Dropped++;
        }
    }

    internal void Build(int size)
    {
        while (Pending.Count > 0)
        {
            var events = Pending.Take(size).ToArray();
            var body = Wire.Batch(Guid.NewGuid(), events, Dropped);
            var batch = new Batch { Body = body, Count = events.Length };
            foreach (var item in events) batch.Attachments.AddRange(AttachmentIds(item));
            Outbox.Add(batch);
            Dropped = 0;
            foreach (var item in events) Pending.Dequeue();
        }
    }
}

internal sealed class Storage
{
    private readonly Action<string> warn;
    private readonly string directory;
    internal string FilePath(string name) => Path.Combine(directory, name);
    private readonly string file;
    private bool warned;
    private bool memoryOnly;
    private string Journal => Path.Combine(directory, file + ".journal");

    internal Storage(string key, string? location, Action<string> warn)
    {
        this.warn = warn;
        directory = location ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "duckpanel");
        using var hash = SHA256.Create();
        file = BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(key))) + ".json";
    }

    private static DeliveryState Decode(string text)
    {
        var map = (Dictionary<string, object?>)Json.Read(text)!;
        var state = new DeliveryState
        {
            journal_seq = map.TryGetValue("journal_seq", out var seq) ? (long)seq! : 0,
            DistinctId = (string)map["DistinctId"]!,
            AnonymousId = (string?)map["AnonymousId"],
            Sample = map.TryGetValue("Sample", out var draw) && draw is double or long ? Convert.ToDouble(draw) : null,
            OptedOut = (bool?)map["OptedOut"],
            Groups = map.GetValueOrDefault("Groups") is Dictionary<string, object?> groups
                ? groups.ToDictionary(pair => pair.Key, pair => (string)pair.Value!) : new(),
            Super = (Dictionary<string, object?>)map["Super"]!,
            Dropped = checked((int)(long)map["Dropped"]!)
        };
        foreach (var item in (List<object?>)map["Pending"]!)
            state.Pending.Enqueue(new JsonValue(item));
        foreach (var item in (List<object?>)map["Outbox"]!)
        {
            var batch = (Dictionary<string, object?>)item!;
            state.Outbox.Add(new Batch
            {
                Body = (string)batch["Body"]!,
                Count = checked((int)(long)batch["Count"]!),
                Attempts = checked((int)(long)batch["Attempts"]!)
            });
        }
        return state;
    }

    internal DeliveryState Load(int limit = int.MaxValue)
    {
        try
        {
            var path = Path.Combine(directory, file);
            var state = File.Exists(path) ? Decode(File.ReadAllText(path)) : new DeliveryState();
            if (state.journal_seq < 0 || string.IsNullOrEmpty(state.DistinctId) || state.Super == null || state.Dropped < 0 ||
                state.Pending.Any(e => e.Data is not Dictionary<string, object?>) ||
                state.Outbox.Any(b => b.Count is < 1 or > 500 || b.Attempts < 0 ||
                    ((List<object?>)((Dictionary<string, object?>)Json.Read(b.Body)!)["events"]!).Count != b.Count))
                throw new InvalidDataException();
            try
            {
                if (File.Exists(Journal)) Replay(state, limit);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Never truncate a journal we could not finish reading.
                memoryOnly = true;
                warn("duckpanel: cannot read journal, keeping events in memory");
            }
            return state;
        }
        catch (Exception)
        {
            warn("duckpanel: cannot read saved state, starting empty");
            return new();
        }
    }

    private void Replay(DeliveryState state, int limit)
    {
        bool reported = false;
        using var stream = File.Open(Journal, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        // A failed startup snapshot must not leave a fragment ahead of the next append.
        long end = stream.Length;
        var buffer = new byte[4096];
        while (end > 0)
        {
            stream.Position = Math.Max(0, end - buffer.Length);
            int count = (int)(end - stream.Position);
            end = stream.Position;
            if (stream.Read(buffer, 0, count) != count) throw new EndOfStreamException();
            int newline = Array.LastIndexOf(buffer, (byte)'\n', count - 1);
            if (newline < 0) continue;
            end += newline + 1;
            break;
        }
        if (end < stream.Length) stream.SetLength(end);
        stream.Position = 0;
        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is string line)
        {
            try
            {
                if (Json.Read(line) is not Dictionary<string, object?> entry ||
                    entry.GetValueOrDefault("seq") is not long seq || seq < 1 ||
                    entry.GetValueOrDefault("event") is not Dictionary<string, object?> item ||
                    item.GetValueOrDefault("event") is not string { Length: > 0 } ||
                    item.GetValueOrDefault("time") is not long ||
                    item.GetValueOrDefault("distinct_id") is not string { Length: > 0 } ||
                    item.GetValueOrDefault("props") is not Dictionary<string, object?> ||
                    (item.TryGetValue("ttl_days", out var days) && days is not long))
                    throw new InvalidDataException();

                if (seq <= state.journal_seq) continue;
                state.journal_seq = seq;
                state.Pending.Enqueue(new JsonValue(item));
                state.Trim(limit);
            }
            catch (FormatException) when (reader.EndOfStream) { break; } // Torn tail.
            catch (Exception)
            {
                if (!reported) warn("duckpanel: unreadable journal entry");
                reported = true;
            }
        }
    }

    internal void Append(DeliveryState state, JsonValue item)
    {
        if (memoryOnly) return;
        try
        {
            Directory.CreateDirectory(directory);
            var line = Json.Write(new { seq = ++state.journal_seq, @event = item }) + "\n";
            var bytes = Encoding.UTF8.GetBytes(line);
            using var stream = new FileStream(Journal, FileMode.Append, FileAccess.Write);
            stream.Write(bytes, 0, bytes.Length);
            JournalAppends++;
        }
        catch (Exception) { SaveFailed(); }
    }

    private void SaveFailed()
    {
        if (!warned) warn("duckpanel: cannot save state, keeping events in memory");
        warned = true;
    }

    internal volatile int FullWrites, JournalAppends;

    internal bool Save(DeliveryState state)
    {
        if (memoryOnly) return false;
        try
        {
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, file);
            var temp = path + ".tmp";
            File.WriteAllBytes(temp, Encoding.UTF8.GetBytes(Json.Write(state)));
            if (File.Exists(path)) File.Replace(temp, path, null);
            else File.Move(temp, path);
            if (File.Exists(Journal)) File.WriteAllBytes(Journal, Array.Empty<byte>());
            FullWrites++;
            return true;
        }
        catch (Exception) { SaveFailed(); return false; }
    }
}
