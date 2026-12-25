using System.Text;
using System.Text.Json;

namespace Duckpanel.Tests;

public sealed partial class DeliveryTests
{
    private const string Header = "duckpanel-native 1\n";
    private const string Crash = Header + "signal 11\ncode 1\ntime 123456\ncontext 2\n{}\n";
    private const string Id = "0123456789ABCDEF0123456789ABCDEF";
    private const string Stack = "frame 0xABC 1\nframe 0x123 0\nmodule 0 0x100 " + Id +
        " arm64 0 dir/lib\nmodule 1 0xA00 " + Id + " arm64 1 dir\\Game App\nend\n";
    private string Previous => Path.Combine(directory.FullName, "native.prev");
    private string Saved => Path.Combine(directory.FullName, "hang.json");

    [Fact]
    public async Task NativeConsentFollowsStoredChoiceAndChanges()
    {
        await using (var first = Open()) first.OptOut();
        var changes = new List<bool>();
        options.NativeConsent = (_, enabled) => changes.Add(enabled);
        await using (var client = Open())
        {
            client.OptIn();
            client.OptOut();
        }
        Assert.Equal(new[] { false, true, false }, changes);
    }

    [Fact]
    public void NativeRecord()
    {
        var stack = NativeStack.Parse(Crash + Stack)!;
        Assert.Equal("SIGSEGV", stack.Signal);
        Assert.Equal(1, stack.Code);
        Assert.Equal(123456, stack.Time);
        Assert.Equal("{}", stack.Context);
        var frames = JsonSerializer.SerializeToElement(stack.Frames);
        var modules = JsonSerializer.SerializeToElement(stack.Modules);
        Assert.Equal("native", frames[0].GetProperty("kind").GetString());
        Assert.Equal("0xabc", frames[0].GetProperty("addr").GetString());
        Assert.True(frames[0].GetProperty("in_app").GetBoolean());
        Assert.Equal(0, frames[0].GetProperty("module").GetInt32());
        Assert.Equal(1, frames[1].GetProperty("module").GetInt32());
        Assert.Equal("Game App", modules[0].GetProperty("name").GetString());
        Assert.Equal("lib", modules[1].GetProperty("name").GetString());
        Assert.Equal("0xa00", modules[0].GetProperty("base").GetString());
        Assert.Equal("arm64", modules[0].GetProperty("arch").GetString());
        Assert.Equal("01234567-89ab-cdef-0123-456789abcdef", modules[0].GetProperty("debug_id").GetString());
        Assert.Empty(NativeStack.Parse(Crash)!.Frames);
        Assert.Empty(NativeStack.Parse(Crash)!.Modules);
        Assert.True(NativeStack.Parse(Crash + Stack + "void\n")!.Void);
    }

    [Theory]
    [InlineData("junk")]
    [InlineData("duckpanel-native 2\nsignal 11\n")]
    [InlineData(Crash + Stack + "void\n")]
    [InlineData(Crash + "frame 0x1 0\n")]
    [InlineData(Crash + "frame 0xZZ 0\nend\n")]
    [InlineData(Crash + "frame 0x1 99999999\nend\n")]
    [InlineData(Header + "signal 11\ncode 1\ntime 1\ncontext 9\n{}\n")]
    [InlineData(Header + "signal 11\ncode 1\ntime 1\ncontext 2\n{x\n")]
    public async Task InvalidNativeFiles(string record)
    {
        File.WriteAllText(Previous, record);
        File.WriteAllText(Saved, "{");
        await using var client = Open();
        client.RecoverNative();
        await client.FlushAsync();
        Assert.Empty(Events());
        Assert.False(File.Exists(Previous));
        Assert.False(File.Exists(Saved));
    }

    [Fact]
    public async Task CrashWinsAndUsesOldContext()
    {
        byte[] context = [];
        options.CrashContext = bytes => context = bytes;
        options.Release = "old";
        options.AppVersion = "1";
        options.NativeSampler = () => Header + Stack;
        options.AttachScreenshot = true;
        int screenshots = 0;
        options.ScreenshotSource = _ => screenshots++;
        await using (var first = Open())
        {
            first.RecoverNative();
            first.Screen("old");
            first.Group("team", "old");
            for (int i = 0; i < 20; i++) first.Track("event" + i, new { value = new string('x', 1500) });
            var old = Parse(Encoding.UTF8.GetString(context));
            Assert.Equal("old", old.GetProperty("$screen_name").GetString());
            Assert.True(context.Length <= 12288);
            var crumbs = old.GetProperty("$trail");
            Assert.True(crumbs.GetArrayLength() < 20);
            Assert.Equal("event19", crumbs[crumbs.GetArrayLength() - 1].GetProperty("message").GetString());
            await first.FlushAsync();
            SaveHang(first);
        }
        bodies.Clear();
        File.WriteAllText(Previous, Crash.Replace("2\n{}", context.Length + "\n" + Encoding.UTF8.GetString(context)) + Stack);
        options.Release = "new";
        options.CrashContext = _ => { };
        await using var client = Open();
        client.Group("team", "new");
        client.Screen("new");
        client.RecoverNative();
        Assert.False(File.Exists(Previous));
        Assert.False(File.Exists(Saved));
        await client.FlushAsync();
        var item = Assert.Single(Events());
        Assert.Equal("$error", item.GetProperty("event").GetString());
        Assert.Equal(123456, item.GetProperty("time").GetInt64());
        var props = Props(item);
        foreach (var key in new[] { "$screen_name", "$session_id", "$release", "$app_version", "$trail", "$groups" })
            Assert.Equal(Parse(Encoding.UTF8.GetString(context)).GetProperty(key).GetRawText(), props.GetProperty(key).GetRawText());
        Assert.Equal("SIGSEGV", props.GetProperty("$error_type").GetString());
        Assert.Equal("Invalid memory access", props.GetProperty("$error_message").GetString());
        Assert.Equal("signal", props.GetProperty("$mechanism").GetString());
        Assert.False(props.GetProperty("$handled").GetBoolean());
        Assert.True(props.GetProperty("$fatal").GetBoolean());
        Assert.Equal(2, props.GetProperty("$modules").GetArrayLength());
        Assert.False(props.TryGetProperty("$attachments", out _));
        Assert.Equal(0, screenshots);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NoNativeConsent(bool optedOut)
    {
        options.OptOutByDefault = optedOut;
        options.CaptureErrors = optedOut;
        File.WriteAllText(Previous, Crash);
        File.WriteAllText(Saved, "{}");
        await using var client = Open();
        client.RecoverNative();
        await client.FlushAsync();
        Assert.False(File.Exists(Previous));
        Assert.False(File.Exists(Saved));
        Assert.Empty(Events());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ClearNativeFiles(bool reset)
    {
        await using var client = Open();
        var current = Path.Combine(directory.FullName, "native.crash");
        foreach (var file in new[] { Previous, Saved, current }) File.WriteAllText(file, Crash);
        if (reset) client.Reset(); else client.OptOut();
        Assert.Empty(File.ReadAllText(current));
        Assert.False(File.Exists(Previous));
        Assert.False(File.Exists(Saved));
    }

    [Theory]
    [InlineData("junk")]
    [InlineData("{\"version\":2}")]
    [InlineData("{\"version\":1,")]
    [InlineData("{}")]
    public async Task InvalidSavedHang(string saved)
    {
        File.WriteAllText(Saved, saved);
        await using var client = Open();
        client.RecoverNative();
        await client.FlushAsync();
        Assert.Empty(Events());
        Assert.False(File.Exists(Saved));
    }

    [Fact]
    public async Task DropNative()
    {
        File.WriteAllText(Previous, Crash);
        object? mechanism = null;
        options.BeforeSend = p => { mechanism = p["$mechanism"]; return null; };
        await using var client = Open();
        client.RecoverNative();
        await client.FlushAsync();
        Assert.Equal("signal", mechanism);
        Assert.Empty(Events());
    }

    [Theory]
    [InlineData(10, 50)]
    [InlineData(325, 40)]
    [InlineData(520, 0)]
    public void NativeCaps(int length, int maximum)
    {
        var lines = Enumerable.Range(0, 60).Select(i => $"frame 0x1 {i}\nmodule {i} 0x0 {Id} arm64 1 {new string('a', length)}\n");
        var stack = NativeStack.Parse(Crash + string.Concat(lines) + "end\n")!;
        Assert.InRange(stack.Modules.Count, length == 10 ? 50 : 0, maximum);
        Assert.True(JsonSerializer.SerializeToUtf8Bytes(stack.Modules).Length <= 16384);
    }

    [Fact]
    public async Task RecoveryKeepsFrozenBatch()
    {
        respond = () => Task.FromResult(500);
        await using (var first = Open()) { first.Track("item"); await first.FlushAsync(); }
        var original = bodies.First();
        bodies.Clear();
        respond = () => Task.FromResult(204);
        File.WriteAllText(Previous, Crash);
        options.CrashContext = _ => { };
        await using var client = Open();
        client.RecoverNative();
        await client.FlushAsync();
        Assert.Equal(original, bodies.First());
        Assert.Equal(Parse(original).GetProperty("batch_id").GetGuid(), Parse(bodies.First()).GetProperty("batch_id").GetGuid());
        Assert.Empty(Props(Events().Last()).GetProperty("$modules").EnumerateArray());
    }
}
