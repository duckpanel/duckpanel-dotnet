using System.Text;
using System.Text.Json;

namespace Duckpanel.Tests;

public sealed partial class DeliveryTests
{
    private const string AndroidHeader = Header + "pid 42\ntid 43\nsignal 11\ncode 1\nfault 0xab\ntime 1234\ncontext 21\n{\"$screen_name\":\"é\"}\n";
    private const string AndroidFrames = "frame 0x201a\nframe 0x3000\nframe 0x4000\nframes-end\nmaps\n";
    private const string AndroidMaps = "1000-2000 r--p 0 08:01 9 /data/app/libil2cpp.so\n" +
        "2000-3000 r-xp 1000 08:01 9 /data/app/libil2cpp.so\n3000-4000 r-xp 0 08:01 9 /system/lib64/libc.so\n4000-5000 rw-p 0 00:00 0 [heap]\n";

    private const string AndroidSample = Header + "pid 42\ntid 42\ntime 1234\ncontext 0\n\n";

    [Fact]
    public async Task AndroidSamplesRequireHangPathTimeAndFrames()
    {
        var sample = AndroidSample + AndroidFrames + AndroidMaps + "maps-end\n";
        var stack = NativeStack.Parse(sample)!;
        Assert.Null(stack.SignalNumber);
        Assert.Null(stack.Code);
        Assert.Null(stack.Signal);
        Assert.Null(stack.Message);
        Assert.Null(stack.FaultAddress);
        Assert.Null(NativeStack.ReadRecord(Encoding.UTF8.GetBytes(sample), null, "/data/app/", 42));
        options.NativeSampler = () => sample;
        await using var client = Open();
        client.SaveHang(sample.Replace("time 1234", "time bad"));
        Assert.False(File.Exists(Saved));
        client.SaveHang(sample.Replace(AndroidFrames, "frames-end\nmaps\n"));
        Assert.False(File.Exists(Saved));
    }

    [Theory]
    [InlineData("restart", "hang")]
    [InlineData("finish", "hang")]
    [InlineData("anr", "anr")]
    [InlineData("crash", "signal")]
    [InlineData("stale", null)]
    public async Task AndroidHang(string outcome, string? mechanism)
    {
        var path = Path.Combine(directory.FullName, "libapp.so");
        File.WriteAllBytes(path, AndroidElf(true));
        options.AppRoot = directory.FullName;
        options.Inode = file => file == path ? 9 : null;
        options.ProcessId = 42;
        var maps = AndroidMaps.Replace("/data/app/libil2cpp.so", path);
        if (outcome == "restart") maps += string.Concat(Enumerable.Repeat("5000-6000 r-xp 0 08:01 0 /ignored\n", 16000));
        options.NativeSampler = () => AndroidSample + AndroidFrames + maps + "maps-end\n";
        await using (var client = Open())
        {
            client.RecoverNative();
            client.Screen("play");
            SaveHang(client);
            Assert.True(File.Exists(Saved));
            if (outcome == "finish") client.RecordHang(2500);
            await client.FlushAsync();
        }
        if (outcome == "anr") options.ExitRecord = (_, start) => new ExitRecord { Reason = 6, Time = start };
        if (outcome == "crash") File.WriteAllText(Previous, AndroidHeader + AndroidFrames + AndroidMaps);
        // A saved hang from another process than the previous run is not that run's hang.
        if (outcome == "stale") File.WriteAllText(Saved, File.ReadAllText(Saved).Replace("pid 42", "pid 41"));
        await LaunchExit(50);
        Assert.False(File.Exists(Saved));
        if (mechanism == null)
        {
            Assert.DoesNotContain(Events(), e => e.GetProperty("event").GetString() == "$error");
            return;
        }
        var props = Props(Assert.Single(Events(), e => e.GetProperty("event").GetString() == "$error"));
        Assert.Equal(mechanism, props.GetProperty("$mechanism").GetString());
        if (mechanism != "hang") return;
        Assert.Equal("Hang", props.GetProperty("$error_type").GetString());
        Assert.Equal(outcome == "restart", props.GetProperty("$fatal").GetBoolean());
        Assert.Equal("play", props.GetProperty("$screen_name").GetString());
        Assert.True(props.GetProperty("$frames")[0].GetProperty("in_app").GetBoolean());
        Assert.Equal("b30dceb9a7263667", props.GetProperty("$modules")[0].GetProperty("debug_id").GetString());
    }

    [Theory]
    [InlineData(7, "SIGBUS", "Bus error")]
    [InlineData(31, "SIGSYS", "Bad system call")]
    [InlineData(11, "SIGSEGV", "Invalid memory access")]
    [InlineData(8, "SIGFPE", "Arithmetic exception")]
    [InlineData(4, "SIGILL", "Illegal instruction")]
    [InlineData(6, "SIGABRT", "Abort")]
    [InlineData(5, "SIGTRAP", "Trace or breakpoint trap")]
    public void AndroidRecordSignal(int number, string type, string message)
    {
        var crash = NativeStack.Parse(AndroidHeader.Replace("signal 11", $"signal {number}") + "frame 0x1\n")!;
        Assert.Equal(type, crash.Signal);
        Assert.Equal(42, crash.Pid);
        Assert.Equal(43, crash.Tid);
        Assert.Equal(number, crash.SignalNumber);
        Assert.Equal("0xab", crash.FaultAddress);
        Assert.Equal(message, crash.Message);
        Assert.Empty(crash.Frames);
        Assert.Empty(crash.Modules);
        Assert.Equal("SIGBUS", NativeStack.Parse(Crash.Replace("signal 11", "signal 10"))!.Signal);
    }

    [Fact]
    public void AndroidRecordInvalid()
    {
        foreach (var part in new[] { Header, "pid 42\n", "signal 11\n" })
            Assert.Null(NativeStack.Parse(AndroidHeader.Replace(part, "")));
        Assert.Null(NativeStack.Parse(""));
        Assert.Null(NativeStack.Parse(AndroidHeader.Replace("signal 11", "signal 10")));
        Assert.Empty(NativeStack.Parse(AndroidHeader + string.Concat(Enumerable.Repeat("frame 0x201a\n", 101)) + "frames-end\nmaps\n" + AndroidMaps)!.Frames);
    }

    [Theory]
    [InlineData("libil2cpp.so", true)]
    [InlineData("libunity.so", false)]
    [InlineData("libgame.so", false)]
    [InlineData("libmain.so", false)]
    [InlineData("libc++_shared.so", false)]
    [InlineData("libswappywrapper.so", false)]
    [InlineData("libduckpanel.so", false)]
    [InlineData("base.odex", false)]
    public void AndroidRecordPartialMaps(string name, bool app)
    {
        var crash = NativeStack.Parse(AndroidHeader.Replace("21\n{\"$screen_name\":\"é\"}", "1\n{") +
            AndroidFrames + AndroidMaps.Replace("libil2cpp.so", name))!;
        Assert.Null(crash.Context);
        var frames = JsonSerializer.SerializeToElement(crash.Frames);
        Assert.Equal(2, frames.GetArrayLength());
        Assert.Equal(app, frames[0].GetProperty("in_app").GetBoolean());
        Assert.False(frames[1].GetProperty("in_app").GetBoolean());
        Assert.Equal("0x1000", JsonSerializer.SerializeToElement(crash.Modules)[0].GetProperty("base").GetString());
    }

    [Fact]
    public async Task AndroidRecordRecoveryWithoutProcessId()
    {
        File.WriteAllText(Previous, AndroidHeader + AndroidFrames + AndroidMaps);
        await LaunchExit(null);
        var props = Props(Assert.Single(Events()));
        Assert.Equal("signal", props.GetProperty("$mechanism").GetString());
        Assert.Equal("SIGSEGV", props.GetProperty("$error_type").GetString());

        await LaunchExit(null);
        Assert.Single(Events());
    }

    [Theory]
    [InlineData(41, 9, true)]
    [InlineData(42, 9, true)]
    [InlineData(42, 10, false)]
    public async Task AndroidRecordRecovery(int pid, long inode, bool wide)
    {
        await LaunchExit(pid);
        var apk = Path.Combine(directory.FullName, "base.apk");
        File.WriteAllBytes(apk, new byte[0x8000].Concat(AndroidElf(wide)).ToArray());
        File.WriteAllText(Previous, AndroidHeader + AndroidFrames +
            $"1000-2000 r--p 8000 08:01 9 {apk}\n2000-3000 r-xp 9000 08:01 9 {apk}\n3000-4000 r-xp 0 08:01 9 /partial");
        options.Inode = _ => inode;
        options.AppRoot = directory.FullName;
        await LaunchExit(50);
        if (pid != 42) { Assert.Empty(Events()); return; }
        var item = Assert.Single(Events());
        Assert.Equal(1234, item.GetProperty("time").GetInt64());
        var props = Props(item);
        Assert.Equal("é", props.GetProperty("$screen_name").GetString());
        Assert.Equal("signal", props.GetProperty("$mechanism").GetString());
        Assert.True(props.GetProperty("$fatal").GetBoolean());
        var frame = Assert.Single(props.GetProperty("$frames").EnumerateArray());
        Assert.True(frame.GetProperty("in_app").GetBoolean());
        Assert.Equal("0x201a", frame.GetProperty("addr").GetString());
        var module = Assert.Single(props.GetProperty("$modules").EnumerateArray());
        Assert.Equal("libapp.so", module.GetProperty("name").GetString());
        Assert.Equal("0x1000", module.GetProperty("base").GetString());
        Assert.Equal(wide ? "arm64" : "arm", module.GetProperty("arch").GetString());
        Assert.Equal(inode == 9, module.TryGetProperty("debug_id", out var id));
        if (inode == 9) Assert.Equal("b30dceb9a7263667", id.GetString());
    }

    [Fact]
    public async Task AndroidRecordBadContextBytes()
    {
        await LaunchExit(42);
        var bytes = Encoding.UTF8.GetBytes(AndroidHeader + AndroidFrames + AndroidMaps);
        bytes[Array.IndexOf(bytes, (byte)0xc3)] = 0xff;
        File.WriteAllBytes(Previous, bytes);
        await LaunchExit(50);
        var props = Props(Assert.Single(Events()));
        Assert.False(props.TryGetProperty("$screen_name", out _));
        Assert.Equal("SIGSEGV", props.GetProperty("$error_type").GetString());
        Assert.Equal(2, props.GetProperty("$frames").GetArrayLength());
    }

    [Fact]
    public void AndroidRecordAccessError() =>
        Assert.Equal("Permission denied", NativeStack.Parse(AndroidHeader.Replace("code 1", "code 2"))!.Message);

    [Fact]
    public void AndroidRecordBadSoname()
    {
        var elf = AndroidElf(true);
        BitConverter.GetBytes(long.MaxValue).CopyTo(elf, 344);
        var path = Path.Combine(directory.FullName, "image.so");
        File.WriteAllBytes(path, elf);
        var crash = NativeStack.Parse(AndroidHeader + AndroidFrames + AndroidMaps.Replace("/data/app/libil2cpp.so", path), _ => 9)!;
        Assert.Equal("b30dceb9a7263667", JsonSerializer.SerializeToElement(crash.Modules)[0].GetProperty("debug_id").GetString());
    }

    private static byte[] AndroidElf(bool wide)
    {
        var data = new byte[512];
        using var writer = new BinaryWriter(new MemoryStream(data));
        void Put(int at, int value) { writer.BaseStream.Position = at; writer.Write(value); }
        int header = wide ? 64 : 52, stride = wide ? 56 : 32, word = wide ? 8 : 4;
        Put(0, 0x464c457f);
        Put(4, wide ? 0x10102 : 0x10101);
        Put(18, wide ? 183 : 40);
        Put(wide ? 32 : 28, header);
        Put(wide ? 54 : 42, stride);
        writer.BaseStream.Position -= 2;
        writer.Write((short)3);
        void Segment(int i, int type, int offset, int size)
        {
            int p = header + i * stride;
            Put(p, type);
            Put(p + word, offset);
            Put(p + 2 * word, 4096 + offset);
            Put(p + 4 * word, size);
        }
        Segment(0, 1, 0, 512);
        Segment(1, 4, 256, 24);
        Segment(2, 2, 320, 48);
        Put(256, 4);
        writer.Write(8);
        writer.Write(3);
        writer.Write(0x554e47);
        writer.Write(Convert.FromHexString("b30dceb9a7263667"));
        int pos = 320;
        foreach (int value in new[] { 5, 4496, 14, 1, 0, 0 }) { Put(pos, value); pos += word; }
        Encoding.UTF8.GetBytes("/private/libapp.so").CopyTo(data, 401);
        return data;
    }
}
