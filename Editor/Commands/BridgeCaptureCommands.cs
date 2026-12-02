using System;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace NPTP.UnityBridge.Commands
{
    /// <summary>
    /// Screenshots, so a client can actually look at what it changed.
    /// <para>
    /// Rendering a camera into a RenderTexture, rather than asking Unity for a Game view screenshot:
    /// ScreenCapture only works in Play mode and writes its file a frame or more later, while a camera
    /// render is synchronous and works in Edit mode too. The file is on disk by the time the command
    /// answers, which is what a client polling for it needs.
    /// </para>
    /// </summary>
    internal static class BridgeCaptureCommands
    {
        [BridgeCommand("capture.camera", Mutating = true, TimeoutMilliseconds = 120000,
            Summary = "Render a camera to a PNG. Works in Edit mode and Play mode. Defaults to the main camera.")]
        [BridgeArg("camera", Summary = "Camera by name, hierarchy path or @instanceId. Defaults to Camera.main, " +
                                       "or the first enabled camera.")]
        [BridgeArg("path", Summary = "Where to write the PNG. Defaults to Library/UnityBridge/captures.")]
        [BridgeArg("width", Type = "integer", Default = "1280")]
        [BridgeArg("height", Type = "integer", Default = "720")]
        [BridgeArg("transparent", Type = "boolean", Default = "false",
            Summary = "Keep the alpha channel instead of compositing onto opaque black.")]
        public static Json CaptureCamera(Json args)
        {
            Camera camera = ResolveCamera(args["camera"].AsString());
            if (camera == null)
                throw new BridgeCommandException(
                    "No camera to render. The open scene has none enabled, and none was named.",
                    Json.Object().Set("hint", "Pass 'camera', or use capture.sceneview."));

            return Render(camera, args, "camera:" + camera.name);
        }

        [BridgeCommand("capture.sceneview", Mutating = true, TimeoutMilliseconds = 120000,
            Summary = "Render the Scene view's camera to a PNG. Useful when the scene has no game camera, " +
                      "or to see the editing viewpoint.")]
        [BridgeArg("path")]
        [BridgeArg("width", Type = "integer", Default = "1280")]
        [BridgeArg("height", Type = "integer", Default = "720")]
        public static Json CaptureSceneView(Json args)
        {
            UnityEditor.SceneView view = UnityEditor.SceneView.lastActiveSceneView;
            if (view == null || view.camera == null)
                throw new InvalidOperationException(
                    "No Scene view is open, so there is no Scene view camera to render.");

            return Render(view.camera, args, "sceneview");
        }

        [BridgeCommand("capture.gameview", Mutating = true, TimeoutMilliseconds = 120000,
            Summary = "Capture the running game while in Play mode, through Unity's own screen capture, " +
                      "which writes its file a frame or two later -- the reply says so and the caller " +
                      "polls for the path. Falls back to rendering the main camera when not playing, " +
                      "which is synchronous. Use capture.camera when you want the file to exist on " +
                      "return while playing.")]
        [BridgeArg("path")]
        [BridgeArg("superSize", Type = "integer", Default = "1",
            Summary = "Resolution multiplier for the capture.")]
        public static Json CaptureGameView(Json args)
        {
            if (!EditorApplication.isPlaying)
            {
                Camera camera = ResolveCamera(null);
                if (camera == null)
                    throw new InvalidOperationException(
                        "Not in Play mode and no camera is available. Use capture.sceneview instead.");
                return Render(camera, args, "camera:" + camera.name + " (not playing)");
            }

            string path = ResolveOutputPath(args["path"].AsString(), "gameview");
            ScreenCapture.CaptureScreenshot(path, Mathf.Clamp(args["superSize"].AsInt(1), 1, 8));

            return Json.Object()
                .Set("path", path)
                .Set("source", "ScreenCapture")
                .Set("written", File.Exists(path))
                .Set("note", "ScreenCapture writes the file asynchronously, after the next frame or two. " +
                             "Poll for the file, or use capture.camera for a synchronous render.");
        }

        private static Json Render(Camera camera, Json args, string source)
        {
            int width = Mathf.Clamp(args["width"].AsInt(1280), 16, 8192);
            int height = Mathf.Clamp(args["height"].AsInt(720), 16, 8192);
            bool transparent = args["transparent"].AsBool(false);
            string path = ResolveOutputPath(args["path"].AsString(), "capture");

            RenderTexture target = RenderTexture.GetTemporary(width, height, 24, RenderTextureFormat.ARGB32);
            RenderTexture previousTarget = camera.targetTexture;
            RenderTexture previousActive = RenderTexture.active;
            CameraClearFlags previousClear = camera.clearFlags;
            Color previousBackground = camera.backgroundColor;

            var texture = new Texture2D(width, height, transparent ? TextureFormat.RGBA32 : TextureFormat.RGB24, false);

            try
            {
                if (!transparent && camera.clearFlags == CameraClearFlags.Nothing)
                {
                    // Nothing-clear leaves whatever was in the buffer, which reads as noise in a still.
                    camera.clearFlags = CameraClearFlags.SolidColor;
                    camera.backgroundColor = previousBackground;
                }

                camera.targetTexture = target;
                camera.Render();

                RenderTexture.active = target;
                texture.ReadPixels(new Rect(0, 0, width, height), 0, 0);
                texture.Apply(false);

                byte[] png = texture.EncodeToPNG();
                string directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
                File.WriteAllBytes(path, png);

                Json result = Json.Object()
                    .Set("path", path)
                    .Set("relativePath", BridgeEnvironment.ToProjectRelativePath(path))
                    .Set("width", width)
                    .Set("height", height)
                    .Set("bytes", png.Length)
                    .Set("source", source)
                    .Set("isPlaying", EditorApplication.isPlaying);

                if (!EditorApplication.isPlaying)
                    result.Set("note", "Rendered from the Editor, not from a running game.");

                return result;
            }
            finally
            {
                camera.targetTexture = previousTarget;
                camera.clearFlags = previousClear;
                camera.backgroundColor = previousBackground;
                RenderTexture.active = previousActive;
                RenderTexture.ReleaseTemporary(target);
                UnityEngine.Object.DestroyImmediate(texture);
            }
        }

        private static Camera ResolveCamera(string selector)
        {
            if (!string.IsNullOrEmpty(selector))
            {
                GameObject gameObject = BridgeObjects.FindGameObject(selector);
                if (gameObject != null)
                {
                    var camera = gameObject.GetComponent<Camera>();
                    if (camera != null) return camera;
                    throw new ArgumentException("'" + selector + "' has no Camera component.");
                }

                throw new ArgumentException("No object matched camera selector '" + selector + "'.");
            }

            if (Camera.main != null) return Camera.main;

#if UNITY_2023_1_OR_NEWER
            Camera[] all = UnityEngine.Object.FindObjectsByType<Camera>(FindObjectsSortMode.None);
#else
            Camera[] all = UnityEngine.Object.FindObjectsOfType<Camera>();
#endif
            foreach (Camera candidate in all)
            {
                if (candidate.enabled && candidate.gameObject.activeInHierarchy) return candidate;
            }

            return all.Length > 0 ? all[0] : null;
        }

        private static string ResolveOutputPath(string requested, string prefix)
        {
            if (string.IsNullOrEmpty(requested))
            {
                BridgeEnvironment.EnsureDirectory(BridgeEnvironment.CaptureDirectory);
                string name = prefix + "-" + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff") + ".png";
                return Path.Combine(BridgeEnvironment.CaptureDirectory, name);
            }

            string path = Path.IsPathRooted(requested)
                ? requested
                : Path.Combine(BridgeEnvironment.ProjectRoot, requested);

            if (!path.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) path += ".png";
            return Path.GetFullPath(path);
        }
    }
}
