using System;
#if UNITY_ANDROID && !UNITY_EDITOR && DUCKPANEL_ANDROIDJNI
using UnityEngine;
#endif

namespace Duckpanel.Unity
{
    internal static class AndroidExitRecords
    {
        private const int Chunk = 32768;

        internal static void CopyTrace(Func<int, int> copy)
        {
            // Preserve one overflow byte so the core can reject oversized tombstones.
            int remaining = 8 * 1024 * 1024 + 1;
            while (remaining > 0)
            {
                int count = copy(Math.Min(Chunk, remaining));
                if (count <= 0) break;
                remaining -= count;
            }
        }

#if UNITY_ANDROID && !UNITY_EDITOR && DUCKPANEL_ANDROIDJNI
#if DUCKPANEL_PLAYER_TEST
        internal static volatile bool LookupRan, IgnoreTrace;
#endif
        internal static ExitRecord Lookup(int previousPid, long start)
        {
            try
            {
#if DUCKPANEL_PLAYER_TEST
                LookupRan = true;
#endif
                // Recovery runs on the core worker.
                if (AndroidJNI.AttachCurrentThread() != 0) return null;
                try { return Find(previousPid, start); }
                finally { AndroidJNI.DetachCurrentThread(); }
            }
            catch (Exception) { return null; }
        }

        private static ExitRecord Find(int previousPid, long start)
        {
            using var version = new AndroidJavaClass("android.os.Build$VERSION");
            int api = version.GetStatic<int>("SDK_INT");
            if (api < 30) return null;
            using var application = new AndroidJavaClass("android.app.Application");
            string process = application.CallStatic<string>("getProcessName");
            using var player = new AndroidJavaClass("com.unity3d.player.UnityPlayer");
            using var activity = player.GetStatic<AndroidJavaObject>("currentActivity");
            using var manager = activity.Call<AndroidJavaObject>("getSystemService", "activity");
            using var records = manager.Call<AndroidJavaObject>("getHistoricalProcessExitReasons",
                null, previousPid, 0);
            int size = records.Call<int>("size");
            for (int i = 0; i < size; i++)
            {
                using var info = records.Call<AndroidJavaObject>("get", i);
                long time = info.Call<long>("getTimestamp");
                if (!ExitRecord.Matches(previousPid, start, process, info.Call<int>("getPid"),
                    time, info.Call<string>("getProcessName"))) continue;
                int reason = info.Call<int>("getReason");
                return new ExitRecord
                {
                    Reason = reason,
                    Description = info.Call<string>("getDescription"),
                    Time = time,
                    Importance = info.Call<int>("getImportance"),
                    Trace = reason == 6 || (reason == 5 && api >= 31) ? Trace(info) : null
                };
            }
            return null;
        }

        private static byte[] Trace(AndroidJavaObject info)
        {
            try
            {
#if DUCKPANEL_PLAYER_TEST
                if (IgnoreTrace) return null;
#endif
                using var stream = info.Call<AndroidJavaObject>("getTraceInputStream");
                if (stream == null) return null;
                try
                {
                    // Keep the mutable buffer in Java. Only the finished array crosses JNI.
                    using var channels = new AndroidJavaClass("java.nio.channels.Channels");
                    using var input = channels.CallStatic<AndroidJavaObject>("newChannel", stream);
                    using var output = new AndroidJavaObject("java.io.ByteArrayOutputStream");
                    using var sink = channels.CallStatic<AndroidJavaObject>("newChannel", output);
                    using var buffers = new AndroidJavaClass("java.nio.ByteBuffer");
                    using var buffer = buffers.CallStatic<AndroidJavaObject>("allocate", Chunk);
                    CopyTrace(limit =>
                    {
                        using var cleared = buffer.Call<AndroidJavaObject>("clear");
                        using var limited = buffer.Call<AndroidJavaObject>("limit", limit);
                        int count = input.Call<int>("read", buffer);
                        if (count <= 0) return count;
                        using var flipped = buffer.Call<AndroidJavaObject>("flip");
                        // Channels wrapping OutputStreams write the full remaining buffer.
                        if (sink.Call<int>("write", buffer) != count) throw new InvalidOperationException();
                        return count;
                    });
                    var bytes = output.Call<sbyte[]>("toByteArray");
                    var trace = new byte[bytes.Length];
                    Buffer.BlockCopy(bytes, 0, trace, 0, bytes.Length);
                    return trace;
                }
                finally { stream.Call("close"); }
            }
            catch (Exception) { return null; }
        }
#endif
    }
}
