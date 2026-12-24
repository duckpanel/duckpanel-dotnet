using UnityEngine;
using UnityEngine.SceneManagement;
#if UNITY_EDITOR
using UnityEditor;
#endif

namespace Duckpanel.Unity
{
    [DefaultExecutionOrder(int.MinValue)]
    internal sealed class DuckpanelBehaviour : MonoBehaviour
    {
        private static DuckpanelBehaviour earlyHost;
        private DuckpanelClient client;
        private NativeCrashes native;
        private bool coldMeasured;
        private int? firstFrame;
        private double? coldMs;
        private double loadStart, warmStart;
        private int? loadFrame, warmFrame;
        private bool Active => !paused && !unfocused && !editorPaused;

        internal bool Mobile;
        internal System.Func<int> FrameCount = () => Time.frameCount;
        internal System.Func<double> SinceStartMs = () => Time.realtimeSinceStartupAsDouble * 1000;

        private double last = double.NaN;
        private int lastFrame;
        private bool paused;
        private bool unfocused;
#if UNITY_EDITOR
        private bool editorPaused;
#else
        private const bool editorPaused = false;
#endif

        internal System.Func<bool> DebuggerAttached = () => System.Diagnostics.Debugger.IsAttached;

        internal Application.LogCallback LogHandler { get; private set; }

        private static DuckpanelBehaviour CreateHost()
        {
            var host = new GameObject("Duckpanel");
            if (Application.isPlaying) Object.DontDestroyOnLoad(host);
            host.hideFlags = HideFlags.HideAndDontSave;
            return host.AddComponent<DuckpanelBehaviour>();
        }

        internal static DuckpanelBehaviour CreateEarlyHost() => earlyHost = CreateHost();

        internal static DuckpanelBehaviour Attach(DuckpanelClient client, bool mobile = false, NativeCrashes native = null)
        {
            var behaviour = earlyHost ? earlyHost : CreateHost();
            behaviour.Mobile = mobile;
            behaviour.client = client;
            behaviour.native = native;
#if UNITY_EDITOR
            EditorApplication.pauseStateChanged += behaviour.EditorPauseChanged;
#endif
            if (client.ErrorsEnabled || client.LogsEnabled)
            {
                behaviour.LogHandler = new UnityLog(client).Handle;
                Application.logMessageReceivedThreaded += behaviour.LogHandler;
            }
            var name = SceneManager.GetActiveScene().name;
            if (!string.IsNullOrEmpty(name)) client.Screen(name);
            SceneManager.activeSceneChanged += behaviour.ActiveSceneChanged;
            behaviour.SendColdStart();
            return behaviour;
        }

        private void ActiveSceneChanged(Scene previous, Scene next) => SceneChanged(next.name, Time.frameCount);

        internal void SceneChanged(string name, int frame)
        {
            client.Screen(name);
            loadFrame = null;
            if (!Active || !client.Measures(PerformanceKind.ScreenLoad)) return;
            loadStart = client.MonotonicNow();
            loadFrame = frame;
        }

        private void SendColdStart()
        {
            if (client == null || !coldMs.HasValue) return;
            // Attach can precede storage initialization. The worker checks consent and AppStart.
            client.RecordAppStart(coldMs.Value, "cold");
            coldMs = null;
        }

        private void OnDestroy()
        {
            if (ReferenceEquals(this, earlyHost)) earlyHost = null;
            SceneManager.activeSceneChanged -= ActiveSceneChanged;
#if UNITY_EDITOR
            EditorApplication.pauseStateChanged -= EditorPauseChanged;
#endif
            if (LogHandler != null) Application.logMessageReceivedThreaded -= LogHandler;
        }

        private static readonly WaitForEndOfFrame EndOfFrame = new();
        private bool capturing;

        private void OnDisable() => capturing = false;

        internal void Update()
        {
            Tick(client?.MonotonicNow() ?? 0, Time.frameCount);
            if (!capturing && Screenshots.Pending && client != null && !client.IsClosed)
                StartCoroutine(Capture());
        }

        private System.Collections.IEnumerator Capture()
        {
            capturing = true;
            yield return EndOfFrame;
            capturing = false;
            Screenshots.Capture(client);
        }

        internal void Tick(double now, int frame)
        {
            if (client != null && client.IsClosed) return;
            native?.Tick(Active);
            if (client != null) MeasureFrame(now, frame);
            if (ReferenceEquals(this, earlyHost) && !coldMeasured)
            {
                firstFrame ??= frame;
                if (frame > firstFrame)
                {
                    coldMeasured = true;
                    coldMs = SinceStartMs();
                    SendColdStart();
                }
            }
            if (client == null) return;
            if (Active && frame > warmFrame)
            {
                warmFrame = null;
                client.RecordAppStart(now - warmStart, "warm");
            }
            if (Active && frame > loadFrame)
            {
                loadFrame = null;
                client.RecordScreenLoad(now - loadStart);
            }
        }

        private void UpdateWatchdog()
        {
            var watchdog = native?.Watchdog;
            if (Active) watchdog?.Resume();
            else watchdog?.Pause();
        }

        private void MeasureFrame(double now, int frame)
        {
            double ms = now - last;
            bool consecutive = frame == lastFrame + 1;
            last = now;
            lastFrame = frame;
            if (!consecutive || double.IsNaN(ms) || !Active) return;
            bool hang = ms >= client.HangThreshold;
            if (hang && DebuggerAttached()) return;
            if (client.Measures(PerformanceKind.Frames)) client.RecordFrame(ms);
            if (hang && client.Measures(PerformanceKind.Hangs)) client.RecordHang(ms);
        }

#if UNITY_EDITOR
        internal void EditorPauseChanged(PauseState state)
        {
            editorPaused = state == PauseState.Paused;
            UpdateWatchdog();
            if (!editorPaused) last = double.NaN;
        }
#endif

        internal void OnApplicationPause(bool paused)
        {
            this.paused = paused;
            UpdateWatchdog();
            warmFrame = null;
            if (paused) client?.SaveAndFlush();
            else
            {
                last = double.NaN;
                if (Mobile && client != null && client.Measures(PerformanceKind.AppStart))
                {
                    warmStart = client.MonotonicNow();
                    warmFrame = FrameCount();
                }
            }
        }

        internal void OnApplicationFocus(bool focused)
        {
            unfocused = !focused;
            UpdateWatchdog();
            if (!focused) client?.SaveAndFlush();
            else last = double.NaN;
        }

        internal void OnApplicationQuit() => client?.SaveAndFlush();
    }
}
