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
#else
        const BuildTarget target = BuildTarget.StandaloneOSX;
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
        var report = BuildPipeline.BuildPlayer(new[] { scene.path }, Environment.GetEnvironmentVariable("TEST_APP"),
            target, BuildOptions.None);
        if (report.summary.result != UnityEditor.Build.Reporting.BuildResult.Succeeded) EditorApplication.Exit(1);
    }
#endif

#if UNITY_IOS && !UNITY_EDITOR
    const string FaultLibrary = "__Internal";
    [DllImport(FaultLibrary)] static extern void fault_handlers(int installed);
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
#else
        var args = Environment.GetCommandLineArgs();
        int index = Array.IndexOf(args, "-probe");
        scenario = args[index + 1];
        var endpoint = args[index + 2];
        const int hangMs = 2000;
#endif
        var client = DuckpanelUnity.Init("probe", new DuckpanelOptions {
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
            if (Time.realtimeSinceStartupAsDouble - start > 2) Application.Quit();
            return;
        }
        ran = true;
        Debug.Log("Running " + scenario);
        switch (scenario)
        {
            case "marshal": Marshal.WriteInt32(IntPtr.Zero, 1); break;
            case "main": fault_write(); break;
            case "worker": fault_worker(); break;
            case "abort": Utils.ForceCrash(ForcedCrashCategory.Abort); break;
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
            case "uncaught": missing.ToString(); break;
            case "hang":
            case "disabled":
            case "kill": SpinOuter(scenario == "kill" ? 30 : 3); break;
        }
        start = Time.realtimeSinceStartupAsDouble;
    }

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
