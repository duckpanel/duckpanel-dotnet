using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using JsonObject = System.Collections.Generic.Dictionary<string, object?>;

namespace Duckpanel;

internal sealed partial class NativeStack
{
    internal const int AndroidLimit = (4096 + 33) * 1024;
    internal int? Pid { get; private set; }
    internal int? Tid { get; private set; }
    internal int? SignalNumber { get; private set; }
    internal string? FaultAddress { get; private set; }

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private void SetAndroidSignal()
    {
        (Signal, Message) = SignalNumber switch
        {
            11 => ("SIGSEGV", Code == 2 ? "Permission denied" : "Invalid memory access"),
            7 => ("SIGBUS", "Bus error"),
            8 => ("SIGFPE", "Arithmetic exception"),
            4 => ("SIGILL", "Illegal instruction"),
            6 => ("SIGABRT", "Abort"),
            5 => ("SIGTRAP", "Trace or breakpoint trap"),
            31 => ("SIGSYS", "Bad system call"),
            _ => throw new FormatException()
        };
    }

    internal static NativeStack? ReadRecord(byte[] data, Func<string, long?>? inode, string root, int? previousPid)
    {
        try
        {
            return data.AsSpan().StartsWith(Encoding.ASCII.GetBytes("duckpanel-native 1\npid "))
                ? ParseAndroid(data, inode, root, previousPid, allowSample: false)
                : Parse(StrictUtf8.GetString(data).TrimStart('\uFEFF'), inode, root, previousPid, allowSample: false);
        }
        catch (Exception) { return null; }
    }

    private static NativeStack? ParseAndroid(byte[] data, Func<string, long?>? inode, string root, int? previousPid, bool allowSample)
    {
        if (data.Length > AndroidLimit) return null;
        int pos = 0;
        string? Line()
        {
            int end = Array.IndexOf(data, (byte)'\n', pos);
            if (end < 0) return null;
            var line = Encoding.UTF8.GetString(data, pos, end - pos);
            pos = end + 1;
            return line;
        }
        string Field(string key)
        {
            var line = Line();
            if (line == null || !line.StartsWith(key, StringComparison.Ordinal)) throw new FormatException();
            return line.Substring(key.Length);
        }
        int Number(string key) => int.Parse(Field(key), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);

        Line(); // Magic checked by Parse.
        var stack = new NativeStack { Pid = Number("pid "), Tid = Number("tid ") };
        if (stack.Pid <= 0 || stack.Tid <= 0 || previousPid != null && stack.Pid != previousPid) return null;
        if (!allowSample || !data.AsSpan(pos).StartsWith(Encoding.ASCII.GetBytes("time ")))
        {
            stack.SignalNumber = Number("signal ");
            stack.Code = Number("code ");
            stack.SetAndroidSignal();
            stack.FaultAddress = Field("fault ");
            if (!Regex.IsMatch(stack.FaultAddress, @"^0x[0-9a-f]{1,16}$")) return null;
        }
        stack.Time = long.Parse(Field("time "), CultureInfo.InvariantCulture);
        int size = Number("context ");
        if (size < 0 || size > 12288 || size > data.Length - pos) return null;
        if (size > 0)
        {
            try
            {
                var context = StrictUtf8.GetString(data, pos, size);
                if (Json.Read(context) is JsonObject) stack.Context = context;
            }
            catch (Exception) { } // A damaged context does not invalidate the signal.
            pos += size;
        }
        if (Line() != "") return stack;
        var addresses = new List<ulong>();
        while (true)
        {
            var row = Line();
            if (row == "frames-end") break;
            if (row == null || !row.StartsWith("frame 0x", StringComparison.Ordinal) || addresses.Count == 100 ||
                !TryHex(row.Substring(8), out var address)) return stack;
            addresses.Add(address);
        }
        if (Line() != "maps" || addresses.Count == 0) return stack;
        var maps = new List<Mapping>();
        while (Line() is string line && !line.EndsWith("maps-end", StringComparison.Ordinal))
        {
            var fields = Spaces.Split(line, 6);
            if (fields.Length != 6 || !fields[5].StartsWith("/", StringComparison.Ordinal) ||
                fields[5].StartsWith("/memfd:", StringComparison.Ordinal)) continue;
            var range = fields[0].Split('-');
            if (range.Length == 2 && TryHex(range[0], out var start) && TryHex(range[1], out var end) &&
                TryHex(fields[2], out var offset) && offset <= long.MaxValue &&
                long.TryParse(fields[4], NumberStyles.None, CultureInfo.InvariantCulture, out long id) && id > 0)
                maps.Add(new Mapping(start, end, (long)offset, id, fields[5]));
        }
        stack.Resolve(addresses, maps, inode, root.TrimEnd('/') + "/");
        return stack;
    }

    private static readonly Regex Spaces = new(@"\s+");
    private static bool TryHex(string text, out ulong value) =>
        ulong.TryParse(text, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value);

    private sealed class Mapping
    {
        internal readonly ulong Start, End;
        internal readonly long Offset, Inode;
        internal readonly string Path;
        internal Mapping(ulong start, ulong end, long offset, long inode, string path) =>
            (Start, End, Offset, Inode, Path) = (start, end, offset, inode, path);

        internal bool? Header;
        internal bool InApp;
        internal int Index = -1;

        internal bool HasHeader()
        {
            if (Header.HasValue) return Header.Value;
            try
            {
                using var file = File.OpenRead(Path);
                file.Position = Offset;
                using var reader = new BinaryReader(file);
                Header = reader.ReadUInt32() == 0x464c457f;
            }
            catch (Exception) { Header = false; }
            return Header.Value;
        }
    }

    private static bool IsRuntime(string name) =>
        name is "libunity.so" or "libgame.so" or "libmain.so" or "libc++_shared.so" or "libswappywrapper.so" or "libduckpanel.so" ||
        Path.GetExtension(name) is ".oat" or ".odex" or ".vdex" or ".dex";

    private static bool AndroidInApp(string path, string root, string name) =>
        path.StartsWith(root, StringComparison.Ordinal) && !IsRuntime(name);

    private void Resolve(List<ulong> addresses, List<Mapping> maps, Func<string, long?>? inode, string root)
    {
        foreach (var address in addresses)
        {
            int hit = maps.FindIndex(m => address >= m.Start && address < m.End);
            if (hit < 0) continue;
            var target = maps[hit];
            var image = target;
            bool foundZero = false;
            for (int i = hit; i >= 0; i--)
            {
                var m = maps[i];
                if (m.Path != target.Path || m.Inode != target.Inode) continue;
                if (m.HasHeader()) { image = m; break; }
                if (!foundZero && m.Offset == 0) { image = m; foundZero = true; }
            }
            if (image.Index < 0)
            {
                var file = Path.GetFileName(image.Path.Replace('\\', '/'));
                var module = new JsonObject { ["base"] = $"0x{image.Start:x}", ["name"] = file };
                if (image.Header == true)
                {
                    try { ReadElf(image, module, inode); }
                    catch (Exception) { } // Missing or replaced image: keep the mapping.
                }
                image.InApp = AndroidInApp(image.Path, root, file) && !IsRuntime((string)module["name"]!);
                image.Index = Modules.Count;
                Modules.Add(module);
            }
            Frames.Add(new JsonObject
            {
                ["kind"] = "native",
                ["addr"] = $"0x{address:x}",
                ["module"] = (long)image.Index,
                ["in_app"] = image.InApp
            });
        }
    }

    // Android ELF32 and ELF64 are little-endian. Program headers survive stripping.
    private static void ReadElf(Mapping image, JsonObject module, Func<string, long?>? inode)
    {
        using var file = File.OpenRead(image.Path);
        file.Position = image.Offset + 4;
        using var reader = new BinaryReader(file);
        var data = new byte[65536];
        int length = 4;
        while (length < data.Length)
        {
            int n = reader.Read(data, length, data.Length - length);
            if (n == 0) break;
            length += n;
        }
        if (data[5] != 1 || data[4] is not (1 or 2)) return;
        bool wide = data[4] == 2;
        int word = wide ? 8 : 4;
        int Short(int at) => BitConverter.ToUInt16(data, at);
        uint UInt(int at) => BitConverter.ToUInt32(data, at);
        long Number(int at) => wide ? BitConverter.ToInt64(data, at) : UInt(at);
        long start = Number(wide ? 32 : 28);
        int stride = Short(wide ? 54 : 42), count = Short(wide ? 56 : 44);
        if (length < (wide ? 64 : 52) || start < 0 || start > length || stride < 6 * word || count > (length - start) / stride) return;
        string? arch = Short(18) switch { 183 => "arm64", 40 => "arm", 62 => "x86_64", 3 => "x86", _ => null };
        if (arch != null) module["arch"] = arch;

        var loads = new List<(long Offset, long Address, long Size)>();
        long table = -1, name = -1;
        string? id = null;
        for (int i = 0; i < count; i++)
        {
            int p = (int)start + i * stride;
            long offset = Number(p + word), size = Number(p + 4 * word);
            if (offset < 0 || size < 0) continue;
            if (UInt(p) == 1) loads.Add((offset, Number(p + 2 * word), size)); // PT_LOAD
            if (offset >= length) continue;
            int end = (int)(offset + Math.Min(size, length - offset));
            if (UInt(p) == 4 && id == null) // PT_NOTE
            {
                long cursor = offset;
                while (cursor <= end - 12)
                {
                    int at = (int)cursor;
                    long names = UInt(at), bytes = UInt(at + 4);
                    long desc = cursor + 12 + ((names + 3) & ~3L);
                    if (desc + bytes > end) break;
                    if (names == 4 && bytes > 0 && UInt(at + 8) == 3 && UInt(at + 12) == 0x554e47)
                    {
                        id = BitConverter.ToString(data, (int)desc, (int)bytes).Replace("-", "").ToLowerInvariant();
                        break;
                    }
                    cursor = desc + ((bytes + 3) & ~3L);
                }
            }
            if (UInt(p) == 2) // PT_DYNAMIC
            {
                for (int at = (int)offset; at <= end - 2 * word; at += 2 * word)
                {
                    long tag = Number(at);
                    if (tag == 0) break;
                    if (tag == 5) table = Number(at + word); // DT_STRTAB
                    if (tag == 14) name = Number(at + word); // DT_SONAME
                }
            }
        }
        if (table >= 0 && name >= 0)
        {
            foreach (var load in loads)
            {
                if (load.Address < 0 || table < load.Address || table - load.Address >= load.Size) continue;
                long delta = table - load.Address;
                if (load.Offset >= length || delta >= length || name >= length) break;
                long at = load.Offset + delta + name;
                if (at < 0 || at >= length) break;
                int zero = Array.IndexOf(data, (byte)0, (int)at, length - (int)at);
                if (zero < 0) break;
                var soname = Path.GetFileName(Encoding.UTF8.GetString(data, (int)at, zero - (int)at).Replace('\\', '/'));
                if (!string.IsNullOrWhiteSpace(soname)) module["name"] = soname;
                break;
            }
        }
        if (id != null && inode?.Invoke(image.Path) == image.Inode) module["debug_id"] = id;
    }
}
