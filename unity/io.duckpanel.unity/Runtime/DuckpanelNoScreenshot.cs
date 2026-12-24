using System.Threading;
using UnityEngine;

namespace Duckpanel.Unity
{
    /// <summary>Prevents screenshots while this component is active and enabled.</summary>
    [ExecuteAlways]
    public sealed class DuckpanelNoScreenshot : MonoBehaviour
    {
        private static int active;
        internal static bool Shown => Volatile.Read(ref active) != 0;
        private void OnEnable() => Interlocked.Increment(ref active);
        private void OnDisable() => Interlocked.Decrement(ref active);
    }
}
