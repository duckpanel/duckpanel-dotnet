using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using JsonObject = System.Collections.Generic.Dictionary<string, object?>;
using JsonArray = System.Collections.Generic.List<object?>;

namespace Duckpanel;

public sealed partial class DuckpanelClient
{
    private static readonly ConditionalWeakTable<Module, JsonObject> ModuleInfo = new();

    private static JsonObject DescribeModule(Module module)
    {
        var info = new JsonObject
        {
            ["name"] = module.Name,
            ["arch"] = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()
        };
        try
        {
            if (ReadDebugId(module.Assembly.Location) is string id) info["debug_id"] = id;
        }
        catch (Exception) { } // An assembly can be inaccessible or have no backing file.
        return info;
    }

    private static string? ReadDebugId(string path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        using var file = File.OpenRead(path);
        using var reader = new BinaryReader(file);
        file.Position = 0x3c;
        file.Position = reader.ReadUInt32();
        if (reader.ReadUInt32() != 0x4550) return null;
        file.Position += 2;
        int sections = reader.ReadUInt16();
        file.Position += 12;
        int optionalSize = reader.ReadUInt16();
        file.Position += 2;
        long optional = file.Position;
        // Debug is directory 6 in both PE32 and PE32+.
        file.Position = optional + (reader.ReadUInt16() == 0x20b ? 112 : 96) + 6 * 8;
        long rva = reader.ReadUInt32();
        long size = reader.ReadUInt32();
        for (int i = 0; i < sections; i++)
        {
            file.Position = optional + optionalSize + i * 40 + 12;
            long offset = rva - reader.ReadUInt32();
            long rawSize = reader.ReadUInt32();
            if (offset < 0 || offset + size > rawSize) continue;
            long start = reader.ReadUInt32() + offset;
            for (long pos = start; pos + 28 <= start + size; pos += 28)
            {
                file.Position = pos + 4;
                uint stamp = reader.ReadUInt32();
                file.Position += 2;
                bool portable = reader.ReadUInt16() == 0x504d;
                if (reader.ReadUInt32() != 2) continue; // CodeView
                file.Position += 8;
                file.Position = reader.ReadUInt32();
                if (reader.ReadUInt32() != 0x53445352) continue; // RSDS
                var guid = new Guid(reader.ReadBytes(16));
                return portable ? $"{guid:D}-{stamp:x8}" : $"{guid:D}-{reader.ReadUInt32():x}";
            }
            break;
        }
        return null;
    }

    internal static void NormalizeModules(JsonObject report)
    {
        var source = ArrayField(report, "$modules");
        var kept = new JsonArray();
        var indices = new Dictionary<long, int>();
        int bytes = 2;
        var frames = ArrayField(report, "$frames");
        foreach (var frame in frames.OfType<JsonObject>())
        {
            if (frame.GetValueOrDefault("kind") is not ("dotnet" or "native")) continue;
            if (frame.GetValueOrDefault("module") is long index && index >= 0 && index < source.Count &&
                source[(int)index] is JsonObject module && module.GetValueOrDefault("name") is string)
            {
                if (!indices.ContainsKey(index) && kept.Count < 50)
                {
                    int size = Size(module);
                    int total = bytes + size + (kept.Count == 0 ? 0 : 1);
                    if (size <= 512 && total <= 16384)
                    {
                        indices[index] = kept.Count;
                        kept.Add(module);
                        bytes = total;
                    }
                }
                if (indices.TryGetValue(index, out int next))
                {
                    frame["module"] = (long)next;
                    continue;
                }
            }
            if (frame["kind"] is "native") { frame.Remove("module"); continue; }
            frame.Remove("kind");
            frame.Remove("module");
            frame.Remove("token");
            frame.Remove("il");
        }
        frames.RemoveAll(item => item is JsonObject f && f.GetValueOrDefault("kind") is "native" && !f.ContainsKey("module"));
        if (kept.Count == 0 && report.GetValueOrDefault("$mechanism") is not ("signal" or "hang")) report.Remove("$modules");
        else report["$modules"] = kept;
    }
}
