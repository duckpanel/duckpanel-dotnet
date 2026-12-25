using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Duckpanel;
using Duckpanel.Unity;
using UnityEngine;
using UnityEngine.Diagnostics;
#if UNITY_EDITOR
using UnityEditor;
using UnityEditor.SceneManagement;
#endif

public sealed class PlayerTest : MonoBehaviour
{
    private enum Difficulty { Easy, Hard }

#if UNITY_EDITOR
    public static void Build()
    {
        PlayerSettings.companyName = "DuckpanelTests";
        PlayerSettings.productName = Environment.GetEnvironmentVariable("TEST_PRODUCT");
#if UNITY_IOS
        const BuildTarget target = BuildTarget.iOS;
        var ios = UnityEditor.Build.NamedBuildTarget.iOS;
        PlayerSettings.SetApplicationIdentifier(ios, "unity.DuckpanelTests." + PlayerSettings.productName);
        PlayerSettings.iOS.sdkVersion = iOSSdkVersion.SimulatorSDK;
        var stripping = Environment.GetEnvironmentVariable("TEST_STRIPPING");
        if (stripping != "default")
            PlayerSettings.SetManagedStrippingLevel(ios, (ManagedStrippingLevel)Enum.Parse(typeof(ManagedStrippingLevel), stripping, true));
        Debug.Log("INFO iOS stripping " + PlayerSettings.GetManagedStrippingLevel(ios));
        PlayerSettings.enableCrashReportAPI = Environment.GetEnvironmentVariable("TEST_REPORTER") == "1";
#elif UNITY_ANDROID
        const BuildTarget target = BuildTarget.Android;
        var android = UnityEditor.Build.NamedBuildTarget.Android;
        PlayerSettings.SetApplicationIdentifier(android, "unity.DuckpanelTests." + PlayerSettings.productName);
        PlayerSettings.SetScriptingBackend(android, ScriptingImplementation.IL2CPP);
        PlayerSettings.Android.targetArchitectures = AndroidArchitecture.ARM64;
        EditorUserBuildSettings.development = false;
        var settings = Type.GetType("UnityEditor.Android.UserBuildSettings, UnityEditor.Android.Extensions", true);
        var symbols = settings.GetNestedType("DebugSymbols");
        foreach (var pair in new[] { ("level", "Full"), ("format", "Zip") })
        {
            var property = symbols.GetProperty(pair.Item1);
            property.SetValue(null, Enum.Parse(property.PropertyType, pair.Item2, true));
        }
#else
        const BuildTarget target = BuildTarget.StandaloneOSX;
        PlayerSettings.bundleVersion = "1.2";
        PlayerSettings.macOS.buildNumber = "34";
        PlayerSettings.SetApplicationIdentifier(UnityEditor.Build.NamedBuildTarget.Standalone,
            "unity.DuckpanelTests." + PlayerSettings.productName);
        bool il2cpp = Environment.GetEnvironmentVariable("TEST_BACKEND") == "il2cpp";
        PlayerSettings.SetScriptingBackend(UnityEditor.Build.NamedBuildTarget.Standalone,
            il2cpp ? ScriptingImplementation.IL2CPP : ScriptingImplementation.Mono2x);
        var standalone = UnityEditor.Build.NamedBuildTarget.Standalone;
        var stripping = Environment.GetEnvironmentVariable("TEST_STRIPPING");
        if (stripping != "default")
            PlayerSettings.SetManagedStrippingLevel(standalone, (ManagedStrippingLevel)Enum.Parse(typeof(ManagedStrippingLevel), stripping, true));
        Debug.Log("INFO standalone stripping " + PlayerSettings.GetManagedStrippingLevel(standalone));
        if (il2cpp)
        {
            // The macOS extension isn't referenced by the project's script assembly.
            var settings = Type.GetType("UnityEditor.OSXStandalone.UserBuildSettings, UnityEditor.OSXStandalone.Extensions", true);
            var architecture = settings.GetProperty("architecture");
            architecture.SetValue(null, Enum.Parse(architecture.PropertyType, "ARM64", true));
        }
#endif
        var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene);
        new GameObject("Probe").AddComponent<PlayerTest>();
        EditorSceneManager.SaveScene(scene, "Assets/Probe.unity");
        var report = BuildPipeline.BuildPlayer(new BuildPlayerOptions {
            scenes = new[] { scene.path }, locationPathName = Environment.GetEnvironmentVariable("TEST_APP"),
            target = target, extraScriptingDefines = new[] { "DUCKPANEL_PLAYER_TEST" }
        });
        if (report.summary.result != UnityEditor.Build.Reporting.BuildResult.Succeeded) EditorApplication.Exit(1);
    }
#endif

#if UNITY_IOS && !UNITY_EDITOR
    const string FaultLibrary = "__Internal";
    [DllImport(FaultLibrary)] static extern void fault_handlers(int installed);
#elif UNITY_ANDROID && !UNITY_EDITOR
    const string FaultLibrary = "__Internal";
    [DllImport(FaultLibrary)] static extern void dp_uninstall();
    [DllImport(FaultLibrary)] static extern void fault_abort();
    AndroidJavaObject activity;
    string launch;
    System.Threading.Tasks.Task flush;
#else
    const string FaultLibrary = "playerfault";
#endif
    [DllImport(FaultLibrary)] static extern void fault_write();
    [DllImport(FaultLibrary)] static extern void fault_worker();
    [DllImport(FaultLibrary)] static extern int fault_stack(int depth);

    string scenario;
    double start;
    bool ran;
    object missing;

    void Start()
    {
#if UNITY_IOS && !UNITY_EDITOR
        fault_handlers(0);
        scenario = Environment.GetEnvironmentVariable("DP_CASE");
        var endpoint = Environment.GetEnvironmentVariable("DP_ENDPOINT");
        // Allow for slow simulator frames outside the timed hang and recovery probes.
        int hangMs = scenario == "hang" || scenario == "kill" || scenario == "recover" ? 2000 : 10000;
#elif UNITY_ANDROID && !UNITY_EDITOR
        using var player = new AndroidJavaClass("com.unity3d.player.UnityPlayer");
        activity = player.GetStatic<AndroidJavaObject>("currentActivity");
        using var intent = activity.Call<AndroidJavaObject>("getIntent");
        string Extra(string key) => intent.Call<string>("getStringExtra", key);
        scenario = Extra("probe");
        launch = Extra("launch");
        var endpoint = Extra("endpoint");
        AndroidExitRecords.IgnoreTrace = Extra("previous") == "fallback";
        bool sample = scenario == "hang" || scenario == "hangdeep" || scenario == "hangsleep" ||
                      scenario == "hangwait" || scenario == "hangkill" ||
                      (scenario == "recover" && Extra("previous") == "hangkill");
        int hangMs = sample ? 2000 : 0;
#else
        var args = Environment.GetCommandLineArgs();
        int index = Array.IndexOf(args, "-probe");
        scenario = args[index + 1];
        var endpoint = args[index + 2];
        const int hangMs = 2000;
#endif
        var client = DuckpanelUnity.Init("probe", new DuckpanelOptions {
#if UNITY_ANDROID && !UNITY_EDITOR
            CaptureErrors = scenario != "disabled",
#endif
            Endpoint = endpoint, FlushAt = 1, HangErrorMs = scenario == "disabled" ? 0 : hangMs
        });
        if (scenario == "deliver")
        {
            client.Track("deliver_check", new Dictionary<string, object> { ["n"] = 1 });
            client.Track("deliver_anon", new { a = 2 });
            client.Track("deliver_enum", new { difficulty = Difficulty.Hard });
        }
        else
            client.Track("ready");
#if UNITY_IOS && !UNITY_EDITOR
        fault_handlers(1);
#endif
        start = Time.realtimeSinceStartupAsDouble;
    }

    void Update()
    {
        if (Time.realtimeSinceStartupAsDouble - start < 1) return;
        if (ran)
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            if (Time.realtimeSinceStartupAsDouble - start > 2)
            {
                flush ??= DuckpanelUnity.Client.FlushAsync();
                if (flush.IsCompletedSuccessfully && launch != null)
                {
                    Debug.Log("DONE " + launch);
                    launch = null;
                }
            }
#else
            if (Time.realtimeSinceStartupAsDouble - start > 2) Application.Quit();
#endif
            return;
        }
        ran = true;
#if UNITY_ANDROID && !UNITY_EDITOR
        Debug.Log("READY " + launch + " lookup=" + AndroidExitRecords.LookupRan);
#else
        Debug.Log("Running " + scenario);
#endif
        switch (scenario)
        {
            case "marshal": Marshal.WriteInt32(IntPtr.Zero, 1); break;
            case "main": fault_write(); break;
            case "worker": fault_worker(); break;
#if UNITY_ANDROID && !UNITY_EDITOR
            case "hangdeep": SpinDeep(40); break;
            case "hangkill": SpinOuter(30); break;
            case "hangoff": SpinOuter(3); break;
            case "hangsleep":
            case "hangwait":
                var gate = new object();
                var timer = System.Diagnostics.Stopwatch.StartNew();
                if (scenario == "hangsleep")
                    System.Threading.Thread.Sleep(3000);
                else
                    lock (gate) System.Threading.Monitor.Wait(gate, 3000);
                timer.Stop();
                Debug.Log($"elapsed {launch} ms={timer.ElapsedMilliseconds}");
                break;
            case "quick":
            case "fallback": fault_write(); break;
            case "bypass": dp_uninstall(); fault_write(); break;
            case "abort": fault_abort(); break;
            case "java":
                using (var crash = new AndroidJavaObject("unity.probe.Crash"))
                    activity.Call("runOnUiThread", crash);
                break;
#else
            case "abort": Utils.ForceCrash(ForcedCrashCategory.Abort); break;
#endif
            case "native-stack": fault_stack(1000000); break;
            case "managed-stack": Recurse(10000000); break;
            case "caught":
            case "churn":
                for (int i = 0; i < (scenario == "caught" ? 1 : 1000); i++)
                {
                    GC.KeepAlive(new byte[32768]);
                    try { missing.ToString(); }
                    catch (NullReferenceException) { continue; }
                    throw new InvalidOperationException();
                }
                break;
#if UNITY_ANDROID && !UNITY_EDITOR
            case "disabled":
#endif
            case "uncaught": missing.ToString(); break;
            case "hang":
#if !UNITY_ANDROID || UNITY_EDITOR
            case "disabled":
#endif
            case "kill": SpinOuter(scenario == "kill" ? 30 : 3); break;
        }
#if UNITY_ANDROID && !UNITY_EDITOR
        if (scenario.StartsWith("hang"))
        {
            var record = new System.IO.FileInfo(System.IO.Path.Combine(Application.persistentDataPath, "duckpanel", "hang.json"));
            if (record.Exists) Debug.Log($"record {launch} bytes={record.Length}");
        }
#endif
        start = Time.realtimeSinceStartupAsDouble;
    }

#if UNITY_ANDROID && !UNITY_EDITOR
    [MethodImpl(MethodImplOptions.NoInlining)]
    static int SpinDeep(int depth)
    {
        if (depth == 0) return SpinOuter(3);
        int result = SpinDeep(depth - 1);
        GC.KeepAlive(depth); // Keep the recursive call out of tail position.
        return result;
    }
#endif

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Recurse(int n) => n == 0 ? 0 : 1 + Recurse(n - 1);

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int SpinOuter(int seconds) => SpinInner(seconds) + 1;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int SpinInner(int seconds)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        int n = 0;
        while (clock.Elapsed.TotalSeconds < seconds) n++;
        return n;
    }
}
