using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEditor.SceneManagement;
#if !UNITY_2021_2_OR_NEWER
// PrefabStage and PrefabStageUtility left the Experimental namespace in 2021.2.
using UnityEditor.Experimental.SceneManagement;
#endif
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace NPTP.UnityBridge
{
    /// <summary>
    /// Finds things. Every command that takes a target, an asset or a type name resolves it here, so one
    /// selector vocabulary works across the whole surface:
    /// <list type="bullet">
    /// <item><c>Root/Child/Leaf</c> - hierarchy path in a loaded scene or the open prefab stage.</item>
    /// <item><c>Leaf</c> - first object with that name, searched breadth first.</item>
    /// <item><c>@12345</c> - instance id, as returned by any command that reports an object.</item>
    /// <item><c>Assets/Path/Thing.prefab</c> - asset path.</item>
    /// <item><c>guid:0123…</c> - asset guid.</item>
    /// <item><c>SceneName::Root/Child</c> - hierarchy path qualified by scene, for multi scene setups.</item>
    /// </list>
    /// </summary>
    internal static class BridgeObjects
    {
        private static readonly Dictionary<string, Type> typeCache = new Dictionary<string, Type>(StringComparer.Ordinal);

        /// <summary>
        /// Unity 6.3 renamed instance ids to entity ids and deprecated the old lookup. Both take the
        /// same int, so switching in one place leaves every call site alone and keeps this package
        /// compiling on 2020 and 2021.
        /// </summary>
        public static Object FromInstanceId(int instanceId)
        {
#if UNITY_6000_3_OR_NEWER
            return EditorUtility.EntityIdToObject(instanceId);
#else
            return EditorUtility.InstanceIDToObject(instanceId);
#endif
        }

        public static string HierarchyPath(Transform transform)
        {
            if (transform == null) return null;
            var parts = new List<string>(8);
            Transform current = transform;
            while (current != null)
            {
                parts.Add(current.name);
                current = current.parent;
            }

            parts.Reverse();
            return string.Join("/", parts);
        }

        // -------------------------------------------------------------------- scenes

        public static IEnumerable<Scene> LoadedScenes()
        {
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                Scene scene = SceneManager.GetSceneAt(i);
                if (scene.IsValid() && scene.isLoaded) yield return scene;
            }
        }

        /// <summary>
        /// Every root object the Editor is currently showing: the loaded scenes plus, when one is open,
        /// the prefab stage, whose contents live in a scene that is not in the SceneManager list.
        /// </summary>
        public static List<GameObject> AllRootObjects()
        {
            var roots = new List<GameObject>();

            PrefabStage prefabStage = PrefabStageUtility.GetCurrentPrefabStage();
            if (prefabStage != null && prefabStage.prefabContentsRoot != null)
                roots.Add(prefabStage.prefabContentsRoot);

            foreach (Scene scene in LoadedScenes()) roots.AddRange(scene.GetRootGameObjects());
            return roots;
        }

        public static Scene? FindLoadedScene(string nameOrPath)
        {
            if (string.IsNullOrEmpty(nameOrPath)) return null;
            foreach (Scene scene in LoadedScenes())
            {
                if (string.Equals(scene.name, nameOrPath, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(scene.path, nameOrPath, StringComparison.OrdinalIgnoreCase))
                    return scene;
            }

            return null;
        }

        // -------------------------------------------------------------- game objects

        public static GameObject RequireGameObject(string selector)
        {
            GameObject found = FindGameObject(selector);
            if (found == null)
                throw new ArgumentException("No GameObject matched '" + selector +
                                           "'. Pass a hierarchy path, a name, an @instanceId, or an asset path.");
            return found;
        }

        public static GameObject FindGameObject(string selector)
        {
            if (string.IsNullOrEmpty(selector)) return null;
            selector = selector.Trim();

            if (selector.StartsWith("@", StringComparison.Ordinal))
            {
                if (int.TryParse(selector.Substring(1), out int instanceId))
                {
                    Object byId = FromInstanceId(instanceId);
                    if (byId is GameObject gameObject) return gameObject;
                    if (byId is Component component) return component.gameObject;
                }

                return null;
            }

            if (selector.StartsWith("guid:", StringComparison.OrdinalIgnoreCase))
            {
                string path = AssetDatabase.GUIDToAssetPath(selector.Substring(5));
                return string.IsNullOrEmpty(path) ? null : AssetDatabase.LoadAssetAtPath<GameObject>(path);
            }

            if (selector.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase) ||
                selector.StartsWith("Packages/", StringComparison.OrdinalIgnoreCase))
                return AssetDatabase.LoadAssetAtPath<GameObject>(selector);

            string scenePrefix = null;
            int separator = selector.IndexOf("::", StringComparison.Ordinal);
            if (separator > 0)
            {
                scenePrefix = selector.Substring(0, separator);
                selector = selector.Substring(separator + 2);
            }

            List<GameObject> roots = scenePrefix == null
                ? AllRootObjects()
                : FindLoadedScene(scenePrefix)?.GetRootGameObjects().ToList() ?? new List<GameObject>();

            if (selector.Contains("/"))
            {
                string[] segments = selector.Split('/');
                foreach (GameObject root in roots)
                {
                    if (!NameMatches(root.name, segments[0])) continue;
                    GameObject descendant = Descend(root, segments, 1);
                    if (descendant != null) return descendant;
                }

                // Also allow a path that starts below a root, so "Canvas/Button" finds a nested Canvas.
                foreach (GameObject root in roots)
                {
                    GameObject match = FindByPathAnywhere(root.transform, segments);
                    if (match != null) return match;
                }

                return null;
            }

            foreach (GameObject root in roots)
            {
                GameObject match = FindByNameBreadthFirst(root.transform, selector);
                if (match != null) return match;
            }

            return null;
        }

        public static List<GameObject> FindGameObjects(string selector, bool includeInactive, int limit)
        {
            var results = new List<GameObject>();
            if (string.IsNullOrEmpty(selector)) return results;

            GameObject direct = selector.StartsWith("@", StringComparison.Ordinal) ? FindGameObject(selector) : null;
            if (direct != null)
            {
                results.Add(direct);
                return results;
            }

            bool wildcard = selector.Contains("*");
            foreach (GameObject root in AllRootObjects())
            {
                Walk(root.transform, transform =>
                {
                    if (results.Count >= limit) return false;
                    if (!includeInactive && !transform.gameObject.activeInHierarchy) return true;
                    bool matches = wildcard
                        ? Glob(transform.name, selector)
                        : NameMatches(transform.name, selector) ||
                          string.Equals(HierarchyPath(transform), selector, StringComparison.Ordinal);
                    if (matches) results.Add(transform.gameObject);
                    return true;
                });

                if (results.Count >= limit) break;
            }

            return results;
        }

        private static GameObject Descend(GameObject root, string[] segments, int index)
        {
            Transform current = root.transform;
            for (int i = index; i < segments.Length; i++)
            {
                Transform next = null;
                for (int child = 0; child < current.childCount; child++)
                {
                    Transform candidate = current.GetChild(child);
                    if (!NameMatches(candidate.name, segments[i])) continue;
                    next = candidate;
                    break;
                }

                if (next == null) return null;
                current = next;
            }

            return current.gameObject;
        }

        private static GameObject FindByPathAnywhere(Transform root, string[] segments)
        {
            GameObject found = null;
            Walk(root, transform =>
            {
                if (found != null) return false;
                if (!NameMatches(transform.name, segments[0])) return true;
                GameObject descendant = Descend(transform.gameObject, segments, 1);
                if (descendant != null) found = descendant;
                return found == null;
            });
            return found;
        }

        private static GameObject FindByNameBreadthFirst(Transform root, string name)
        {
            var queue = new Queue<Transform>();
            queue.Enqueue(root);
            while (queue.Count > 0)
            {
                Transform current = queue.Dequeue();
                if (NameMatches(current.name, name)) return current.gameObject;
                for (int i = 0; i < current.childCount; i++) queue.Enqueue(current.GetChild(i));
            }

            return null;
        }

        /// <summary>Depth first walk. The visitor returns false to stop the walk.</summary>
        public static bool Walk(Transform root, Func<Transform, bool> visit)
        {
            if (!visit(root)) return false;
            for (int i = 0; i < root.childCount; i++)
            {
                if (!Walk(root.GetChild(i), visit)) return false;
            }

            return true;
        }

        private static bool NameMatches(string actual, string wanted)
        {
            return string.Equals(actual, wanted, StringComparison.Ordinal) ||
                   string.Equals(actual, wanted, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Minimal glob with <c>*</c> as "any run of characters".</summary>
        public static bool Glob(string text, string pattern)
        {
            if (string.IsNullOrEmpty(pattern)) return string.IsNullOrEmpty(text);
            string[] parts = pattern.Split('*');
            int position = 0;

            for (int i = 0; i < parts.Length; i++)
            {
                string part = parts[i];
                if (part.Length == 0) continue;

                if (i == 0)
                {
                    if (!text.StartsWith(part, StringComparison.OrdinalIgnoreCase)) return false;
                    position = part.Length;
                    continue;
                }

                int index = text.IndexOf(part, position, StringComparison.OrdinalIgnoreCase);
                if (index < 0) return false;
                position = index + part.Length;
            }

            string last = parts[parts.Length - 1];
            if (last.Length > 0 && !text.EndsWith(last, StringComparison.OrdinalIgnoreCase)) return false;
            return true;
        }

        // ---------------------------------------------------------------- components

        public static Component RequireComponent(GameObject gameObject, string typeName, int index = 0)
        {
            Component component = FindComponent(gameObject, typeName, index);
            if (component == null)
                throw new ArgumentException("'" + gameObject.name + "' has no component of type '" + typeName + "'.");
            return component;
        }

        public static Component FindComponent(GameObject gameObject, string typeName, int index = 0)
        {
            if (gameObject == null) return null;
            Component[] components = gameObject.GetComponents<Component>();

            var matches = new List<Component>();
            foreach (Component component in components)
            {
                if (component == null) continue;
                Type type = component.GetType();
                if (string.Equals(type.Name, typeName, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(type.FullName, typeName, StringComparison.OrdinalIgnoreCase))
                    matches.Add(component);
            }

            if (matches.Count == 0)
            {
                // Fall back to a resolved type, so a base class or an interface name also works.
                Type wanted = ResolveType(typeName, false);
                if (wanted != null)
                {
                    foreach (Component component in components)
                    {
                        if (component != null && wanted.IsInstanceOfType(component)) matches.Add(component);
                    }
                }
            }

            return index >= 0 && index < matches.Count ? matches[index] : null;
        }

        // --------------------------------------------------------------------- types

        public static Type RequireType(string name)
        {
            Type type = ResolveType(name, true);
            if (type == null)
                throw new ArgumentException("No type named '" + name +
                                           "'. Use the full name, for example UnityEngine.Rigidbody, when a short name is ambiguous.");
            return type;
        }

        public static Type ResolveType(string name, bool allowShortName = true)
        {
            if (string.IsNullOrEmpty(name)) return null;
            name = name.Trim();

            lock (typeCache)
            {
                if (typeCache.TryGetValue(name, out Type cached)) return cached;
            }

            Type resolved = Type.GetType(name, false, true);

            if (resolved == null)
            {
                Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();

                foreach (Assembly assembly in assemblies)
                {
                    resolved = assembly.GetType(name, false, true);
                    if (resolved != null) break;
                }

                if (resolved == null && allowShortName && !name.Contains("."))
                {
                    // Short names: prefer UnityEngine, then the project's own assemblies, then anything.
                    var candidates = new List<Type>();
                    foreach (Assembly assembly in assemblies)
                    {
                        Type[] types;
                        try
                        {
                            types = assembly.GetTypes();
                        }
                        catch (ReflectionTypeLoadException exception)
                        {
                            types = exception.Types.Where(type => type != null).ToArray();
                        }
                        catch
                        {
                            continue;
                        }

                        foreach (Type type in types)
                        {
                            if (string.Equals(type.Name, name, StringComparison.Ordinal)) candidates.Add(type);
                        }
                    }

                    resolved = candidates
                        .OrderBy(type => Rank(type))
                        .ThenBy(type => type.FullName, StringComparer.Ordinal)
                        .FirstOrDefault();
                }
            }

            lock (typeCache)
            {
                typeCache[name] = resolved;
            }

            return resolved;
        }

        private static int Rank(Type type)
        {
            string assembly = type.Assembly.GetName().Name;
            if (assembly.StartsWith("UnityEngine", StringComparison.Ordinal)) return 0;
            if (assembly.StartsWith("UnityEditor", StringComparison.Ordinal)) return 1;
            if (assembly.StartsWith("Assembly-CSharp", StringComparison.Ordinal)) return 2;
            if (assembly.StartsWith("Unity.", StringComparison.Ordinal)) return 4;
            if (assembly.StartsWith("System", StringComparison.Ordinal) ||
                assembly.StartsWith("mscorlib", StringComparison.Ordinal) ||
                assembly.StartsWith("netstandard", StringComparison.Ordinal)) return 5;
            return 3;
        }

        // ----------------------------------------------------------------- assets

        public static Object RequireAsset(string selector, Type type = null)
        {
            Object asset = LoadAsset(selector, type);
            if (asset == null)
                throw new ArgumentException("No asset matched '" + selector +
                                           "'. Pass an asset path like Assets/Thing.prefab, or guid:<guid>.");
            return asset;
        }

        public static Object LoadAsset(string selector, Type type = null)
        {
            if (string.IsNullOrEmpty(selector)) return null;
            selector = selector.Trim();
            type = type ?? typeof(Object);

            if (selector.StartsWith("@", StringComparison.Ordinal) &&
                int.TryParse(selector.Substring(1), out int instanceId))
                return FromInstanceId(instanceId);

            string path = selector;
            if (selector.StartsWith("guid:", StringComparison.OrdinalIgnoreCase))
                path = AssetDatabase.GUIDToAssetPath(selector.Substring(5));
            else if (!selector.Contains("/") && selector.Length == 32)
            {
                string fromGuid = AssetDatabase.GUIDToAssetPath(selector);
                if (!string.IsNullOrEmpty(fromGuid)) path = fromGuid;
            }

            if (string.IsNullOrEmpty(path)) return null;

            Object loaded = AssetDatabase.LoadAssetAtPath(path, type);
            if (loaded != null) return loaded;

            // A sub asset, for example a sprite or a mesh inside a model.
            foreach (Object candidate in AssetDatabase.LoadAllAssetsAtPath(path))
            {
                if (candidate != null && type.IsInstanceOfType(candidate)) return candidate;
            }

            return null;
        }

        /// <summary>
        /// Resolves an object reference from whatever shape a client sent: a number, a selector string,
        /// or an object with instanceId, assetPath, guid or hierarchyPath.
        /// </summary>
        public static Object ResolveObjectReference(Json value, Type type)
        {
            if (value == null || value.IsNull) return null;
            type = type ?? typeof(Object);

            if (value.IsNumber) return FromInstanceId(value.AsInt());

            if (value.IsObject)
            {
                if (value.Has("instanceId")) return FromInstanceId(value["instanceId"].AsInt());
                if (value.Has("assetPath")) return ResolveFromSelector(value["assetPath"].AsString(), type);
                if (value.Has("guid")) return ResolveFromSelector("guid:" + value["guid"].AsString(), type);
                if (value.Has("hierarchyPath"))
                {
                    GameObject gameObject = FindGameObject(value["hierarchyPath"].AsString());
                    return ComponentOrGameObject(gameObject, type, value["component"].AsString());
                }

                return null;
            }

            return ResolveFromSelector(value.AsString(), type);
        }

        private static Object ResolveFromSelector(string selector, Type type)
        {
            if (string.IsNullOrEmpty(selector)) return null;

            bool looksLikeAsset = selector.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase) ||
                                  selector.StartsWith("Packages/", StringComparison.OrdinalIgnoreCase) ||
                                  selector.StartsWith("guid:", StringComparison.OrdinalIgnoreCase);

            if (looksLikeAsset)
            {
                Object asset = LoadAsset(selector, type);
                if (asset != null) return asset;
            }

            if (typeof(GameObject) == type || typeof(Component).IsAssignableFrom(type))
            {
                GameObject gameObject = FindGameObject(selector);
                Object resolved = ComponentOrGameObject(gameObject, type, null);
                if (resolved != null) return resolved;
            }

            return LoadAsset(selector, type);
        }

        private static Object ComponentOrGameObject(GameObject gameObject, Type type, string componentType)
        {
            if (gameObject == null) return null;
            if (type == typeof(GameObject) || type == typeof(Object)) return gameObject;
            if (typeof(Component).IsAssignableFrom(type))
                return string.IsNullOrEmpty(componentType)
                    ? gameObject.GetComponent(type)
                    : FindComponent(gameObject, componentType);
            return gameObject;
        }

        // ---------------------------------------------------------------- describing

        public static Json DescribeGameObject(GameObject gameObject, bool includeComponents)
        {
            Json result = Json.Object()
                .Set("name", gameObject.name)
                .Set("path", HierarchyPath(gameObject.transform))
                .Set("instanceId", gameObject.GetInstanceID())
                .Set("active", gameObject.activeSelf)
                .Set("activeInHierarchy", gameObject.activeInHierarchy)
                .Set("tag", gameObject.tag)
                .Set("layer", gameObject.layer)
                .Set("layerName", LayerMask.LayerToName(gameObject.layer))
                .Set("staticFlags", (int)GameObjectUtility.GetStaticEditorFlags(gameObject))
                .Set("childCount", gameObject.transform.childCount);

            if (gameObject.scene.IsValid()) result.Set("scene", gameObject.scene.path);

            PrefabAssetType prefabType = PrefabUtility.GetPrefabAssetType(gameObject);
            if (prefabType != PrefabAssetType.NotAPrefab)
            {
                result.Set("prefabType", prefabType.ToString());
                string prefabPath = PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(gameObject);
                if (!string.IsNullOrEmpty(prefabPath)) result.Set("prefabAssetPath", prefabPath);
            }

            Transform transform = gameObject.transform;
            result.Set("transform", Json.Object()
                .Set("localPosition", BridgeValues.ToJson(transform.localPosition))
                .Set("localEulerAngles", BridgeValues.ToJson(transform.localEulerAngles))
                .Set("localScale", BridgeValues.ToJson(transform.localScale))
                .Set("position", BridgeValues.ToJson(transform.position)));

            if (includeComponents)
            {
                Json components = Json.Array();
                foreach (Component component in gameObject.GetComponents<Component>())
                {
                    if (component == null)
                    {
                        components.Add(Json.Object().Set("type", "<missing script>").Set("missing", true));
                        continue;
                    }

                    Json entry = Json.Object()
                        .Set("type", component.GetType().Name)
                        .Set("fullType", component.GetType().FullName)
                        .Set("instanceId", component.GetInstanceID());
                    if (component is Behaviour behaviour) entry.Set("enabled", behaviour.enabled);
                    if (component is Renderer renderer) entry.Set("enabled", renderer.enabled);
                    if (component is Collider collider) entry.Set("enabled", collider.enabled);
                    components.Add(entry);
                }

                result.Set("components", components);
            }

            return result;
        }
    }
}
