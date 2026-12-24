using System.IO;
using UnityEngine;

namespace Duckpanel.Unity
{
    public static class DuckpanelUnity
    {
#if UNITY_WEBGL && !UNITY_EDITOR
        private static bool warned;
#endif

        private static DuckpanelBehaviour behaviour;

#if !UNITY_WEBGL || UNITY_EDITOR
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        private static void BeforeSceneLoad()
        {
            if (!behaviour) DuckpanelBehaviour.CreateEarlyHost();
        }
#endif

        public static DuckpanelClient Init(string key, DuckpanelOptions options)
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            if (!warned)
            {
                warned = true;
                Debug.LogWarning("Duckpanel does not support WebGL.");
            }
            return null;
#else
            var platform = PlatformInfo.Read();
            options = platform.Configure(options ?? new DuckpanelOptions());
            options.StorageDirectory = Path.Combine(Application.persistentDataPath, "duckpanel");
            var client = DuckpanelClient.Init(key, options);
            if (client != null && !behaviour) behaviour = DuckpanelBehaviour.Attach(client, platform.Mobile);
            return client;
#endif
        }
    }
}
