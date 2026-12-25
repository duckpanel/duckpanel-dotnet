using System.Text;
using System.Text.Json;

namespace Duckpanel.Tests;

public sealed partial class DeliveryTests
{
    private static byte[] JoinWire(params byte[][] parts) => parts.SelectMany(x => x).ToArray();

    private static byte[] Varint(long value)
    {
        var bytes = new List<byte>();
        ulong n = unchecked((ulong)value);
        while (n >= 128) { bytes.Add((byte)(n | 128)); n >>= 7; }
        bytes.Add((byte)n);
        return bytes.ToArray();
    }

    private static byte[] Num(int field, long value) => JoinWire(Varint(field * 8), Varint(value));
    private static byte[] Blob(int field, byte[] data) => JoinWire(Varint(field * 8 + 2), Varint(data.Length), data);
    private static byte[] Str(int field, string value) => Blob(field, Encoding.UTF8.GetBytes(value));
    private static byte[] Backtrace(string path, int pc = 0x1010, string id = "B30DCEB9A7263667") =>
        Blob(4, JoinWire(Num(1, 16), Num(2, pc), Str(4, "fault"), Str(6, path), Str(8, id)));

    private static byte[] Stone(byte[] frames, int pid = 42, int tid = 43, int signal = 11, int code = 2, int arch = 1) =>
        JoinWire(Num(1, arch), Num(5, pid), Blob(10, JoinWire(Num(1, signal), Num(3, code))),
            Str(14, "assertion failed"), Num(90, 100), Str(91, "skip"), Varint(92 * 8 + 1), new byte[8],
            Varint(93 * 8 + 5), new byte[4], Blob(16, JoinWire(Blob(2, JoinWire(Num(1, tid), frames)), Num(1, tid))),
            Num(6, tid));

    [Theory]
    [InlineData(0, "0x1012")]
    [InlineData(1, "0x1014")]
    [InlineData(2, "0x1010")]
    [InlineData(3, "0x1010")]
    public void CallerAddress(int arch, string expected)
    {
        var frames = JoinWire(Backtrace("/lib"), Backtrace("/lib"));
        var crash = NativeStack.ParseTombstone(Stone(frames, arch: arch))!;
        var rows = JsonSerializer.SerializeToElement(crash.Frames);
        Assert.Equal("0x1010", rows[0].GetProperty("addr").GetString());
        Assert.Equal(expected, rows[1].GetProperty("addr").GetString());
    }

    [Fact]
    public void TombstoneFrames()
    {
        var names = new[] { "libunity.so", "libmain.so", "libgame.so", "libc++_shared.so", "libswappywrapper.so",
            "libduckpanel.so", "a.oat", "b.odex", "c.vdex", "d.dex" };
        var frames = JoinWire(Backtrace("/data/app/base.apk!libil2cpp.so"), Backtrace(""), Backtrace("[jit]"),
            Backtrace("/bad"), Backtrace("/bad", 0x2010), Backtrace("/system/libc.so", id: "invalid"),
            JoinWire(names.Select(n => Backtrace("/data/app/" + n)).ToArray()));
        var crash = NativeStack.ParseTombstone(Stone(frames, signal: 6, code: -1))!;
        Assert.Equal(-1, crash.Code);
        var modules = JsonSerializer.SerializeToElement(crash.Modules);
        Assert.Equal(names.Length + 2, modules.GetArrayLength());
        Assert.Equal("libil2cpp.so", modules[0].GetProperty("name").GetString());
        Assert.Equal("0x1000", modules[1].GetProperty("base").GetString());
        Assert.Equal("arm64", modules[0].GetProperty("arch").GetString());
        Assert.Equal("b30dceb9a7263667", modules[2].GetProperty("debug_id").GetString());
        Assert.False(modules[1].TryGetProperty("debug_id", out _));
        var rows = JsonSerializer.SerializeToElement(crash.Frames);
        Assert.Equal(names.Length + 2, rows.GetArrayLength());
        for (int i = 0; i < rows.GetArrayLength(); i++)
        {
            Assert.Equal(i, rows[i].GetProperty("module").GetInt32());
            Assert.Equal(i == 0, rows[i].GetProperty("in_app").GetBoolean());
            Assert.Equal(i == 0 ? "0x1010" : "0x1014", rows[i].GetProperty("addr").GetString());
            Assert.Equal("fault", rows[i].GetProperty("function").GetString());
        }
        var many = JoinWire(Enumerable.Repeat(Backtrace("/lib"), 101).ToArray());
        var x86 = NativeStack.ParseTombstone(Stone(many, arch: 2))!;
        Assert.Equal(100, x86.Frames.Count);
        Assert.Single(x86.Modules);
        Assert.Equal("0x1010", JsonSerializer.SerializeToElement(x86.Frames)[1].GetProperty("addr").GetString());
    }

    [Fact]
    public void TombstoneInvalidUtf8()
    {
        var data = JoinWire(Stone(Backtrace("/lib"), signal: 6), Blob(14, new byte[] { 0xff }));
        var crash = NativeStack.ParseTombstone(data)!;
        Assert.Single(crash.Frames);
        Assert.Equal("\uFFFD", crash.Message);
    }

    [Fact]
    public void TombstoneSkipsJit()
    {
        var frames = JoinWire(Backtrace("/memfd:jit-cache (deleted)"), Backtrace("/lib"));
        var crash = NativeStack.ParseTombstone(Stone(frames))!;
        Assert.Single(crash.Frames);
        Assert.Single(crash.Modules);
    }

    [Fact]
    public void TombstoneUnderflowDropsOnlyAffectedModule()
    {
        var frames = JoinWire(Backtrace("/bad"), Backtrace("/bad", 8), Backtrace("/lib"));
        var crash = NativeStack.ParseTombstone(Stone(frames))!;
        Assert.Single(crash.Frames);
        Assert.Equal("lib", JsonSerializer.SerializeToElement(Assert.Single(crash.Modules)).GetProperty("name").GetString());
    }

    [Fact]
    public void TombstoneMalformed()
    {
        var valid = Stone(Backtrace("/lib"));
        foreach (var bad in new[] { valid[..^1], JoinWire(valid, Num(6, 44)), Stone(Backtrace("[anon]")),
            Stone(new byte[] { 34, 100 }), JoinWire(valid, Blob(10, new byte[] { 18, 2 }), Num(99, 3)),
            JoinWire(valid, Varint(98 * 8 + 2), Varint(long.MaxValue)), new byte[] { 255, 0 },
            JoinWire(valid, Blob(99, new byte[8 * 1024 * 1024])) })
            Assert.Null(NativeStack.ParseTombstone(bad));
    }

    [Theory]
    [InlineData("match", "Invalid memory access")]
    [InlineData("alone", "Permission denied")]
    [InlineData("abort", "assertion failed")]
    [InlineData("pid", "Invalid memory access")]
    [InlineData("tid", "Invalid memory access")]
    [InlineData("signal", "Invalid memory access")]
    [InlineData("empty", "Invalid memory access")]
    [InlineData("exit", "CRASH_NATIVE")]
    [InlineData("off", "")]
    public async Task TombstoneRecovery(string mode, string message)
    {
        options.UtcNow = () => DateTimeOffset.FromUnixTimeMilliseconds(1000);
        options.OptOutByDefault = mode == "off";
        await LaunchExit(42);
        bool ours = mode is not ("alone" or "exit");
        if (ours) File.WriteAllText(Previous, AndroidHeader.Replace("signal 11", mode == "abort" ? "signal 6" : "signal 11") + AndroidFrames + AndroidMaps);
        var trace = Stone(mode is "empty" or "exit" ? Array.Empty<byte>() : Backtrace("/lib"),
            mode == "pid" ? 45 : 42, mode == "tid" ? 44 : 43, mode is "abort" or "signal" ? 6 : 11);
        options.ExitRecord = (pid, _) => pid == 42 ? new ExitRecord { Reason = 5, Time = 1300, Trace = trace } : null;
        await LaunchExit(50);
        await LaunchExit(51);
        if (mode == "off") { Assert.Empty(Events()); return; }
        var item = Assert.Single(Events());
        Assert.Equal(ours ? 1234 : 1300, item.GetProperty("time").GetInt64());
        var props = Props(item);
        Assert.Equal(ours, props.TryGetProperty("$screen_name", out _));
        Assert.Equal(message, props.GetProperty("$error_message").GetString());
        Assert.Equal(mode == "exit" ? "exit" : "signal", props.GetProperty("$mechanism").GetString());
        if (mode != "exit")
            Assert.Equal(mode is "match" or "alone" or "abort" ? "0x1010" : "0x201a",
                props.GetProperty("$frames")[0].GetProperty("addr").GetString());
    }
}
