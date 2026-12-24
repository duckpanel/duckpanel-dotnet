using System.Collections.Generic;
using UnityEngine;

namespace Duckpanel.Unity
{
    /// <summary>Blacks out this UI region or renderer in masked screenshots.</summary>
    [ExecuteAlways]
    public sealed class DuckpanelMask : MonoBehaviour
    {
        internal static readonly List<DuckpanelMask> Active = new();
        private void OnEnable() => Active.Add(this);
        private void OnDisable() => Active.Remove(this);
    }
}
