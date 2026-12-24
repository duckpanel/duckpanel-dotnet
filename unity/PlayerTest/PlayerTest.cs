using System;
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
#if UNITY_EDITOR
    public static void Build()
    {
        PlayerSettings.companyName = "DuckpanelTests";
        PlayerSettings.productName = Environment.GetEnvironmentVariable("TEST_PRODUCT");
        PlayerSettings.SetApplicationIdentifier(UnityEditor.Build.NamedBuildTarget.Standalone,
            "unity.DuckpanelTests." + PlayerSettings.productName);
        bool il2cpp = Environment.GetEnvironmentVariable("TEST_BACKEND") == "il2cpp";
        PlayerSettings.SetScriptingBackend(UnityEditor.Build.NamedBuildTarget.Standalone,
            il2cpp ? ScriptingImplementation.IL2CPP : ScriptingImplementation.Mono2x);
        if (il2cpp)
        {
            // The macOS extension isn't referenced by the project's script assembly.
            var settings = Type.GetType("UnityEditor.OSXStandalone.UserBuildSettings, UnityEditor.OSXStandalone.Extensions", true);
            var architecture = settings.GetProperty("architecture");
            architecture.SetValue(null, Enum.Parse(architecture.PropertyType, "ARM64", true));
        }
        var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene);
        new GameObject("Probe").AddComponent<PlayerTest>();
        EditorSceneManager.SaveScene(scene, "Assets/Probe.unity");
        var report = BuildPipeline.BuildPlayer(new[] { scene.path }, Environment.GetEnvironmentVariable("TEST_APP"),
            BuildTarget.StandaloneOSX, BuildOptions.None);
        if (report.summary.result != UnityEditor.Build.Reporting.BuildResult.Succeeded) EditorApplication.Exit(1);
    }
#endif

    [DllImport("playerfault")] static extern void fault_write();
    [DllImport("playerfault")] static extern void fault_worker();
    [DllImport("playerfault")] static extern int fault_stack(int depth);

    string scenario;
    double start;
    bool ran;
    object missing;

    void Start()
    {
        var args = Environment.GetCommandLineArgs();
        int index = Array.IndexOf(args, "-probe");
        scenario = args[index + 1];
        DuckpanelUnity.Init("probe", new DuckpanelOptions {
            Endpoint = args[index + 2], FlushAt = 1, HangErrorMs = scenario == "disabled" ? 0 : 2000
        }).Track("ready");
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
