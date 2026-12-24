using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace Duckpanel.Unity
{
    internal sealed class NativeCrashes
    {
        internal interface IPlugin
        {
            int Install(string path);
            void Uninstall();
            void Context(byte[] data);
            void SetMain();
            string Sample();
        }

        internal const string MacLibrary = "duckpanel";
        internal const string IosLibrary = "__Internal";

        internal static string Binding(bool editor, bool ios, bool osx) =>
            editor ? null : ios ? IosLibrary : osx ? MacLibrary : null;

#if (UNITY_STANDALONE_OSX || UNITY_IOS) && !UNITY_EDITOR
        internal const bool Player = true;
        private sealed class Plugin : IPlugin
        {
#if UNITY_IOS
            private const string Library = IosLibrary;
#else
            private const string Library = MacLibrary;
#endif
            [DllImport(Library)] private static extern int dp_install(string path);
            [DllImport(Library)] private static extern void dp_uninstall();
            [DllImport(Library)] private static extern void dp_set_context(byte[] data, int length);
            [DllImport(Library)] private static extern void dp_set_main();
            [DllImport(Library)] private static extern int dp_sample_main([Out] byte[] buffer, int capacity);

            public int Install(string path) => dp_install(path);
            public void Uninstall() => dp_uninstall();
            public void Context(byte[] data) => dp_set_context(data, data.Length);
            public void SetMain() => dp_set_main();
            public string Sample()
            {
                var buffer = new byte[65536];
                int length = dp_sample_main(buffer, buffer.Length);
                return length > 0 ? Encoding.UTF8.GetString(buffer, 0, length) : null;
            }
        }

        internal NativeCrashes() : this(new Plugin(), Player) { }
#else
        internal const bool Player = false;
        internal NativeCrashes() : this(null, Player) { }
#endif
        private readonly IPlugin plugin;
        private string path;
        private Action<string> logger;
        private bool installed, mainSet, optedOutThisRun;
        private int failed;
        private volatile HangWatchdog watchdog;
        internal HangWatchdog Watchdog => watchdog;

        internal NativeCrashes(IPlugin plugin, bool player) => this.plugin = player ? plugin : null;

        internal DuckpanelClient Init(string key, DuckpanelOptions options,
            Func<string, DuckpanelOptions, DuckpanelClient> create)
        {
            DuckpanelClient client = null;
            try
            {
                if (plugin != null && options.CaptureErrors)
                {
                    logger = options.Logger;
                    path = Path.Combine(options.StorageDirectory, "native.crash");
                    if (!options.OptOutByDefault && Install(true))
                    {
                        options.CrashContext = Context;
                        options.NativeSampler = Sample;
                    }
                    options.NativeConsent = Consent;
                    options.NativeClose = Close;
                }
                client = create(key, options);
                return client;
            }
            finally
            {
                if (client != null) client.RecoverNative();
                else Close();
            }
        }

        private void Unavailable()
        {
            if (System.Threading.Interlocked.Exchange(ref failed, 1) != 0) return;
            try { logger?.Invoke("duckpanel: native crash capture unavailable"); }
            catch (Exception) { }
        }

        private bool Install(bool rotate)
        {
            try
            {
                var directory = Path.GetDirectoryName(path);
                Directory.CreateDirectory(directory);
                if (File.Exists(path) && new FileInfo(path).Length > 0)
                {
                    if (rotate)
                    {
                        var previous = Path.Combine(directory, "native.prev");
                        File.Delete(previous);
                        File.Move(path, previous);
                    }
                    else File.Open(path, FileMode.Truncate, FileAccess.Write).Dispose();
                }
                installed = plugin.Install(path) == 1;
                if (installed) return true;
            }
            catch (Exception) { }
            Unavailable();
            return false;
        }

        private void Consent(DuckpanelClient client, bool enabled)
        {
            if (!enabled)
            {
                optedOutThisRun = true;
                Close();
                client.SetNativeCapture(null, null);
                return;
            }
            if (failed != 0 || (!installed && !Install(rotate: !optedOutThisRun))) return;
            client.SetNativeCapture(Context, Sample);
            if (client.CanSample) watchdog = client.StartHangWatchdog();
        }

        private void Context(byte[] data)
        {
            try { plugin.Context(data); }
            catch (Exception) { Unavailable(); }
        }

        private string Sample()
        {
            try { return plugin.Sample(); }
            catch (Exception) { Unavailable(); return null; }
        }

        internal void Tick(bool active)
        {
            var current = watchdog;
            if (current == null || failed != 0) return;
            if (!mainSet)
            {
                try { plugin.SetMain(); mainSet = true; }
                catch (Exception) { Unavailable(); return; }
            }
            if (active) current.Beat();
        }

        internal void Close()
        {
            var current = watchdog;
            watchdog = null;
            current?.Dispose();
            if (!installed) return;
            installed = false;
            try { plugin.Uninstall(); }
            catch (Exception) { Unavailable(); }
        }
    }
}
