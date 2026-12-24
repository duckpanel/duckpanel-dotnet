using UnityEngine;
#if UNITY_EDITOR
using UnityEditor;
#endif

namespace Duckpanel.Unity
{
    [DefaultExecutionOrder(int.MinValue)]
    internal sealed class DuckpanelBehaviour : MonoBehaviour
    {
        private DuckpanelClient client;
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

        internal static DuckpanelBehaviour Attach(DuckpanelClient client)
        {
            var host = new GameObject("Duckpanel");
            if (Application.isPlaying) Object.DontDestroyOnLoad(host);
            else host.hideFlags = HideFlags.HideAndDontSave;
            var behaviour = host.AddComponent<DuckpanelBehaviour>();
            behaviour.client = client;
#if UNITY_EDITOR
            EditorApplication.pauseStateChanged += behaviour.EditorPauseChanged;
#endif
            if (client.ErrorsEnabled)
            {
                behaviour.LogHandler = new UnityLog(client).Handle;
                Application.logMessageReceivedThreaded += behaviour.LogHandler;
            }
            return behaviour;
        }

        private void OnDestroy()
        {
#if UNITY_EDITOR
            EditorApplication.pauseStateChanged -= EditorPauseChanged;
#endif
            if (LogHandler != null) Application.logMessageReceivedThreaded -= LogHandler;
        }

        private void Update() => Tick(client.MonotonicNow(), Time.frameCount);

        internal void Tick(double now, int frame)
        {
            if (client.IsClosed) return;
            double ms = now - last;
            bool consecutive = frame == lastFrame + 1;
            last = now;
            lastFrame = frame;
            if (!consecutive || double.IsNaN(ms) || paused || unfocused || editorPaused) return;
            bool hang = ms >= client.HangThreshold;
            if (hang && DebuggerAttached()) return;
            if (client.Measures(PerformanceKind.Frames)) client.RecordFrame(ms);
            if (hang && client.Measures(PerformanceKind.Hangs)) client.RecordHang(ms);
        }

#if UNITY_EDITOR
        internal void EditorPauseChanged(PauseState state)
        {
            editorPaused = state == PauseState.Paused;
            if (!editorPaused) last = double.NaN;
        }
#endif

        internal void OnApplicationPause(bool paused)
        {
            this.paused = paused;
            if (paused) client?.SaveAndFlush();
            else last = double.NaN;
        }

        internal void OnApplicationFocus(bool focused)
        {
            unfocused = !focused;
            if (!focused) client?.SaveAndFlush();
            else last = double.NaN;
        }

        internal void OnApplicationQuit() => client?.SaveAndFlush();
    }
}
