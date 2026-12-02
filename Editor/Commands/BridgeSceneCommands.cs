using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace NPTP.UnityBridge.Commands
{
    /// <summary>Opening, saving and reading scenes, and dumping the hierarchy.</summary>
    internal static class BridgeSceneCommands
    {
        [BridgeCommand("scene.list", Summary = "The open scenes, and optionally every scene asset in the project.")]
        [BridgeArg("includeAssets", Type = "boolean", Default = "false",
            Summary = "Also list the scene assets on disk, open or not.")]
        [BridgeArg("includeBuildSettings", Type = "boolean", Default = "true",
            Summary = "Also list the scenes in Build Settings, in order.")]
        public static Json List(Json args)
        {
            Json open = Json.Array();
            foreach (Scene scene in BridgeObjects.LoadedScenes())
            {
                open.Add(Json.Object()
                    .Set("name", scene.name)
                    .Set("path", scene.path)
                    .Set("isDirty", scene.isDirty)
                    .Set("isActive", scene == SceneManager.GetActiveScene())
                    .Set("rootCount", scene.rootCount)
                    .Set("buildIndex", scene.buildIndex));
            }

            Json result = Json.Object()
                .Set("open", open)
                .Set("activeScene", SceneManager.GetActiveScene().path);

            if (args["includeBuildSettings"].AsBool(true))
            {
                Json build = Json.Array();
                for (int i = 0; i < EditorBuildSettings.scenes.Length; i++)
                {
                    EditorBuildSettingsScene scene = EditorBuildSettings.scenes[i];
                    build.Add(Json.Object()
                        .Set("path", scene.path)
                        .Set("enabled", scene.enabled)
                        .Set("index", i));
                }

                result.Set("buildSettings", build);
            }

            if (args["includeAssets"].AsBool(false))
            {
                Json assets = Json.Array();
                foreach (string guid in AssetDatabase.FindAssets("t:Scene"))
                {
                    string path = AssetDatabase.GUIDToAssetPath(guid);
                    if (!string.IsNullOrEmpty(path)) assets.Add(Json.String(path));
                }

                result.Set("sceneAssets", assets);
            }

            return result;
        }

        [BridgeCommand("scene.open", Mutating = true, TimeoutMilliseconds = 300000,
            Summary = "Open a scene. Refuses to discard unsaved changes unless told to.")]
        [BridgeArg("path", Required = true, Summary = "Scene asset path, or guid:<guid>.")]
        [BridgeArg("mode", Default = "single",
            Summary = "single replaces the open scenes; additive adds; additiveWithoutLoading adds unloaded.")]
        [BridgeArg("saveFirst", Type = "boolean", Default = "false", Summary = "Save open scenes before opening.")]
        [BridgeArg("force", Type = "boolean", Default = "false",
            Summary = "Open even if the open scenes have unsaved changes, discarding them.")]
        public static Json Open(Json args)
        {
            string path = BridgeAssetCommands.ResolvePath(args["path"].AsString());
            if (AssetDatabase.LoadAssetAtPath<SceneAsset>(path) == null)
                throw new ArgumentException("No scene asset at '" + path + "'.");

            OpenSceneMode mode;
            switch ((args["mode"].AsString("single") ?? "single").ToLowerInvariant())
            {
                case "additive":
                    mode = OpenSceneMode.Additive;
                    break;
                case "additivewithoutloading":
                    mode = OpenSceneMode.AdditiveWithoutLoading;
                    break;
                default:
                    mode = OpenSceneMode.Single;
                    break;
            }

            if (args["saveFirst"].AsBool(false)) EditorSceneManager.SaveOpenScenes();

            if (mode == OpenSceneMode.Single && !args["force"].AsBool(false))
            {
                var dirty = new List<string>();
                foreach (Scene scene in BridgeObjects.LoadedScenes())
                {
                    if (scene.isDirty) dirty.Add(string.IsNullOrEmpty(scene.path) ? scene.name : scene.path);
                }

                if (dirty.Count > 0)
                    throw new BridgeCommandException(
                        "Refusing to open '" + path + "': these open scenes have unsaved changes: " +
                        string.Join(", ", dirty) +
                        ". Pass saveFirst=true to save them, or force=true to discard them.",
                        Json.Object().Set("dirtyScenes", Json.FromStrings(dirty)));
            }

            Scene opened = EditorSceneManager.OpenScene(path, mode);
            return Json.Object()
                .Set("path", opened.path)
                .Set("name", opened.name)
                .Set("mode", mode.ToString())
                .Set("rootCount", opened.rootCount)
                .Set("isLoaded", opened.isLoaded);
        }

        [BridgeCommand("scene.save", Mutating = true, TimeoutMilliseconds = 300000,
            Summary = "Save the active scene, all open scenes, or the active scene to a new path.")]
        [BridgeArg("all", Type = "boolean", Default = "false", Summary = "Save every open scene.")]
        [BridgeArg("path", Summary = "Save the active scene to this path instead, a save as.")]
        public static Json Save(Json args)
        {
            if (args["all"].AsBool(false))
            {
                bool saved = EditorSceneManager.SaveOpenScenes();
                return Json.Object().Set("saved", saved).Set("all", true);
            }

            Scene active = SceneManager.GetActiveScene();
            string path = args["path"].AsString();

            bool result = string.IsNullOrEmpty(path)
                ? EditorSceneManager.SaveScene(active)
                : EditorSceneManager.SaveScene(active, path);

            return Json.Object()
                .Set("saved", result)
                .Set("path", string.IsNullOrEmpty(path) ? active.path : path)
                .Set("name", active.name);
        }

        [BridgeCommand("scene.new", Mutating = true, TimeoutMilliseconds = 120000,
            Summary = "Create a new scene, empty or with the default objects.")]
        [BridgeArg("setup", Default = "defaultGameObjects", Summary = "empty or defaultGameObjects.")]
        [BridgeArg("mode", Default = "single", Summary = "single replaces the open scenes; additive adds.")]
        [BridgeArg("path", Summary = "Save the new scene here straight away.")]
        public static Json New(Json args)
        {
            NewSceneSetup setup = (args["setup"].AsString("defaultGameObjects") ?? string.Empty)
                .Equals("empty", StringComparison.OrdinalIgnoreCase)
                ? NewSceneSetup.EmptyScene
                : NewSceneSetup.DefaultGameObjects;

            NewSceneMode mode = (args["mode"].AsString("single") ?? string.Empty)
                .Equals("additive", StringComparison.OrdinalIgnoreCase)
                ? NewSceneMode.Additive
                : NewSceneMode.Single;

            Scene scene = EditorSceneManager.NewScene(setup, mode);

            string path = args["path"].AsString();
            if (!string.IsNullOrEmpty(path))
            {
                BridgeAssetCommands.EnsureParentFolder(path);
                EditorSceneManager.SaveScene(scene, path);
            }

            return Json.Object()
                .Set("name", scene.name)
                .Set("path", scene.path)
                .Set("setup", setup.ToString())
                .Set("mode", mode.ToString());
        }

        [BridgeCommand("scene.close", Mutating = true, Summary = "Close an open scene.")]
        [BridgeArg("path", Required = true, Summary = "Scene path or name.")]
        [BridgeArg("remove", Type = "boolean", Default = "true",
            Summary = "Remove it from the hierarchy rather than only unloading it.")]
        public static Json Close(Json args)
        {
            string selector = args["path"].AsString();
            Scene? found = BridgeObjects.FindLoadedScene(selector);
            if (found == null) throw new ArgumentException("No open scene matches '" + selector + "'.");

            // Read the path first: closing invalidates the Scene struct, and its path reads as empty.
            string path = found.Value.path;
            string name = found.Value.name;
            bool closed = EditorSceneManager.CloseScene(found.Value, args["remove"].AsBool(true));
            return Json.Object().Set("closed", closed).Set("path", path).Set("name", name);
        }

        [BridgeCommand("scene.set_active", Mutating = true,
            Summary = "Make one of the open scenes the active scene, which is where new objects go.")]
        [BridgeArg("path", Required = true)]
        public static Json SetActive(Json args)
        {
            string selector = args["path"].AsString();
            Scene? found = BridgeObjects.FindLoadedScene(selector);
            if (found == null) throw new ArgumentException("No open scene matches '" + selector + "'.");

            SceneManager.SetActiveScene(found.Value);
            return Json.Object().Set("activeScene", SceneManager.GetActiveScene().path);
        }

        [BridgeCommand("scene.hierarchy", TimeoutMilliseconds = 120000,
            Summary = "Dump the hierarchy as a tree. The main way to see what is actually in a scene.")]
        [BridgeArg("scene", Summary = "Restrict to one open scene, by name or path.")]
        [BridgeArg("root", Summary = "Start at this object instead of the scene roots.")]
        [BridgeArg("depth", Type = "integer", Default = "4", Summary = "How many levels to descend. -1 for all.")]
        [BridgeArg("components", Type = "boolean", Default = "false",
            Summary = "List each object's component types.")]
        [BridgeArg("includeInactive", Type = "boolean", Default = "true")]
        [BridgeArg("maxNodes", Type = "integer", Default = "2000",
            Summary = "Stop after this many objects, so a huge scene cannot produce an unusable dump.")]
        public static Json Hierarchy(Json args)
        {
            int depth = args["depth"].AsInt(4);
            bool components = args["components"].AsBool(false);
            bool includeInactive = args["includeInactive"].AsBool(true);
            int maxNodes = Mathf.Clamp(args["maxNodes"].AsInt(2000), 1, 100000);

            var counter = new NodeCounter { Limit = maxNodes };
            Json roots = Json.Array();

            string rootSelector = args["root"].AsString();
            if (!string.IsNullOrEmpty(rootSelector))
            {
                GameObject root = BridgeObjects.RequireGameObject(rootSelector);
                roots.Add(BuildNode(root.transform, depth, components, includeInactive, counter));
            }
            else
            {
                string sceneSelector = args["scene"].AsString();
                List<GameObject> rootObjects;

                if (!string.IsNullOrEmpty(sceneSelector))
                {
                    Scene? scene = BridgeObjects.FindLoadedScene(sceneSelector);
                    if (scene == null) throw new ArgumentException("No open scene matches '" + sceneSelector + "'.");
                    rootObjects = new List<GameObject>(scene.Value.GetRootGameObjects());
                }
                else
                {
                    rootObjects = BridgeObjects.AllRootObjects();
                }

                foreach (GameObject root in rootObjects)
                {
                    if (!includeInactive && !root.activeInHierarchy) continue;
                    roots.Add(BuildNode(root.transform, depth, components, includeInactive, counter));
                    if (counter.Reached) break;
                }
            }

            return Json.Object()
                .Set("roots", roots)
                .Set("nodes", counter.Count)
                .Set("truncated", counter.Reached)
                .Set("activeScene", SceneManager.GetActiveScene().path);
        }

        private sealed class NodeCounter
        {
            public int Count;
            public int Limit;
            public bool Reached => Count >= Limit;
        }

        private static Json BuildNode(Transform transform, int depth, bool components, bool includeInactive,
            NodeCounter counter)
        {
            counter.Count++;

            GameObject gameObject = transform.gameObject;
            Json node = Json.Object()
                .Set("name", gameObject.name)
                .Set("path", BridgeObjects.HierarchyPath(transform))
                .Set("instanceId", gameObject.GetInstanceID())
                .Set("active", gameObject.activeSelf)
                .Set("childCount", transform.childCount);

            if (!gameObject.activeSelf) node.Set("activeInHierarchy", gameObject.activeInHierarchy);
            if (gameObject.tag != "Untagged") node.Set("tag", gameObject.tag);
            if (gameObject.layer != 0) node.Set("layerName", LayerMask.LayerToName(gameObject.layer));

            PrefabAssetType prefabType = PrefabUtility.GetPrefabAssetType(gameObject);
            if (prefabType != PrefabAssetType.NotAPrefab &&
                PrefabUtility.IsAnyPrefabInstanceRoot(gameObject))
            {
                string prefabPath = PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(gameObject);
                if (!string.IsNullOrEmpty(prefabPath)) node.Set("prefab", prefabPath);
            }

            if (components)
            {
                Json types = Json.Array();
                foreach (Component component in gameObject.GetComponents<Component>())
                    types.Add(Json.String(component == null ? "<missing script>" : component.GetType().Name));
                node.Set("components", types);
            }

            if (transform.childCount == 0) return node;

            if (depth == 0)
            {
                node.Set("childrenOmitted", true);
                return node;
            }

            Json children = Json.Array();
            for (int i = 0; i < transform.childCount; i++)
            {
                if (counter.Reached)
                {
                    node.Set("childrenTruncated", true);
                    break;
                }

                Transform child = transform.GetChild(i);
                if (!includeInactive && !child.gameObject.activeInHierarchy) continue;
                children.Add(BuildNode(child, depth - 1, components, includeInactive, counter));
            }

            if (children.Count > 0) node.Set("children", children);
            return node;
        }
    }
}
