using System.Collections.Generic;
using UnityEngine;

namespace Duckpanel.Unity
{
    /// <summary>Prevents screenshots while this component is active and enabled.</summary>
    [ExecuteAlways]
    public sealed class DuckpanelNoScreenshot : MonoBehaviour
    {
        private static readonly List<DuckpanelNoScreenshot> Active = new();
        internal static bool Shown => Active.Count != 0;
        private void OnEnable() => Active.Add(this);
        private void OnDisable() => Active.Remove(this);
    }
}
