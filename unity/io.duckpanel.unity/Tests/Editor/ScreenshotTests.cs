using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine.TestTools.Constraints;
using Is = UnityEngine.TestTools.Constraints.Is;
using TMPro;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.UI;
using UnityEngine.UIElements;
using Image = UnityEngine.UI.Image;

namespace Duckpanel.Unity.Tests
{
    public class ScreenshotTests
    {
        private readonly Stack<Object> objects = new();
        private readonly List<Camera> cameras = new();

        private T Keep<T>(T obj) where T : Object
        {
            objects.Push(obj);
            return obj;
        }

        [Test]
        public void BatchModeHasNoSource()
        {
            Assume.That(Application.isBatchMode);
            var warnings = new List<string>();
            var options = new DuckpanelOptions
            {
                StorageDirectory = System.IO.Path.Combine(Application.temporaryCachePath, System.Guid.NewGuid().ToString()),
                AttachScreenshot = true, Logger = warnings.Add, Endpoint = "http://127.0.0.1:1"
            };
            Screenshots.Configure(options);
            Assert.IsNull(options.ScreenshotSource);
            var client = new DuckpanelClient(System.Guid.NewGuid().ToString(), options);
            client.DisposeAsync().AsTask().GetAwaiter().GetResult();
            if (System.IO.Directory.Exists(options.StorageDirectory))
                System.IO.Directory.Delete(options.StorageDirectory, true);
            Assert.AreEqual(1, warnings.FindAll(w => w == "duckpanel: screenshots are not available here").Count);
        }

        [Test]
        public void OnlyOneRequestCanWaitAndIdleUpdateDoesNotAllocate()
        {
            var original = Screenshots.CanCapture;
            try
            {
                Screenshots.CanCapture = () => true;
                var options = new DuckpanelOptions { AttachScreenshot = true };
                Screenshots.Configure(options);
                Assert.IsNotNull(options.ScreenshotSource);
                var host = Keep(new GameObject()).AddComponent<DuckpanelBehaviour>();
                host.Update();
                Assert.That(() => { for (int i = 0; i < 100; i++) host.Update(); }, Is.Not.AllocatingGCMemory());
                var first = new ScreenshotRequest(true, (_, _, _) => Assert.Fail());
                options.ScreenshotSource(first);
                bool rejected = false;
                options.ScreenshotSource(new ScreenshotRequest(true, (_, bytes, _) => rejected = bytes == null));
                Assert.IsTrue(rejected);
                Assert.AreSame(first, Screenshots.Take());
            }
            finally
            {
                Screenshots.Take();
                Screenshots.CanCapture = original;
            }
        }

        [SetUp]
        public void Setup()
        {
            while (Camera.main != null)
            {
                var camera = Camera.main;
                cameras.Add(camera);
                camera.enabled = false;
            }
        }

        [TearDown]
        public void Cleanup()
        {
            while (objects.Count > 0) Object.DestroyImmediate(objects.Pop());
            foreach (var camera in cameras) camera.enabled = true;
            cameras.Clear();
        }

        private Camera MainCamera()
        {
            var camera = Keep(new GameObject("camera")).AddComponent<Camera>();
            camera.tag = "MainCamera";
            camera.orthographic = true;
            camera.orthographicSize = 240;
            camera.clearFlags = CameraClearFlags.SolidColor;
            camera.backgroundColor = Color.blue;
            return camera;
        }

        private Canvas MakeCanvas(RenderMode mode)
        {
            var canvas = Keep(new GameObject("canvas")).AddComponent<Canvas>();
            canvas.renderMode = mode;
            return canvas;
        }

        private static GameObject Box(Canvas canvas, int x, Color color)
        {
            var box = new GameObject("box", typeof(RectTransform));
            var rect = (RectTransform)box.transform;
            rect.SetParent(canvas.transform, false);
            rect.anchorMin = rect.anchorMax = rect.pivot = Vector2.zero;
            rect.anchoredPosition = new Vector2(x, 20);
            rect.sizeDelta = new Vector2(60, 40);
            box.AddComponent<Image>().color = color;
            return box;
        }

        [Test]
        public void NoScreenshotRequiresAnActiveMarker()
        {
            var first = Keep(new GameObject("first")).AddComponent<DuckpanelNoScreenshot>();
            var second = Keep(new GameObject("second")).AddComponent<DuckpanelNoScreenshot>();
            first.enabled = false;
            Assert.IsTrue(DuckpanelNoScreenshot.Shown);
            second.gameObject.SetActive(false);
            Assert.IsFalse(DuckpanelNoScreenshot.Shown);
        }

        [Test]
        public void OverlayMasksOnlyActiveRegions()
        {
            var canvas = MakeCanvas(RenderMode.ScreenSpaceOverlay);
            var scaler = canvas.gameObject.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = canvas.renderingDisplaySize / 2;
            var marker = Box(canvas, 10, Color.red).AddComponent<DuckpanelMask>();
            var input = Box(canvas, 90, Color.yellow).AddComponent<InputField>();
            var tmp = Box(canvas, 170, Color.cyan).AddComponent<TMP_InputField>();
            Canvas.ForceUpdateCanvases();
            Assert.AreEqual(2, canvas.scaleFactor);
            CollectionAssert.AreEquivalent(new[] {
                new RectInt(19, 39, 122, 82), new RectInt(179, 39, 122, 82),
                new RectInt(339, 39, 122, 82)
            }, Screenshots.MaskRects(640, 480));
            CollectionAssert.AreEqual(new[] { new RectInt(19, 39, 81, 41) },
                Screenshots.MaskRects(100, 80));
            marker.enabled = false;
            input.enabled = false;
            tmp.gameObject.SetActive(false);
            Assert.IsEmpty(Screenshots.MaskRects(640, 480));
        }

        [Test]
        public void RendererRequiresCameraAndCannotStraddleIt()
        {
            var cube = Keep(GameObject.CreatePrimitive(PrimitiveType.Cube));
            cube.AddComponent<DuckpanelMask>();
            Assert.IsNull(Screenshots.MaskRects(640, 480));
            MainCamera();
            cube.transform.position = Vector3.back;
            Assert.IsEmpty(Screenshots.MaskRects(640, 480));
            cube.transform.position = Vector3.zero;
            Assert.IsNull(Screenshots.MaskRects(640, 480));
        }

        [Test]
        public void UnknownRegionFailsClosed()
        {
            Keep(new GameObject("unknown")).AddComponent<DuckpanelMask>();
            Assert.IsNull(Screenshots.MaskRects(640, 480));
        }

        [Test]
        public void WorldCanvasRequiresCamera()
        {
            Box(MakeCanvas(RenderMode.WorldSpace), 0, Color.red).AddComponent<DuckpanelMask>();
            Assert.IsNull(Screenshots.MaskRects(640, 480));
        }

        [Test]
        public void WorldCanvasCannotStraddleCamera()
        {
            MainCamera();
            var canvas = MakeCanvas(RenderMode.WorldSpace);
            var box = Box(canvas, 0, Color.red);
            box.AddComponent<DuckpanelMask>();
            box.transform.localPosition = new Vector3(-30, -20, 0);
            canvas.transform.position = new Vector3(0, 0, 10);
            Assert.AreEqual(1, Screenshots.MaskRects(640, 480).Count);
            canvas.transform.position = new Vector3(0, 0, -10);
            Assert.IsEmpty(Screenshots.MaskRects(640, 480));
            canvas.transform.SetPositionAndRotation(Vector3.zero, Quaternion.Euler(0, 90, 0));
            Assert.IsNull(Screenshots.MaskRects(640, 480));
        }

        [Test]
        public void ToolkitTextFieldFailsClosed()
        {
            var settings = Keep(ScriptableObject.CreateInstance<PanelSettings>());
            var doc = Keep(new GameObject("document")).AddComponent<UIDocument>();
            doc.panelSettings = settings;
            var field = new TextField();
            doc.rootVisualElement.Add(field);
            Assert.AreSame(field, doc.rootVisualElement.Q<TextField>());
            Assert.IsNull(Screenshots.MaskRects(640, 480));

            doc.rootVisualElement.Remove(field);
            var input = new VisualElement();
            input.AddToClassList("unity-text-input");
            doc.rootVisualElement.Add(input);
            Assert.IsNull(Screenshots.MaskRects(640, 480));
            doc.rootVisualElement.Add(field);
            doc.enabled = false;
            Assert.IsEmpty(Screenshots.MaskRects(640, 480));
        }

        [Test]
        public void MasksBeforeScalingAndEncodesJpeg()
        {
            var pixels = new Color32[2560 * 1600];
            System.Array.Fill(pixels, (Color32)Color.white);
            var jpeg = Screenshots.Process(pixels, 2560, 1600, new() { new RectInt(0, 0, 1, 1600) });
            Assert.AreEqual((Color32)Color.black, pixels[0]);
            Assert.AreEqual((Color32)Color.white, pixels[1]);
            Assert.LessOrEqual(jpeg.Length, 307200);
            Assert.AreEqual(0xff, jpeg[0]);
            Assert.AreEqual(0xd8, jpeg[1]);
            var decoded = Keep(new Texture2D(2, 2));
            Assert.IsTrue(decoded.LoadImage(jpeg));
            Assert.AreEqual(1280, decoded.width);
            Assert.AreEqual(800, decoded.height);
            Assert.That(decoded.GetPixel(0, 0).r, NUnit.Framework.Is.EqualTo(0.5f).Within(0.08f));
        }

        private static bool Near(Color32 a, Color32 b) =>
            Mathf.Abs(a.r - b.r) <= 40 && Mathf.Abs(a.g - b.g) <= 40 && Mathf.Abs(a.b - b.b) <= 40;

        [Test]
        public void MasksRealPixels()
        {
            Assume.That(SystemInfo.graphicsDeviceType != GraphicsDeviceType.Null);
            var target = Keep(new RenderTexture(640, 480, 24));
            var camera = MainCamera();
            camera.targetTexture = target;
            var canvas = MakeCanvas(RenderMode.ScreenSpaceCamera);
            canvas.worldCamera = camera;
            canvas.planeDistance = 5;
            Box(canvas, 10, Color.red).AddComponent<DuckpanelMask>();
            Box(canvas, 90, Color.yellow).AddComponent<InputField>();
            Box(canvas, 170, Color.cyan).AddComponent<TMP_InputField>();
            Box(canvas, 250, Color.green);

            var world = MakeCanvas(RenderMode.WorldSpace);
            world.worldCamera = camera;
            ((RectTransform)world.transform).sizeDelta = new Vector2(640, 480);
            world.transform.position = Vector3.forward * 10;
            world.transform.localScale = Vector3.one;
            Box(world, 330, Color.magenta).AddComponent<DuckpanelMask>();
            var orange = new Color(1, 0.5f, 0);
            var material = Keep(new Material(Shader.Find("Unlit/Color")) { color = orange });
            var cube = Keep(GameObject.CreatePrimitive(PrimitiveType.Cube));
            cube.transform.position = new Vector3(120, 40, 100);
            cube.transform.localScale = Vector3.one * 40;
            cube.GetComponent<Renderer>().sharedMaterial = material;
            cube.AddComponent<DuckpanelMask>();

            var texture = Keep(new Texture2D(640, 480, TextureFormat.RGBA32, false));
            var previous = RenderTexture.active;
            try
            {
                Canvas.ForceUpdateCanvases();
                camera.Render();
                RenderTexture.active = target;
                texture.ReadPixels(new Rect(0, 0, 640, 480), 0, 0);
                texture.Apply();
            }
            finally { RenderTexture.active = previous; }

            var pixels = texture.GetPixels32();
            Color32[] secrets = { Color.red, Color.yellow, Color.cyan, Color.magenta, orange };
            foreach (var color in secrets)
                Assert.IsTrue(System.Array.Exists(pixels, p => Near(p, color)), $"Missing {color}");
            var rects = Screenshots.MaskRects(640, 480);
            Assert.AreEqual(5, rects.Count);
            Assert.IsNotNull(Screenshots.Process(pixels, 640, 480, rects));
            foreach (var rect in rects)
                foreach (var point in rect.allPositionsWithin)
                    Assert.AreEqual((Color32)Color.black, pixels[point.y * 640 + point.x]);
            foreach (var color in secrets)
                Assert.IsFalse(System.Array.Exists(pixels, p => Near(p, color)), $"Leaked {color}");
            Assert.IsTrue(Near(pixels[40 * 640 + 280], Color.green));
        }
    }
}
