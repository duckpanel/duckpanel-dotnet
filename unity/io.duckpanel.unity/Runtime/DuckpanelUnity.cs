using System.IO;
using UnityEngine;
using UnityEngine.Networking;

namespace Duckpanel.Unity
{
    public static class DuckpanelUnity
    {
#if UNITY_WEBGL && !UNITY_EDITOR
        private static bool warned;
#endif

        private static DuckpanelBehaviour behaviour;
        internal static DuckpanelClient Client;
        private static bool warnedBeforeInit;

        public static UnityWebRequestAsyncOperation Send(UnityWebRequest request)
        {
            var client = Client;
            if (client == null && !warnedBeforeInit)
            {
                warnedBeforeInit = true;
                Debug.LogWarning("duckpanel: Send before Init, call not measured");
            }
            if (client == null || !client.Measures(PerformanceKind.Network))
                return request.SendWebRequest();

            var url = request.url;
            var method = request.method;
            var start = client.MonotonicNow();
            var operation = request.SendWebRequest();
            operation.completed += _ =>
            {
                int? status;
                try
                {
                    status = request.result == UnityWebRequest.Result.ConnectionError
                        ? null : (int)request.responseCode;
                }
                catch (System.Exception) { return; } // The caller disposed the request.
                client.MeasureCall(url, method, client.MonotonicNow() - start, status);
            };
            return operation;
        }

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
            Screenshots.Configure(options);
            options.StorageDirectory = Path.Combine(Application.persistentDataPath, "duckpanel");
            var native = DuckpanelClient.GetDefault(_ => { }) == null ? new NativeCrashes() : null;
            var client = native == null ? DuckpanelClient.Init(key, options)
                : native.Init(key, options, DuckpanelClient.Init);
            if (client != null && !behaviour) behaviour = DuckpanelBehaviour.Attach(client, platform.Mobile, native);
            Client = client;
            return client;
#endif
        }
    }
}
