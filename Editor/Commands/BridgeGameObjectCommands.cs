using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace NPTP.UnityBridge.Commands
{
    /// <summary>
    /// GameObjects, their components and the Editor selection.
    /// <para>
    /// Every change goes through Undo, so a client's work behaves like a person's: it shows in the undo
    /// history, marks the scene dirty, and is reversible by hand if it was not what the user wanted.
    /// </para>
    /// </summary>
    internal static class BridgeGameObjectCommands
    {
        [BridgeCommand("gameobject.create", Mutating = true,
            Summary = "Create a GameObject in the active scene, optionally as a primitive, under a parent, " +
                      "with components already attached.")]
        [BridgeArg("name", Summary = "Name for the new object. Defaults to the primitive's name, or GameObject.")]
        [BridgeArg("parent", Summary = "Hierarchy path or @instanceId of the parent.")]
        [BridgeArg("primitive", Summary = "Cube, Sphere, Capsule, Cylinder, Plane or Quad.")]
        [BridgeArg("components", Type = "array", Summary = "Component type names to add.")]
        [BridgeArg("position", Type = "object", Summary = "World position as {x,y,z}.")]
        [BridgeArg("localPosition", Type = "object", Summary = "Local position as {x,y,z}.")]
        [BridgeArg("rotation", Type = "object", Summary = "Local euler angles as {x,y,z}.")]
        [BridgeArg("scale", Type = "object", Summary = "Local scale as {x,y,z}.")]
        [BridgeArg("scene", Summary = "Which open scene to create it in. Defaults to the active scene.")]
        [BridgeArg("select", Type = "boolean", Default = "false", Summary = "Select it afterwards.")]
        public static Json Create(Json args)
        {
            string primitive = args["primitive"].AsString();
            string name = args["name"].AsString();

            GameObject created;
            if (!string.IsNullOrEmpty(primitive))
            {
                if (!Enum.TryParse(primitive, true, out PrimitiveType primitiveType))
                    throw new ArgumentException("'" + primitive +
                                               "' is not a primitive. Use Cube, Sphere, Capsule, Cylinder, Plane or Quad.");
                created = GameObject.CreatePrimitive(primitiveType);
                if (!string.IsNullOrEmpty(name)) created.name = name;
            }
            else
            {
                created = new GameObject(string.IsNullOrEmpty(name) ? "GameObject" : name);
            }

            BridgeEditing.RegisterCreated(created, "Bridge create " + created.name);

            string sceneSelector = args["scene"].AsString();
            if (!string.IsNullOrEmpty(sceneSelector))
            {
                Scene? scene = BridgeObjects.FindLoadedScene(sceneSelector);
                if (scene == null) throw new ArgumentException("No open scene matches '" + sceneSelector + "'.");
                SceneManager.MoveGameObjectToScene(created, scene.Value);
            }

            string parentSelector = args["parent"].AsString();
            if (!string.IsNullOrEmpty(parentSelector))
            {
                GameObject parent = BridgeObjects.RequireGameObject(parentSelector);
                BridgeEditing.SetTransformParent(created.transform, parent.transform, "Bridge parent " + created.name);
                created.transform.localPosition = Vector3.zero;
                created.transform.localRotation = Quaternion.identity;
                created.transform.localScale = Vector3.one;
            }

            var added = new List<string>();
            foreach (string componentType in args["components"].AsStringList())
            {
                Component component = AddComponent(created, componentType);
                added.Add(component.GetType().Name);
            }

            ApplyTransform(created.transform, args);

            if (args["select"].AsBool(false)) Selection.activeGameObject = created;

            BridgeEditing.MarkSceneDirty(created.scene);

            return Json.Object()
                .Set("created", BridgeObjects.DescribeGameObject(created, true))
                .Set("componentsAdded", Json.FromStrings(added));
        }

        [BridgeCommand("gameobject.delete", Mutating = true, Summary = "Delete GameObjects.")]
        [BridgeArg("targets", Type = "array", Summary = "Hierarchy paths or @instanceIds.")]
        [BridgeArg("target", Summary = "A single target, as a convenience.")]
        public static Json Delete(Json args)
        {
            List<string> selectors = Targets(args);
            Json deleted = Json.Array();

            foreach (string selector in selectors)
            {
                GameObject gameObject = BridgeObjects.RequireGameObject(selector);
                Json describe = Json.Object()
                    .Set("name", gameObject.name)
                    .Set("path", BridgeObjects.HierarchyPath(gameObject.transform));
                Scene scene = gameObject.scene;
                BridgeEditing.Destroy(gameObject);
                if (scene.IsValid()) BridgeEditing.MarkSceneDirty(scene);
                deleted.Add(describe);
            }

            return Json.Object().Set("deleted", deleted).Set("count", deleted.Count);
        }

        [BridgeCommand("gameobject.find", TimeoutMilliseconds = 60000,
            Summary = "Find GameObjects by name, hierarchy path or wildcard, optionally filtered by component.")]
        [BridgeArg("query", Summary = "Name, path, or a pattern with * wildcards. Empty lists the roots.")]
        [BridgeArg("withComponent", Summary = "Only objects that have this component type.")]
        [BridgeArg("includeInactive", Type = "boolean", Default = "true")]
        [BridgeArg("limit", Type = "integer", Default = "100")]
        [BridgeArg("components", Type = "boolean", Default = "false", Summary = "Include each object's components.")]
        public static Json Find(Json args)
        {
            string query = args["query"].AsString();
            bool includeInactive = args["includeInactive"].AsBool(true);
            int limit = Mathf.Clamp(args["limit"].AsInt(100), 1, 10000);
            bool withComponents = args["components"].AsBool(false);

            string componentFilter = args["withComponent"].AsString();
            Type filterType = string.IsNullOrEmpty(componentFilter)
                ? null
                : BridgeObjects.RequireType(componentFilter);

            var matches = new List<GameObject>();

            if (string.IsNullOrEmpty(query))
            {
                matches.AddRange(BridgeObjects.AllRootObjects());
            }
            else if (filterType == null)
            {
                matches.AddRange(BridgeObjects.FindGameObjects(query, includeInactive, limit));
            }
            else
            {
                // With a component filter the name is a sieve, not the limit, so collect then filter.
                foreach (GameObject candidate in BridgeObjects.FindGameObjects(query, includeInactive, limit * 10))
                {
                    if (candidate.GetComponent(filterType) != null) matches.Add(candidate);
                    if (matches.Count >= limit) break;
                }
            }

            if (filterType != null && string.IsNullOrEmpty(query))
            {
                matches.Clear();
                foreach (GameObject root in BridgeObjects.AllRootObjects())
                {
                    BridgeObjects.Walk(root.transform, transform =>
                    {
                        if (matches.Count >= limit) return false;
                        if (!includeInactive && !transform.gameObject.activeInHierarchy) return true;
                        if (transform.GetComponent(filterType) != null) matches.Add(transform.gameObject);
                        return true;
                    });
                    if (matches.Count >= limit) break;
                }
            }

            Json items = Json.Array();
            foreach (GameObject match in matches.Take(limit))
                items.Add(BridgeObjects.DescribeGameObject(match, withComponents));

            return Json.Object()
                .Set("objects", items)
                .Set("count", items.Count)
                .Set("truncated", matches.Count >= limit);
        }

        [BridgeCommand("gameobject.inspect", TimeoutMilliseconds = 60000,
            Summary = "Everything about one GameObject: transform, components, and each component's " +
                      "serialised properties when asked for.")]
        [BridgeArg("target", Required = true, Summary = "Hierarchy path, name, or @instanceId.")]
        [BridgeArg("properties", Type = "boolean", Default = "false",
            Summary = "Include every component's serialised properties. Verbose, but it is the full picture.")]
        [BridgeArg("maxDepth", Type = "integer", Default = "3")]
        [BridgeArg("children", Type = "boolean", Default = "false", Summary = "Include the names of children.")]
        public static Json Inspect(Json args)
        {
            GameObject gameObject = BridgeObjects.RequireGameObject(args["target"].AsString());
            Json result = BridgeObjects.DescribeGameObject(gameObject, true);

            if (args["properties"].AsBool(false))
            {
                int depth = args["maxDepth"].AsInt(3);
                Json detailed = Json.Array();
                foreach (Component component in gameObject.GetComponents<Component>())
                {
                    if (component == null)
                    {
                        detailed.Add(Json.Object().Set("type", "<missing script>").Set("missing", true));
                        continue;
                    }

                    detailed.Add(Json.Object()
                        .Set("type", component.GetType().Name)
                        .Set("fullType", component.GetType().FullName)
                        .Set("instanceId", component.GetInstanceID())
                        .Set("properties", BridgeSerialized.Describe(component, depth)));
                }

                result.Set("componentProperties", detailed);
            }

            if (args["children"].AsBool(false))
            {
                Json children = Json.Array();
                for (int i = 0; i < gameObject.transform.childCount; i++)
                {
                    Transform child = gameObject.transform.GetChild(i);
                    children.Add(Json.Object()
                        .Set("name", child.name)
                        .Set("instanceId", child.gameObject.GetInstanceID())
                        .Set("active", child.gameObject.activeSelf)
                        .Set("childCount", child.childCount));
                }

                result.Set("children", children);
            }

            return result;
        }

        [BridgeCommand("gameobject.set", Mutating = true,
            Summary = "Change a GameObject's name, active state, tag, layer, parent or transform.")]
        [BridgeArg("target", Required = true)]
        [BridgeArg("name")]
        [BridgeArg("active", Type = "boolean")]
        [BridgeArg("tag")]
        [BridgeArg("layer", Summary = "Layer name or index.")]
        [BridgeArg("parent", Summary = "New parent, or null to move it to the scene root.")]
        [BridgeArg("worldPositionStays", Type = "boolean", Default = "true",
            Summary = "When reparenting, keep the world transform.")]
        [BridgeArg("position", Type = "object")]
        [BridgeArg("localPosition", Type = "object")]
        [BridgeArg("rotation", Type = "object", Summary = "Local euler angles.")]
        [BridgeArg("worldRotation", Type = "object", Summary = "World euler angles.")]
        [BridgeArg("scale", Type = "object")]
        public static Json Set(Json args)
        {
            GameObject gameObject = BridgeObjects.RequireGameObject(args["target"].AsString());
            BridgeEditing.RecordObject(gameObject, "Bridge set " + gameObject.name);
            BridgeEditing.RecordObject(gameObject.transform, "Bridge set " + gameObject.name);

            var changed = new List<string>();

            if (args.Has("name"))
            {
                gameObject.name = args["name"].AsString(gameObject.name);
                changed.Add("name");
            }

            if (args.Has("active"))
            {
                gameObject.SetActive(args["active"].AsBool(gameObject.activeSelf));
                changed.Add("active");
            }

            if (args.Has("tag"))
            {
                string tag = args["tag"].AsString();
                try
                {
                    gameObject.tag = tag;
                }
                catch (Exception)
                {
                    throw new ArgumentException("'" + tag +
                                               "' is not a declared tag. Add it in Project Settings first.");
                }

                changed.Add("tag");
            }

            if (args.Has("layer"))
            {
                Json layer = args["layer"];
                int index = layer.IsNumber ? layer.AsInt() : LayerMask.NameToLayer(layer.AsString(string.Empty));
                if (index < 0 || index > 31)
                    throw new ArgumentException("'" + layer.AsString() + "' is not a known layer.");
                gameObject.layer = index;
                changed.Add("layer");
            }

            if (args.Has("parent"))
            {
                Json parent = args["parent"];
                Transform newParent = parent.IsNull ? null : BridgeObjects.RequireGameObject(parent.AsString()).transform;

                if (newParent != null && newParent.IsChildOf(gameObject.transform))
                    throw new ArgumentException("Cannot parent '" + gameObject.name + "' to its own descendant '" +
                                               newParent.name + "'.");

                if (args["worldPositionStays"].AsBool(true))
                    BridgeEditing.SetTransformParent(gameObject.transform, newParent, "Bridge reparent " + gameObject.name);
                else
                {
                    BridgeEditing.SetTransformParent(gameObject.transform, newParent, "Bridge reparent " + gameObject.name);
                    gameObject.transform.SetParent(newParent, false);
                }

                changed.Add("parent");
            }

            changed.AddRange(ApplyTransform(gameObject.transform, args));

            if (gameObject.scene.IsValid()) BridgeEditing.MarkSceneDirty(gameObject.scene);

            return Json.Object()
                .Set("changed", Json.FromStrings(changed))
                .Set("gameObject", BridgeObjects.DescribeGameObject(gameObject, false));
        }

        [BridgeCommand("gameobject.duplicate", Mutating = true,
            Summary = "Duplicate a GameObject, keeping its parent.")]
        [BridgeArg("target", Required = true)]
        [BridgeArg("name", Summary = "Name for the copy. Defaults to Unity's own numbering.")]
        public static Json Duplicate(Json args)
        {
            GameObject source = BridgeObjects.RequireGameObject(args["target"].AsString());
            GameObject copy = Object.Instantiate(source, source.transform.parent);
            copy.name = args["name"].AsString(source.name);
            BridgeEditing.RegisterCreated(copy, "Bridge duplicate " + source.name);

            if (copy.scene.IsValid()) BridgeEditing.MarkSceneDirty(copy.scene);
            return Json.Object().Set("duplicate", BridgeObjects.DescribeGameObject(copy, true));
        }

        [BridgeCommand("gameobject.add_component", Mutating = true, Summary = "Add a component.")]
        [BridgeArg("target", Required = true)]
        [BridgeArg("type", Required = true, Summary = "Component type name, short or fully qualified.")]
        [BridgeArg("properties", Type = "object",
            Summary = "Serialised properties to set on the new component straight away.")]
        public static Json AddComponentCommand(Json args)
        {
            GameObject gameObject = BridgeObjects.RequireGameObject(args["target"].AsString());
            Component component = AddComponent(gameObject, args["type"].AsString());

            Json applied = Json.Array();
            if (args["properties"].IsObject && args["properties"].Count > 0)
                applied = BridgeSerialized.Apply(component, args["properties"], "Bridge configure component");

            if (gameObject.scene.IsValid()) BridgeEditing.MarkSceneDirty(gameObject.scene);

            return Json.Object()
                .Set("component", BridgeValues.DescribeObject(component))
                .Set("applied", applied);
        }

        [BridgeCommand("gameobject.remove_component", Mutating = true, Summary = "Remove a component.")]
        [BridgeArg("target", Required = true)]
        [BridgeArg("type", Required = true)]
        [BridgeArg("index", Type = "integer", Default = "0",
            Summary = "Which one, when the object has several of the type.")]
        public static Json RemoveComponent(Json args)
        {
            GameObject gameObject = BridgeObjects.RequireGameObject(args["target"].AsString());
            Component component = BridgeObjects.RequireComponent(gameObject, args["type"].AsString(),
                args["index"].AsInt(0));

            if (component is Transform)
                throw new ArgumentException("A Transform cannot be removed from a GameObject.");

            string describe = component.GetType().Name;
            BridgeEditing.Destroy(component);
            if (gameObject.scene.IsValid()) BridgeEditing.MarkSceneDirty(gameObject.scene);

            return Json.Object().Set("removed", describe).Set("target", gameObject.name);
        }

        // ---------------------------------------------------------------- components

        [BridgeCommand("component.inspect", TimeoutMilliseconds = 60000,
            Summary = "Read one component's serialised properties, as the Inspector shows them.")]
        [BridgeArg("target", Required = true, Summary = "The GameObject, or @instanceId of the component itself.")]
        [BridgeArg("type", Summary = "Component type. Not needed when 'target' is a component instance id.")]
        [BridgeArg("index", Type = "integer", Default = "0")]
        [BridgeArg("maxDepth", Type = "integer", Default = "4")]
        public static Json ComponentInspect(Json args)
        {
            Component component = ResolveComponent(args);
            return Json.Object()
                .Set("component", BridgeValues.DescribeObject(component))
                .Set("properties", BridgeSerialized.Describe(component, args["maxDepth"].AsInt(4)));
        }

        [BridgeCommand("component.set", Mutating = true,
            Summary = "Set serialised properties on a component, by the same property paths component.inspect " +
                      "reports.")]
        [BridgeArg("target", Required = true)]
        [BridgeArg("type", Summary = "Component type. Not needed when 'target' is a component instance id.")]
        [BridgeArg("index", Type = "integer", Default = "0")]
        [BridgeArg("properties", Type = "object", Required = true,
            Summary = "A map of property path to value, for example {\"m_Mass\": 12.5}.")]
        public static Json ComponentSet(Json args)
        {
            Component component = ResolveComponent(args);
            Json properties = args["properties"];
            if (!properties.IsObject) throw new ArgumentException("'properties' must be an object.");

            Json applied = BridgeSerialized.Apply(component, properties,
                "Bridge set " + component.GetType().Name + " properties");

            if (component.gameObject.scene.IsValid())
                BridgeEditing.MarkSceneDirty(component.gameObject.scene);

            return Json.Object()
                .Set("component", BridgeValues.DescribeObject(component))
                .Set("applied", applied);
        }

        [BridgeCommand("component.invoke", Mutating = true, TimeoutMilliseconds = 120000,
            Summary = "Call a public method on a component. For anything with a more complex signature, " +
                      "use script.eval.")]
        [BridgeArg("target", Required = true)]
        [BridgeArg("type", Summary = "Component type. Not needed when 'target' is a component instance id.")]
        [BridgeArg("index", Type = "integer", Default = "0")]
        [BridgeArg("method", Required = true)]
        [BridgeArg("args", Type = "array", Summary = "Arguments, in order, converted to the parameter types.")]
        [BridgeArg("maxDepth", Type = "integer", Default = "3")]
        public static Json ComponentInvoke(Json args)
        {
            Component component = ResolveComponent(args);
            string methodName = args["method"].AsString();
            if (string.IsNullOrEmpty(methodName)) throw new ArgumentException("'method' is required.");

            var values = args["args"].IsArray ? args["args"].Items : new List<Json>();
            Type type = component.GetType();

            MethodInfo method = type
                .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance |
                            BindingFlags.FlattenHierarchy)
                .Where(candidate => candidate.Name == methodName &&
                                    candidate.GetParameters().Length == values.Count)
                .OrderBy(candidate => candidate.IsPublic ? 0 : 1)
                .FirstOrDefault();

            if (method == null)
            {
                var available = type
                    .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.FlattenHierarchy)
                    .Where(candidate => candidate.Name == methodName)
                    .Select(candidate => candidate.Name + "(" +
                                         string.Join(", ", candidate.GetParameters()
                                             .Select(parameter => parameter.ParameterType.Name)) + ")")
                    .Distinct()
                    .ToList();

                throw new ArgumentException("'" + type.Name + "' has no method '" + methodName + "' taking " +
                                           values.Count + " argument(s)." +
                                           (available.Count > 0
                                               ? " Overloads: " + string.Join(", ", available)
                                               : string.Empty));
            }

            ParameterInfo[] parameters = method.GetParameters();
            var converted = new object[parameters.Length];
            for (int i = 0; i < parameters.Length; i++)
                converted[i] = BridgeValues.FromJson(values[i], parameters[i].ParameterType);

            BridgeEditing.RecordObject(component, "Bridge invoke " + methodName);
            object returned = method.Invoke(component, converted);

            bool hasValue = method.ReturnType != typeof(void);
            return Json.Object()
                .Set("invoked", type.Name + "." + methodName)
                .Set("returned", hasValue)
                .Set("value", hasValue ? BridgeValues.ToJson(returned, args["maxDepth"].AsInt(3)) : Json.Null);
        }

        // ----------------------------------------------------------------- selection

        [BridgeCommand("selection.get", Summary = "What is selected in the Editor right now.")]
        public static Json SelectionGet(Json args)
        {
            Json objects = Json.Array();
            foreach (Object selected in Selection.objects)
            {
                if (selected != null) objects.Add(BridgeValues.DescribeObject(selected));
            }

            return Json.Object()
                .Set("objects", objects)
                .Set("count", objects.Count)
                .Set("active", Selection.activeObject == null
                    ? Json.Null
                    : BridgeValues.DescribeObject(Selection.activeObject));
        }

        [BridgeCommand("selection.set", Mutating = true,
            Summary = "Select objects, by hierarchy path, asset path, guid or @instanceId.")]
        [BridgeArg("targets", Type = "array", Required = true)]
        [BridgeArg("reveal", Type = "boolean", Default = "false",
            Summary = "Also frame the selection in the Scene view and ping it in the Project window.")]
        public static Json SelectionSet(Json args)
        {
            List<string> selectors = Targets(args);
            var objects = new List<Object>();
            var unresolved = new List<string>();

            foreach (string selector in selectors)
            {
                Object resolved = BridgeObjects.FindGameObject(selector);
                if (resolved == null) resolved = BridgeObjects.LoadAsset(selector);
                if (resolved == null) unresolved.Add(selector);
                else objects.Add(resolved);
            }

            Selection.objects = objects.ToArray();

            if (args["reveal"].AsBool(false) && objects.Count > 0)
            {
                EditorGUIUtility.PingObject(objects[0]);
                SceneView.FrameLastActiveSceneView();
            }

            if (unresolved.Count > 0)
                throw new BridgeCommandException(
                    "Selected " + objects.Count + " object(s); could not resolve: " +
                    string.Join(", ", unresolved),
                    Json.Object().Set("unresolved", Json.FromStrings(unresolved)));

            return SelectionGet(Json.Object());
        }

        // ------------------------------------------------------------------- helpers

        private static List<string> Targets(Json args)
        {
            List<string> selectors = args["targets"].AsStringList();
            if (selectors.Count == 0)
            {
                string single = args["target"].AsString();
                if (!string.IsNullOrEmpty(single)) selectors.Add(single);
            }

            if (selectors.Count == 0) throw new ArgumentException("Pass 'target' or 'targets'.");
            return selectors;
        }

        private static Component AddComponent(GameObject gameObject, string typeName)
        {
            Type type = BridgeObjects.RequireType(typeName);
            if (!typeof(Component).IsAssignableFrom(type))
                throw new ArgumentException("'" + type.FullName + "' is not a Component.");
            if (type.IsAbstract)
                throw new ArgumentException("'" + type.FullName + "' is abstract and cannot be added.");

            Component component = BridgeEditing.AddComponent(gameObject, type);
            if (component == null)
                throw new InvalidOperationException("The Editor refused to add '" + type.Name + "' to '" +
                                                    gameObject.name +
                                                    "'. It may already be present, or require another component.");
            return component;
        }

        private static Component ResolveComponent(Json args)
        {
            string target = args["target"].AsString();
            string typeName = args["type"].AsString();

            if (!string.IsNullOrEmpty(target) && target.StartsWith("@", StringComparison.Ordinal) &&
                int.TryParse(target.Substring(1), out int instanceId))
            {
                Object instance = BridgeObjects.FromInstanceId(instanceId);
                if (instance is Component direct && string.IsNullOrEmpty(typeName)) return direct;
            }

            GameObject gameObject = BridgeObjects.RequireGameObject(target);
            if (string.IsNullOrEmpty(typeName))
                throw new ArgumentException("'type' is required when 'target' is a GameObject.");

            return BridgeObjects.RequireComponent(gameObject, typeName, args["index"].AsInt(0));
        }

        private static List<string> ApplyTransform(Transform transform, Json args)
        {
            var changed = new List<string>();

            if (args.Has("position"))
            {
                transform.position = (Vector3)BridgeValues.FromJson(args["position"], typeof(Vector3));
                changed.Add("position");
            }

            if (args.Has("localPosition"))
            {
                transform.localPosition = (Vector3)BridgeValues.FromJson(args["localPosition"], typeof(Vector3));
                changed.Add("localPosition");
            }

            if (args.Has("rotation"))
            {
                transform.localEulerAngles = (Vector3)BridgeValues.FromJson(args["rotation"], typeof(Vector3));
                changed.Add("rotation");
            }

            if (args.Has("worldRotation"))
            {
                transform.eulerAngles = (Vector3)BridgeValues.FromJson(args["worldRotation"], typeof(Vector3));
                changed.Add("worldRotation");
            }

            if (args.Has("scale"))
            {
                transform.localScale = (Vector3)BridgeValues.FromJson(args["scale"], typeof(Vector3));
                changed.Add("scale");
            }

            return changed;
        }
    }
}
