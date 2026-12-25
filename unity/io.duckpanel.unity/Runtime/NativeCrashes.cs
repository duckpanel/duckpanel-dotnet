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

        internal interface IAndroidPlugin : IPlugin
        {
            bool HasJni { get; }
            int Pid { get; }
            long Inode(string file);
            ExitRecord Lookup(int pid, long start);
        }

        internal const string MacLibrary = "duckpanel";
        internal const string InternalLibrary = "__Internal";

        internal static string Binding(bool editor, bool ios, bool osx, bool android = false) =>
            editor ? null : ios || android ? InternalLibrary : osx ? MacLibrary : null;

#if (UNITY_STANDALONE_OSX || UNITY_IOS || UNITY_ANDROID) && !UNITY_EDITOR
        internal const bool Player = true;
#if UNITY_ANDROID
        private sealed class Plugin : IAndroidPlugin
        {
            [DllImport(Library)] private static extern long dp_inode(string path);
            public long Inode(string file) => dp_inode(file);
#if DUCKPANEL_ANDROIDJNI
            public bool HasJni => true;
            public int Pid
            {
                get
                {
                    using var process = new UnityEngine.AndroidJavaClass("android.os.Process");
                    return process.CallStatic<int>("myPid");
                }
            }
            public ExitRecord Lookup(int pid, long start) => AndroidExitRecords.Lookup(pid, start);
#else
            public bool HasJni => false;
            public int Pid => 0;
            public ExitRecord Lookup(int pid, long start) => null;
#endif
#else
        private sealed class Plugin : IPlugin
        {
#endif
#if UNITY_IOS || UNITY_ANDROID
            private const string Library = InternalLibrary;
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
#if UNITY_ANDROID
                var buffer = new byte[1024 * 1024];
#else
                var buffer = new byte[65536];
#endif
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
        private int failed, warnedMissingJni;
        private volatile HangWatchdog watchdog;
        internal HangWatchdog Watchdog => watchdog;

        internal NativeCrashes(IPlugin plugin, bool player, Architecture? architecture = null)
        {
            this.plugin = player ? plugin : null;
            if (this.plugin != null && (!(plugin is IAndroidPlugin) ||
                (architecture ?? RuntimeInformation.ProcessArchitecture) == Architecture.Arm64))
                Sampler = Sample;
        }

        internal DuckpanelClient Init(string key, DuckpanelOptions options,
            Func<string, DuckpanelOptions, DuckpanelClient> create)
        {
            DuckpanelClient client = null;
            try
            {
                if (plugin is IAndroidPlugin android)
                {
                    logger = options.Logger;
                    try
                    {
                        if (android.HasJni)
                        {
                            options.ProcessId = android.Pid;
                            options.ExitRecord = android.Lookup;
                        }
                        else if (System.Threading.Interlocked.Exchange(ref warnedMissingJni, 1) == 0)
                        {
                            try { logger?.Invoke("duckpanel: Android exit records require Android JNI (com.unity.modules.androidjni)"); }
                            catch (Exception) { }
                        }
                        options.Inode = file =>
                        {
                            try
                            {
                                long inode = android.Inode(file);
                                return inode < 0 ? (long?)null : inode;
                            }
                            catch (Exception) { Unavailable(); return null; }
                        };
                    }
                    catch (Exception) { Unavailable(); }
                }
                if (plugin != null && options.CaptureErrors)
                {
                    logger = options.Logger;
                    path = Path.Combine(options.StorageDirectory, "native.crash");
                    if (!options.OptOutByDefault && Install(true))
                    {
                        options.CrashContext = Context;
                        options.NativeSampler = Sampler;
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
            client.SetNativeCapture(Context, Sampler);
            if (client.CanSample) watchdog = client.StartHangWatchdog();
        }

        private void Context(byte[] data)
        {
            try { plugin.Context(data); }
            catch (Exception) { Unavailable(); }
        }

        private Func<string> Sampler { get; }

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
