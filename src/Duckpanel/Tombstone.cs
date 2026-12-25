using System;
using System.Collections.Generic;
using System.Linq;
using JsonObject = System.Collections.Generic.Dictionary<string, object?>;

namespace Duckpanel;

internal sealed partial class NativeStack
{
    // AOSP system/core, main: debuggerd/proto/tombstone.proto
    // https://android.googlesource.com/platform/system/core/+/refs/heads/main/debuggerd/proto/tombstone.proto
    private struct Wire
    {
        private readonly byte[] data;
        private readonly int end;
        private int pos;
        private int type;
        private ulong value;
        private int start;

        internal Wire(byte[] data, int start, int end) : this()
        {
            this.data = data;
            pos = start;
            this.end = end;
        }

        private ulong Varint()
        {
            ulong result = 0;
            for (int shift = 0; shift <= 63; shift += 7)
            {
                if (pos == end) throw new FormatException();
                byte b = data[pos++];
                if (shift == 63 && b > 1) throw new FormatException();
                result |= (ulong)(b & 127) << shift;
                if (b < 128) return result;
            }
            throw new FormatException();
        }

        // Consume the whole field up front, including fields the caller ignores.
        internal bool Next(out int field)
        {
            field = 0;
            if (pos == end) return false;
            ulong tag = Varint();
            if (tag < 8 || tag > uint.MaxValue) throw new FormatException();
            field = (int)(tag >> 3);
            type = (int)(tag & 7);
            if (type == 0) value = Varint();
            else
            {
                ulong length = type switch { 1 => 8, 2 => Varint(), 5 => 4, _ => throw new FormatException() };
                if (length > (ulong)(end - pos)) throw new FormatException();
                start = pos;
                pos += (int)length;
            }
            return true;
        }

        internal ulong Number => type == 0 ? value : throw new FormatException();
        internal int Id => checked((int)Number);
        internal Wire Message => type == 2 ? new Wire(data, start, pos) : throw new FormatException();
        internal string Text => type == 2 ? System.Text.Encoding.UTF8.GetString(data, start, pos - start) : throw new FormatException();
    }

    internal static NativeStack? ParseTombstone(byte[] data)
    {
        if (data.Length > 8 * 1024 * 1024) return null;
        try
        {
            var stack = new NativeStack();
            var input = new Wire(data, 0, data.Length);
            int arch = 0; // proto3 omits ARM32.
            string abort = "";
            while (input.Next(out int field))
            {
                switch (field)
                {
                    case 1: arch = input.Id; break;
                    case 5: stack.Pid = input.Id; break;
                    case 6: stack.Tid = input.Id; break;
                    case 10:
                        var signal = input.Message;
                        while (signal.Next(out int part))
                        {
                            if (part == 1) stack.SignalNumber = signal.Id;
                            if (part == 3) stack.Code = unchecked((int)signal.Number);
                        }
                        break;
                    case 14: abort = input.Text; break;
                }
            }
            if (stack.Pid is not > 0 || stack.Tid is not > 0) return null;
            stack.SetAndroidSignal();
            if (stack.SignalNumber == 6 && abort.Length > 0) stack.Message = abort;

            // Map entries may precede tid, and their values may precede their keys.
            input = new Wire(data, 0, data.Length);
            Wire? thread = null;
            while (input.Next(out int field))
            {
                if (field != 16) continue;
                var entry = input.Message;
                int key = 0;
                Wire? body = null;
                while (entry.Next(out int part))
                {
                    if (part == 1) key = entry.Id;
                    if (part == 2) body = entry.Message;
                }
                if (key == stack.Tid) thread = body;
            }
            if (thread == null) return null;
            stack.ReadBacktrace(thread.Value, arch);
            return stack.Frames.Count == 0 ? null : stack;
        }
        catch (Exception) { return null; }
    }

    private void ReadBacktrace(Wire thread, int architecture)
    {
        string? arch = architecture switch { 0 => "arm", 1 => "arm64", 2 => "x86", 3 => "x86_64", _ => null };
        var bases = new Dictionary<(string Path, string Id), ulong?>();
        var rows = new List<((string Path, string Id) Key, ulong Address, string Function)>();
        bool caller = false;
        while (thread.Next(out int field))
        {
            if (field != 4) continue;
            var frame = thread.Message;
            ulong pc = 0, relative = 0;
            string path = "", id = "", function = "";
            while (frame.Next(out int part))
            {
                switch (part)
                {
                    case 1: relative = frame.Number; break;
                    case 2: pc = frame.Number; break;
                    case 4: function = frame.Text; break;
                    case 6: path = frame.Text; break;
                    case 8: id = frame.Text; break;
                }
            }
            ulong adjustment = caller ? arch switch { "arm64" => 4UL, "arm" => 2UL, _ => 0UL } : 0UL;
            caller = true;
            if (!path.StartsWith("/", StringComparison.Ordinal) || path.StartsWith("/memfd:", StringComparison.Ordinal)) continue;
            var key = (path, id);
            ulong? load = pc < relative ? null : pc - relative;
            bases[key] = bases.TryGetValue(key, out var prior) && prior != load ? null : load;
            rows.Add((key, checked(pc + adjustment), function));
        }

        var indices = new Dictionary<(string, string), long>();
        foreach (var row in rows)
        {
            if (bases[row.Key] is not ulong load) continue;
            var (path, id) = row.Key;
            string name = path.Substring(path.LastIndexOfAny(new[] { '/', '!', '\\' }) + 1);
            if (name.Length == 0) continue;
            if (!indices.TryGetValue(row.Key, out long index))
            {
                indices[row.Key] = index = Modules.Count;
                var module = new JsonObject { ["name"] = name, ["base"] = $"0x{load:x}" };
                if (arch != null) module["arch"] = arch;
                if (id.Length > 0 && id.All(Uri.IsHexDigit)) module["debug_id"] = id.ToLowerInvariant();
                Modules.Add(module);
            }
            var frame = new JsonObject
            {
                ["kind"] = "native",
                ["addr"] = $"0x{row.Address:x}",
                ["module"] = index,
                ["in_app"] = AndroidInApp(path, "/data/app/", name)
            };
            if (row.Function.Length > 0) frame["function"] = row.Function;
            Frames.Add(frame);
            if (Frames.Count == 100) break;
        }
    }

    internal static NativeStack? ResolveTombstone(NativeStack? ours, ExitRecord? exit)
    {
        if (exit is not { Reason: 5, Trace: { } trace } || ParseTombstone(trace) is not { } stone) return ours;
        if (ours == null || ours.Void || ours.Signal == null)
        {
            stone.Time = exit.Time;
            return stone;
        }
        if (ours.Pid != stone.Pid || ours.Tid != stone.Tid || ours.SignalNumber != stone.SignalNumber) return ours;
        stone.Time = ours.Time;
        stone.Context = ours.Context;
        if (stone.SignalNumber != 6) stone.Message = ours.Message;
        return stone;
    }
}
