using UnityEngine;

namespace Duckpanel.Unity
{
    internal sealed class DuckpanelBehaviour : MonoBehaviour
    {
        private DuckpanelClient client;

        internal Application.LogCallback LogHandler { get; private set; }

        internal static DuckpanelBehaviour Attach(DuckpanelClient client)
        {
            var host = new GameObject("Duckpanel");
            if (Application.isPlaying) Object.DontDestroyOnLoad(host);
            else host.hideFlags = HideFlags.HideAndDontSave;
            var behaviour = host.AddComponent<DuckpanelBehaviour>();
            behaviour.client = client;
            if (client.ErrorsEnabled)
            {
                behaviour.LogHandler = new UnityLog(client).Handle;
                Application.logMessageReceivedThreaded += behaviour.LogHandler;
            }
            return behaviour;
        }

        private void OnDestroy()
        {
            if (LogHandler != null) Application.logMessageReceivedThreaded -= LogHandler;
        }

        internal void OnApplicationPause(bool paused)
        {
            if (paused) client?.SaveAndFlush();
        }

        internal void OnApplicationFocus(bool focused)
        {
            if (!focused) client?.SaveAndFlush();
        }

        internal void OnApplicationQuit() => client?.SaveAndFlush();
    }
}
