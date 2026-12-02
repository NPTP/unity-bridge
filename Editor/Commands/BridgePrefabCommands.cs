using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEditor.SceneManagement;
#if !UNITY_2021_2_OR_NEWER
// PrefabStage and PrefabStageUtility left the Experimental namespace in 2021.2.
using UnityEditor.Experimental.SceneManagement;
#endif
using UnityEngine;
using Object = UnityEngine.Object;

namespace NPTP.UnityBridge.Commands
{
    /// <summary>Prefab assets, prefab instances, their overrides, and the prefab editing stage.</summary>
    internal static class BridgePrefabCommands
    {
        [BridgeCommand("prefab.instantiate", Mutating = true,
            Summary = "Instantiate a prefab into the open scene as a prefab instance, linked to the asset.")]
        [BridgeArg("path", Required = true, Summary = "Prefab asset path, or guid:<guid>.")]
        [BridgeArg("parent", Summary = "Hierarchy path or @instanceId of the parent.")]
        [BridgeArg("name", Summary = "Rename the instance.")]
        [BridgeArg("position", Type = "object", Summary = "World position as {x,y,z}.")]
        [BridgeArg("rotation", Type = "object", Summary = "Local euler angles as {x,y,z}.")]
        [BridgeArg("count", Type = "integer", Default = "1", Summary = "Instantiate several at once.")]
        [BridgeArg("select", Type = "boolean", Default = "false")]
        public static Json Instantiate(Json args)
        {
            string path = BridgeAssetCommands.ResolvePath(args["path"].AsString());
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(path);
            if (prefab == null) throw new ArgumentException("No prefab at '" + path + "'.");

            Transform parent = null;
            string parentSelector = args["parent"].AsString();
            if (!string.IsNullOrEmpty(parentSelector))
                parent = BridgeObjects.RequireGameObject(parentSelector).transform;

            int count = Mathf.Clamp(args["count"].AsInt(1), 1, 500);
            string name = args["name"].AsString();
            Json created = Json.Array();
            var instances = new List<Object>();

            for (int i = 0; i < count; i++)
            {
                var instance = PrefabUtility.InstantiatePrefab(prefab, parent) as GameObject;
                if (instance == null)
                    throw new InvalidOperationException("The Editor refused to instantiate '" + path + "'.");

                if (!string.IsNullOrEmpty(name)) instance.name = count == 1 ? name : name + " (" + i + ")";

                if (args.Has("position"))
                    instance.transform.position = (Vector3)BridgeValues.FromJson(args["position"], typeof(Vector3));
                if (args.Has("rotation"))
                    instance.transform.localEulerAngles =
                        (Vector3)BridgeValues.FromJson(args["rotation"], typeof(Vector3));

                BridgeEditing.RegisterCreated(instance, "Bridge instantiate " + instance.name);
                if (instance.scene.IsValid()) BridgeEditing.MarkSceneDirty(instance.scene);

                created.Add(BridgeObjects.DescribeGameObject(instance, false));
                instances.Add(instance);
            }

            if (args["select"].AsBool(false)) Selection.objects = instances.ToArray();

            return Json.Object().Set("prefab", path).Set("instances", created).Set("count", created.Count);
        }

        [BridgeCommand("prefab.create", Mutating = true,
            Summary = "Save a GameObject as a new prefab asset, and by default connect the scene object to it.")]
        [BridgeArg("target", Required = true, Summary = "The GameObject to save.")]
        [BridgeArg("path", Required = true, Summary = "Where to save it, for example Assets/Prefabs/Thing.prefab.")]
        [BridgeArg("connect", Type = "boolean", Default = "true",
            Summary = "Turn the scene object into an instance of the new prefab.")]
        [BridgeArg("overwrite", Type = "boolean", Default = "false")]
        public static Json Create(Json args)
        {
            GameObject target = BridgeObjects.RequireGameObject(args["target"].AsString());
            string path = args["path"].AsString();
            if (string.IsNullOrEmpty(path)) throw new ArgumentException("'path' is required.");
            if (!path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase)) path += ".prefab";

            if (!args["overwrite"].AsBool(false) && AssetDatabase.LoadMainAssetAtPath(path) != null)
                throw new InvalidOperationException("'" + path +
                                                    "' already exists. Pass overwrite=true to replace it.");

            BridgeAssetCommands.EnsureParentFolder(path);

            bool connect = args["connect"].AsBool(true);
            bool success;
            GameObject saved = connect
                ? PrefabUtility.SaveAsPrefabAssetAndConnect(target, path, InteractionMode.UserAction, out success)
                : PrefabUtility.SaveAsPrefabAsset(target, path, out success);

            if (!success || saved == null)
                throw new InvalidOperationException("Saving '" + target.name + "' as a prefab at '" + path +
                                                    "' failed. The Console has the reason.");

            return Json.Object()
                .Set("path", path)
                .Set("guid", AssetDatabase.AssetPathToGUID(path))
                .Set("connected", connect)
                .Set("prefab", BridgeValues.DescribeObject(saved));
        }

        [BridgeCommand("prefab.apply", Mutating = true,
            Summary = "Apply a prefab instance's overrides back to its prefab asset.")]
        [BridgeArg("target", Required = true, Summary = "A prefab instance in the scene.")]
        public static Json Apply(Json args)
        {
            GameObject instance = BridgeObjects.RequireGameObject(args["target"].AsString());
            GameObject root = PrefabUtility.GetNearestPrefabInstanceRoot(instance);
            if (root == null)
                throw new ArgumentException("'" + instance.name + "' is not part of a prefab instance.");

            string path = PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(root);
            PrefabUtility.ApplyPrefabInstance(root, InteractionMode.UserAction);
            AssetDatabase.SaveAssets();

            return Json.Object().Set("applied", true).Set("instance", root.name).Set("prefabPath", path);
        }

        [BridgeCommand("prefab.revert", Mutating = true,
            Summary = "Discard a prefab instance's overrides, returning it to the asset's state.")]
        [BridgeArg("target", Required = true)]
        public static Json Revert(Json args)
        {
            GameObject instance = BridgeObjects.RequireGameObject(args["target"].AsString());
            GameObject root = PrefabUtility.GetNearestPrefabInstanceRoot(instance);
            if (root == null)
                throw new ArgumentException("'" + instance.name + "' is not part of a prefab instance.");

            PrefabUtility.RevertPrefabInstance(root, InteractionMode.UserAction);
            if (root.scene.IsValid()) BridgeEditing.MarkSceneDirty(root.scene);

            return Json.Object().Set("reverted", true).Set("instance", root.name);
        }

        [BridgeCommand("prefab.overrides",
            Summary = "List what a prefab instance overrides: changed properties, added and removed components, " +
                      "added GameObjects.")]
        [BridgeArg("target", Required = true)]
        public static Json Overrides(Json args)
        {
            GameObject instance = BridgeObjects.RequireGameObject(args["target"].AsString());
            GameObject root = PrefabUtility.GetNearestPrefabInstanceRoot(instance);
            if (root == null)
                throw new ArgumentException("'" + instance.name + "' is not part of a prefab instance.");

            Json properties = Json.Array();
            foreach (PropertyModification modification in PrefabUtility.GetPropertyModifications(root) ??
                                                          new PropertyModification[0])
            {
                properties.Add(Json.Object()
                    .Set("target", modification.target == null ? null : modification.target.name)
                    .Set("targetType", modification.target == null ? null : modification.target.GetType().Name)
                    .Set("path", modification.propertyPath)
                    .Set("value", modification.value)
                    .Set("objectReference", modification.objectReference == null
                        ? Json.Null
                        : BridgeValues.DescribeObject(modification.objectReference)));
            }

            Json addedComponents = Json.Array();
            foreach (AddedComponent added in PrefabUtility.GetAddedComponents(root))
            {
                if (added.instanceComponent == null) continue;
                addedComponents.Add(Json.Object()
                    .Set("type", added.instanceComponent.GetType().Name)
                    .Set("on", added.instanceComponent.gameObject.name));
            }

            Json removedComponents = Json.Array();
            foreach (RemovedComponent removed in PrefabUtility.GetRemovedComponents(root))
            {
                if (removed.assetComponent == null) continue;
                removedComponents.Add(Json.Object()
                    .Set("type", removed.assetComponent.GetType().Name)
                    .Set("on", removed.containingInstanceGameObject == null
                        ? null
                        : removed.containingInstanceGameObject.name));
            }

            Json addedObjects = Json.Array();
            foreach (AddedGameObject added in PrefabUtility.GetAddedGameObjects(root))
            {
                if (added.instanceGameObject == null) continue;
                addedObjects.Add(Json.String(BridgeObjects.HierarchyPath(added.instanceGameObject.transform)));
            }

            return Json.Object()
                .Set("instance", root.name)
                .Set("prefabPath", PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(root))
                .Set("hasOverrides", properties.Count + addedComponents.Count + removedComponents.Count +
                                     addedObjects.Count > 0)
                .Set("modifiedProperties", properties)
                .Set("addedComponents", addedComponents)
                .Set("removedComponents", removedComponents)
                .Set("addedGameObjects", addedObjects);
        }

        [BridgeCommand("prefab.open", Mutating = true, TimeoutMilliseconds = 120000,
            Summary = "Open a prefab in the prefab stage, so its contents can be edited as a hierarchy.")]
        [BridgeArg("path", Required = true)]
        public static Json Open(Json args)
        {
            string path = BridgeAssetCommands.ResolvePath(args["path"].AsString());
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(path);
            if (prefab == null) throw new ArgumentException("No prefab at '" + path + "'.");

            if (!AssetDatabase.OpenAsset(prefab))
                throw new InvalidOperationException("The Editor refused to open '" + path + "'.");

            PrefabStage stage = PrefabStageUtility.GetCurrentPrefabStage();
            return Json.Object()
                .Set("opened", stage != null)
                .Set("assetPath", stage == null ? path : stage.assetPath)
                .Set("root", stage == null || stage.prefabContentsRoot == null
                    ? null
                    : stage.prefabContentsRoot.name);
        }

        [BridgeCommand("prefab.close", Mutating = true,
            Summary = "Leave the prefab stage and go back to the scene.")]
        [BridgeArg("save", Type = "boolean", Default = "true", Summary = "Save the prefab first.")]
        public static Json Close(Json args)
        {
            PrefabStage stage = PrefabStageUtility.GetCurrentPrefabStage();
            if (stage == null)
                return Json.Object().Set("closed", false).Set("note", "No prefab stage is open.");

            string path = stage.assetPath;
            if (args["save"].AsBool(true) && stage.prefabContentsRoot != null)
            {
                PrefabUtility.SaveAsPrefabAsset(stage.prefabContentsRoot, path, out bool saved);
                if (!saved)
                    throw new InvalidOperationException("Saving the open prefab '" + path + "' failed.");
                AssetDatabase.SaveAssets();
            }

            UnityEditor.SceneManagement.StageUtility.GoToMainStage();
            return Json.Object().Set("closed", true).Set("assetPath", path).Set("saved", args["save"].AsBool(true));
        }

        [BridgeCommand("prefab.unpack", Mutating = true,
            Summary = "Break a prefab instance's link to its asset, leaving plain GameObjects.")]
        [BridgeArg("target", Required = true)]
        [BridgeArg("completely", Type = "boolean", Default = "false",
            Summary = "Also unpack nested prefab instances.")]
        public static Json Unpack(Json args)
        {
            GameObject instance = BridgeObjects.RequireGameObject(args["target"].AsString());
            GameObject root = PrefabUtility.GetNearestPrefabInstanceRoot(instance);
            if (root == null)
                throw new ArgumentException("'" + instance.name + "' is not part of a prefab instance.");

            PrefabUnpackMode mode = args["completely"].AsBool(false)
                ? PrefabUnpackMode.Completely
                : PrefabUnpackMode.OutermostRoot;

            string name = root.name;
            PrefabUtility.UnpackPrefabInstance(root, mode, InteractionMode.UserAction);
            if (root.scene.IsValid()) BridgeEditing.MarkSceneDirty(root.scene);

            return Json.Object().Set("unpacked", name).Set("mode", mode.ToString());
        }
    }
}
