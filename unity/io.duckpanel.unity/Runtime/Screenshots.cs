using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
#if DUCKPANEL_UGUI
using UnityEngine.UI;
#endif
#if DUCKPANEL_UITK
using UnityEngine.UIElements;
#endif

namespace Duckpanel.Unity
{
    internal static class Screenshots
    {
        private static readonly HashSet<string> Warned = new();

        private static bool Reject(string reason)
        {
            if (Warned.Add(reason)) Debug.LogWarning("duckpanel: screenshot skipped: " + reason);
            return false;
        }

        internal static List<RectInt> MaskRects(int screenW, int screenH)
        {
#if DUCKPANEL_UITK
#if UNITY_6000_5_OR_NEWER
            var documents = UnityEngine.Object.FindObjectsByType<UIDocument>();
#elif UNITY_2022_2_OR_NEWER
            var documents = UnityEngine.Object.FindObjectsByType<UIDocument>(FindObjectsSortMode.None);
#else
            var documents = UnityEngine.Object.FindObjectsOfType<UIDocument>();
#endif
            foreach (var document in documents)
            {
                if (!document.enabled || !document.gameObject.activeInHierarchy) continue;
                var root = document.rootVisualElement;
                if (root != null && (root.Q(className: "unity-text-input") != null || root.Q<TextField>() != null))
                {
                    Reject("UI Toolkit text input");
                    return null;
                }
            }
#endif
            var rects = new List<RectInt>();
            foreach (var marker in DuckpanelMask.Active)
                if (!Add(marker.transform)) return null;
#if DUCKPANEL_UGUI
            foreach (var selectable in Selectable.allSelectablesArray)
            {
                if (selectable is InputField
#if DUCKPANEL_TMP
                    || selectable is TMPro.TMP_InputField
#endif
                )
                    if (!Add(selectable.transform)) return null;
            }
#endif
            return rects;

            bool Add(Transform target)
            {
                var min = Vector2.positiveInfinity;
                var max = Vector2.negativeInfinity;
                void Include(Vector2 point)
                {
                    min = Vector2.Min(min, point);
                    max = Vector2.Max(max, point);
                }

#if DUCKPANEL_UI || DUCKPANEL_UGUI
                if (target is RectTransform rect)
                {
                    var canvas = rect.GetComponentInParent<Canvas>()?.rootCanvas;
                    if (!canvas) return Reject("mask has no canvas");
                    var camera = canvas.renderMode == RenderMode.ScreenSpaceOverlay ? null : canvas.worldCamera;
                    if (canvas.renderMode == RenderMode.WorldSpace && !camera)
                    {
                        camera = Camera.main;
                        if (!camera) return Reject("world canvas has no camera");
                    }
                    var corners = new Vector3[4];
                    rect.GetWorldCorners(corners);
                    foreach (var corner in corners)
                        Include(RectTransformUtility.WorldToScreenPoint(camera, corner));
                }
                else
#endif
                {
                    if (!target.TryGetComponent<Renderer>(out var renderer))
                        return Reject("mask has no UI region or renderer");
                    var camera = Camera.main;
                    if (!camera) return Reject("renderer has no main camera");
                    var bounds = renderer.bounds;
                    int behind = 0;
                    for (int i = 0; i < 8; i++)
                    {
                        var point = camera.WorldToScreenPoint(new Vector3(
                            (i & 1) == 0 ? bounds.min.x : bounds.max.x,
                            (i & 2) == 0 ? bounds.min.y : bounds.max.y,
                            (i & 4) == 0 ? bounds.min.z : bounds.max.z));
                        if (point.z <= 0) behind++;
                        Include(point);
                    }
                    if (behind == 8) return true;
                    if (behind != 0) return Reject("masked renderer crosses camera plane");
                }

                int x = Mathf.Max(0, Mathf.FloorToInt(min.x) - 1);
                int y = Mathf.Max(0, Mathf.FloorToInt(min.y) - 1);
                int right = Mathf.Min(screenW, Mathf.CeilToInt(max.x) + 1);
                int top = Mathf.Min(screenH, Mathf.CeilToInt(max.y) + 1);
                if (right > x && top > y) rects.Add(new RectInt(x, y, right - x, top - y));
                return true;
            }
        }

        internal static byte[] Process(Color32[] pixels, int w, int h, List<RectInt> rects)
        {
#if DUCKPANEL_IMAGECONVERSION
            var black = new Color32(0, 0, 0, 255);
            foreach (var rect in rects)
                for (int y = rect.y; y < rect.yMax; y++)
                    Array.Fill(pixels, black, y * w + rect.x, rect.width);

            int longest = Math.Max(w, h);
            if (longest > 1280)
            {
                int width = Math.Max(1, (int)Math.Round(w * 1280.0 / longest));
                int height = Math.Max(1, (int)Math.Round(h * 1280.0 / longest));
                pixels = Scale(pixels, w, h, width, height);
                w = width;
                h = height;
            }
            return DuckpanelClient.FitScreenshot(step => ImageConversion.EncodeArrayToJPG(
                pixels, GraphicsFormat.R8G8B8A8_UNorm, (uint)w, (uint)h, 0, step == 0 ? 75 : 40));
#else
            return null;
#endif
        }

        // Weight edge pixels by the fraction covered by each output pixel.
        private static Color32[] Scale(Color32[] pixels, int w, int h, int width, int height)
        {
            var result = new Color32[width * height];
            for (int y = 0; y < height; y++)
            {
                double bottom = y * (double)h / height, top = (y + 1) * (double)h / height;
                for (int x = 0; x < width; x++)
                {
                    double left = x * (double)w / width, right = (x + 1) * (double)w / width;
                    double r = 0, g = 0, b = 0;
                    for (int row = (int)bottom; row < top; row++)
                    {
                        double dy = Math.Min(top, row + 1) - Math.Max(bottom, row);
                        for (int col = (int)left; col < right; col++)
                        {
                            double weight = dy * (Math.Min(right, col + 1) - Math.Max(left, col));
                            var pixel = pixels[row * w + col];
                            r += pixel.r * weight;
                            g += pixel.g * weight;
                            b += pixel.b * weight;
                        }
                    }
                    double area = (right - left) * (top - bottom);
                    result[y * width + x] = new Color32((byte)Math.Round(r / area),
                        (byte)Math.Round(g / area), (byte)Math.Round(b / area), 255);
                }
            }
            return result;
        }
    }
}
