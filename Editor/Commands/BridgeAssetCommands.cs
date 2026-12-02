using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace NPTP.UnityBridge.Commands
{
    /// <summary>Searching, inspecting and editing assets through the asset database.</summary>
    internal static class BridgeAssetCommands
    {
        [BridgeCommand("asset.find", TimeoutMilliseconds = 60000,
            Summary = "Search the asset database. Takes the same filter syntax as the Project window, " +
                      "for example 't:Prefab Player' or 'l:Boss'.")]
        [BridgeArg("filter", Summary = "Search filter. Empty matches everything in the given folders.")]
        [BridgeArg("type", Summary = "Shorthand for 't:<type>', for example Material or MonoScript.")]
        [BridgeArg("folders", Type = "array", Summary = "Restrict to these folders, for example Assets/Prefabs.")]
        [BridgeArg("limit", Type = "integer", Default = "100")]
        [BridgeArg("details", Type = "boolean", Default = "false",
            Summary = "Include the main asset's type and file size for each hit.")]
        public static Json Find(Json args)
        {
            string filter = args["filter"].AsString(string.Empty);
            string type = args["type"].AsString();
            if (!string.IsNullOrEmpty(type)) filter = ("t:" + type + " " + filter).Trim();

            List<string> folders = args["folders"].AsStringList();
            string[] searchFolders = folders.Count > 0 ? folders.ToArray() : null;
            int limit = Mathf.Clamp(args["limit"].AsInt(100), 1, 5000);
            bool details = args["details"].AsBool(false);

            string[] guids = searchFolders == null
                ? AssetDatabase.FindAssets(filter)
                : AssetDatabase.FindAssets(filter, searchFolders);

            Json items = Json.Array();
            for (int i = 0; i < guids.Length && items.Count < limit; i++)
            {
                string path = AssetDatabase.GUIDToAssetPath(guids[i]);
                if (string.IsNullOrEmpty(path)) continue;

                Json entry = Json.Object().Set("path", path).Set("guid", guids[i]);
                if (details)
                {
                    Type mainType = AssetDatabase.GetMainAssetTypeAtPath(path);
                    entry.Set("type", mainType != null ? mainType.Name : null);
                    string absolute = Path.Combine(BridgeEnvironment.ProjectRoot, path);
                    if (File.Exists(absolute)) entry.Set("bytes", new FileInfo(absolute).Length);
                    entry.Set("isFolder", AssetDatabase.IsValidFolder(path));
                }

                items.Add(entry);
            }

            return Json.Object()
                .Set("filter", filter)
                .Set("assets", items)
                .Set("returned", items.Count)
                .Set("total", guids.Length)
                .Set("truncated", guids.Length > items.Count);
        }

        [BridgeCommand("asset.info", Summary = "Everything the Editor knows about one asset: type, guid, " +
                                               "importer, labels, sub-assets and direct dependencies.")]
        [BridgeArg("path", Required = true, Summary = "Asset path, or guid:<guid>.")]
        [BridgeArg("dependencies", Type = "boolean", Default = "true")]
        [BridgeArg("subAssets", Type = "boolean", Default = "true")]
        public static Json Info(Json args)
        {
            string path = ResolvePath(args["path"].AsString());

            Object main = AssetDatabase.LoadMainAssetAtPath(path);
            if (main == null && !AssetDatabase.IsValidFolder(path))
                throw new ArgumentException("No asset at '" + path + "'.");

            Json result = Json.Object()
                .Set("path", path)
                .Set("guid", AssetDatabase.AssetPathToGUID(path))
                .Set("isFolder", AssetDatabase.IsValidFolder(path))
                .Set("mainType", AssetDatabase.GetMainAssetTypeAtPath(path)?.FullName);

            if (main != null)
            {
                result.Set("main", BridgeValues.DescribeObject(main));
                result.Set("labels", Json.FromStrings(AssetDatabase.GetLabels(main)));
            }

            AssetImporter importer = AssetImporter.GetAtPath(path);
            if (importer != null)
            {
                result.Set("importer", Json.Object()
                    .Set("type", importer.GetType().FullName)
                    .Set("userData", importer.userData)
                    .Set("assetBundleName", importer.assetBundleName));
            }

            string absolute = Path.Combine(BridgeEnvironment.ProjectRoot, path);
            if (File.Exists(absolute))
            {
                var info = new FileInfo(absolute);
                result.Set("bytes", info.Length);
                result.Set("modifiedUtc", info.LastWriteTimeUtc.ToString("o"));
            }

            if (args["subAssets"].AsBool(true))
            {
                Json subAssets = Json.Array();
                foreach (Object entry in AssetDatabase.LoadAllAssetRepresentationsAtPath(path))
                {
                    if (entry != null) subAssets.Add(BridgeValues.DescribeObject(entry));
                }

                result.Set("subAssets", subAssets);
            }

            if (args["dependencies"].AsBool(true))
            {
                result.Set("dependencies", Json.FromStrings(AssetDatabase.GetDependencies(path, false)));
            }

            return result;
        }

        [BridgeCommand("asset.dependencies", TimeoutMilliseconds = 120000,
            Summary = "The assets one asset depends on, optionally following the whole graph.")]
        [BridgeArg("path", Required = true)]
        [BridgeArg("recursive", Type = "boolean", Default = "false")]
        public static Json Dependencies(Json args)
        {
            string path = ResolvePath(args["path"].AsString());
            string[] dependencies = AssetDatabase.GetDependencies(path, args["recursive"].AsBool(false));
            return Json.Object()
                .Set("path", path)
                .Set("dependencies", Json.FromStrings(dependencies))
                .Set("count", dependencies.Length);
        }

        [BridgeCommand("asset.references_to", TimeoutMilliseconds = 600000,
            Summary = "Find assets that reference the given asset. Walks the whole project, so it is slow: " +
                      "narrow it with 'searchIn' when you can.")]
        [BridgeArg("path", Required = true, Summary = "The asset being referenced.")]
        [BridgeArg("searchIn", Type = "array", Summary = "Folders to search. Defaults to all of Assets.")]
        [BridgeArg("limit", Type = "integer", Default = "200")]
        public static Json ReferencesTo(Json args)
        {
            string target = ResolvePath(args["path"].AsString());
            if (string.IsNullOrEmpty(target)) throw new ArgumentException("'path' did not resolve to an asset.");

            List<string> folders = args["searchIn"].AsStringList();
            string[] searchFolders = folders.Count > 0 ? folders.ToArray() : new[] { "Assets" };
            int limit = Mathf.Clamp(args["limit"].AsInt(200), 1, 5000);

            string[] guids = AssetDatabase.FindAssets(string.Empty, searchFolders);
            Json referencing = Json.Array();
            int scanned = 0;

            foreach (string guid in guids)
            {
                string candidate = AssetDatabase.GUIDToAssetPath(guid);
                if (string.IsNullOrEmpty(candidate) || candidate == target) continue;
                if (AssetDatabase.IsValidFolder(candidate)) continue;
                scanned++;

                string[] dependencies = AssetDatabase.GetDependencies(candidate, false);
                if (Array.IndexOf(dependencies, target) < 0) continue;

                referencing.Add(Json.String(candidate));
                if (referencing.Count >= limit) break;
            }

            return Json.Object()
                .Set("path", target)
                .Set("referencedBy", referencing)
                .Set("count", referencing.Count)
                .Set("scanned", scanned)
                .Set("truncated", referencing.Count >= limit);
        }

        [BridgeCommand("asset.create_folder", Mutating = true,
            Summary = "Create a folder, including any missing parents.")]
        [BridgeArg("path", Required = true, Summary = "For example Assets/Art/Icons.")]
        public static Json CreateFolder(Json args)
        {
            string path = args["path"].AsString();
            if (string.IsNullOrEmpty(path)) throw new ArgumentException("'path' is required.");
            path = path.Replace('\\', '/').TrimEnd('/');

            if (AssetDatabase.IsValidFolder(path))
                return Json.Object().Set("path", path).Set("created", false).Set("existed", true);

            string[] segments = path.Split('/');
            if (segments.Length == 0 || (segments[0] != "Assets" && segments[0] != "Packages"))
                throw new ArgumentException("A folder path must start with Assets/ or Packages/.");

            string current = segments[0];
            for (int i = 1; i < segments.Length; i++)
            {
                string next = current + "/" + segments[i];
                if (!AssetDatabase.IsValidFolder(next))
                {
                    string guid = AssetDatabase.CreateFolder(current, segments[i]);
                    if (string.IsNullOrEmpty(guid))
                        throw new InvalidOperationException("The Editor refused to create '" + next + "'.");
                }

                current = next;
            }

            return Json.Object().Set("path", current).Set("created", true).Set("existed", false);
        }

        [BridgeCommand("asset.move", Mutating = true, Summary = "Move or rename an asset, keeping its guid " +
                                                                "so references survive.")]
        [BridgeArg("from", Required = true)]
        [BridgeArg("to", Required = true, Summary = "The new path, including the file name and extension.")]
        public static Json Move(Json args)
        {
            string from = ResolvePath(args["from"].AsString());
            string to = args["to"].AsString();
            if (string.IsNullOrEmpty(to)) throw new ArgumentException("'to' is required.");

            string error = AssetDatabase.MoveAsset(from, to);
            if (!string.IsNullOrEmpty(error))
                throw new InvalidOperationException("Could not move '" + from + "' to '" + to + "': " + error);

            return Json.Object().Set("from", from).Set("to", to)
                .Set("guid", AssetDatabase.AssetPathToGUID(to));
        }

        [BridgeCommand("asset.copy", Mutating = true, Summary = "Copy an asset to a new path.")]
        [BridgeArg("from", Required = true)]
        [BridgeArg("to", Required = true)]
        public static Json Copy(Json args)
        {
            string from = ResolvePath(args["from"].AsString());
            string to = args["to"].AsString();
            if (string.IsNullOrEmpty(to)) throw new ArgumentException("'to' is required.");

            if (!AssetDatabase.CopyAsset(from, to))
                throw new InvalidOperationException("The Editor refused to copy '" + from + "' to '" + to + "'.");

            AssetDatabase.ImportAsset(to);
            return Json.Object().Set("from", from).Set("to", to)
                .Set("guid", AssetDatabase.AssetPathToGUID(to));
        }

        [BridgeCommand("asset.delete", Mutating = true,
            Summary = "Delete assets. Moves them to the OS trash unless 'permanent' is set.")]
        [BridgeArg("paths", Type = "array", Required = true, Summary = "Asset paths to delete.")]
        [BridgeArg("path", Summary = "One asset path, instead of 'paths'.")]
        [BridgeArg("permanent", Type = "boolean", Default = "false",
            Summary = "Delete outright instead of moving to the trash.")]
        public static Json Delete(Json args)
        {
            List<string> paths = args["paths"].AsStringList();
            if (paths.Count == 0)
            {
                string single = args["path"].AsString();
                if (!string.IsNullOrEmpty(single)) paths.Add(single);
            }

            if (paths.Count == 0) throw new ArgumentException("'paths' is required.");

            bool permanent = args["permanent"].AsBool(false);
            Json deleted = Json.Array();
            Json failed = Json.Array();

            foreach (string raw in paths)
            {
                string path = ResolvePath(raw);
                bool ok = permanent ? AssetDatabase.DeleteAsset(path) : AssetDatabase.MoveAssetToTrash(path);
                (ok ? deleted : failed).Add(Json.String(path));
            }

            return Json.Object()
                .Set("deleted", deleted)
                .Set("failed", failed)
                .Set("permanent", permanent);
        }

        [BridgeCommand("asset.import", Mutating = true, TimeoutMilliseconds = 600000,
            Summary = "Reimport assets, for example after writing a file from outside the Editor.")]
        [BridgeArg("paths", Type = "array", Required = true)]
        [BridgeArg("path", Summary = "One asset path, instead of 'paths'.")]
        [BridgeArg("recursive", Type = "boolean", Default = "false",
            Summary = "For folders, also import everything inside.")]
        public static Json Import(Json args)
        {
            List<string> paths = args["paths"].AsStringList();
            if (paths.Count == 0)
            {
                string single = args["path"].AsString();
                if (!string.IsNullOrEmpty(single)) paths.Add(single);
            }

            if (paths.Count == 0) throw new ArgumentException("'paths' is required.");

            ImportAssetOptions options = args["recursive"].AsBool(false)
                ? ImportAssetOptions.ImportRecursive | ImportAssetOptions.ForceSynchronousImport
                : ImportAssetOptions.ForceSynchronousImport;

            foreach (string path in paths) AssetDatabase.ImportAsset(ResolvePath(path), options);
            return Json.Object().Set("imported", Json.FromStrings(paths));
        }

        [BridgeCommand("asset.create", Mutating = true,
            Summary = "Create a ScriptableObject asset of the given type.")]
        [BridgeArg("type", Required = true, Summary = "A ScriptableObject type name, short or fully qualified.")]
        [BridgeArg("path", Required = true, Summary = "Where to save it, for example Assets/Data/Thing.asset.")]
        [BridgeArg("overwrite", Type = "boolean", Default = "false")]
        public static Json Create(Json args)
        {
            Type type = BridgeObjects.RequireType(args["type"].AsString());
            if (!typeof(ScriptableObject).IsAssignableFrom(type))
                throw new ArgumentException("'" + type.FullName +
                                           "' is not a ScriptableObject. Use prefab.create for GameObjects.");

            string path = args["path"].AsString();
            if (string.IsNullOrEmpty(path)) throw new ArgumentException("'path' is required.");

            if (!args["overwrite"].AsBool(false) && AssetDatabase.LoadMainAssetAtPath(path) != null)
                throw new InvalidOperationException("'" + path + "' already exists. Pass overwrite=true to replace it.");

            EnsureParentFolder(path);

            ScriptableObject instance = ScriptableObject.CreateInstance(type);
            AssetDatabase.CreateAsset(instance, path);
            AssetDatabase.SaveAssets();

            return Json.Object()
                .Set("path", path)
                .Set("guid", AssetDatabase.AssetPathToGUID(path))
                .Set("asset", BridgeValues.DescribeObject(instance));
        }

        [BridgeCommand("asset.write_text", Mutating = true,
            Summary = "Write a text file into the project and import it. Use this for scripts, shaders, " +
                      "json and the like, so the Editor picks the change up straight away.")]
        [BridgeArg("path", Required = true, Summary = "Project relative path, for example Assets/Scripts/Thing.cs.")]
        [BridgeArg("contents", Required = true)]
        [BridgeArg("overwrite", Type = "boolean", Default = "true")]
        [BridgeArg("import", Type = "boolean", Default = "true",
            Summary = "Import the file afterwards so the Editor sees it.")]
        [BridgeArg("synchronous", Type = "boolean", Default = "false",
            Summary = "Import before returning. Leave this off when writing several files: a synchronous " +
                      "import of a script starts a build, and the next one interrupts it, which Unity " +
                      "reports as an internal build system error.")]
        public static Json WriteText(Json args)
        {
            string path = args["path"].AsString();
            string contents = args["contents"].AsString();
            if (string.IsNullOrEmpty(path)) throw new ArgumentException("'path' is required.");
            if (contents == null) throw new ArgumentException("'contents' is required.");

            string absolute = Path.GetFullPath(Path.Combine(BridgeEnvironment.ProjectRoot, path));
            string root = Path.GetFullPath(BridgeEnvironment.ProjectRoot);
            if (!absolute.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Refusing to write outside the project: " + absolute);

            bool existed = File.Exists(absolute);
            if (existed && !args["overwrite"].AsBool(true))
                throw new InvalidOperationException("'" + path + "' exists. Pass overwrite=true to replace it.");

            string directory = Path.GetDirectoryName(absolute);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            File.WriteAllText(absolute, contents);

            bool import = args["import"].AsBool(true);
            if (import)
                AssetDatabase.ImportAsset(path, args["synchronous"].AsBool(false)
                    ? ImportAssetOptions.ForceSynchronousImport
                    : ImportAssetOptions.Default);

            bool isScript = path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) ||
                            path.EndsWith(".asmdef", StringComparison.OrdinalIgnoreCase);

            return Json.Object()
                .Set("path", path)
                .Set("bytes", contents.Length)
                .Set("existed", existed)
                .Set("imported", import)
                .Set("note", isScript
                    ? "A script or assembly definition triggers a recompile and a domain reload. Call " +
                      "editor.refresh when the writes are done, then poll editor.status and read console.read."
                    : null);
        }

        [BridgeCommand("asset.read_text", Summary = "Read a text file from the project.")]
        [BridgeArg("path", Required = true)]
        [BridgeArg("maxBytes", Type = "integer", Default = "262144")]
        public static Json ReadText(Json args)
        {
            string path = args["path"].AsString();
            if (string.IsNullOrEmpty(path)) throw new ArgumentException("'path' is required.");

            string absolute = Path.GetFullPath(Path.Combine(BridgeEnvironment.ProjectRoot, path));
            if (!File.Exists(absolute)) throw new FileNotFoundException("No file at '" + absolute + "'.");

            long maximum = Math.Max(1024, args["maxBytes"].AsLong(262144));
            var info = new FileInfo(absolute);
            string contents = File.ReadAllText(absolute);
            bool truncated = info.Length > maximum;
            if (truncated) contents = contents.Substring(0, (int)Math.Min(contents.Length, maximum));

            return Json.Object()
                .Set("path", path)
                .Set("bytes", info.Length)
                .Set("truncated", truncated)
                .Set("contents", contents);
        }

        [BridgeCommand("asset.guid", Summary = "Translate between an asset path and its guid, either way.")]
        [BridgeArg("path", Summary = "An asset path to look up.")]
        [BridgeArg("guid", Summary = "A guid to look up.")]
        public static Json Guid(Json args)
        {
            string path = args["path"].AsString();
            string guid = args["guid"].AsString();

            if (!string.IsNullOrEmpty(path))
                return Json.Object().Set("path", path).Set("guid", AssetDatabase.AssetPathToGUID(path));
            if (!string.IsNullOrEmpty(guid))
                return Json.Object().Set("guid", guid).Set("path", AssetDatabase.GUIDToAssetPath(guid));

            throw new ArgumentException("Pass either 'path' or 'guid'.");
        }

        [BridgeCommand("asset.inspect",
            Summary = "Read an asset's serialised properties, the same values the Inspector shows.")]
        [BridgeArg("path", Required = true, Summary = "Asset path, guid:<guid>, or @instanceId.")]
        [BridgeArg("maxDepth", Type = "integer", Default = "4")]
        public static Json Inspect(Json args)
        {
            Object asset = BridgeObjects.RequireAsset(args["path"].AsString());
            return Json.Object()
                .Set("asset", BridgeValues.DescribeObject(asset))
                .Set("properties", BridgeSerialized.Describe(asset, args["maxDepth"].AsInt(4)));
        }

        [BridgeCommand("asset.set", Mutating = true,
            Summary = "Set serialised properties on an asset by property path, the same paths the " +
                      "Inspector uses, and save it.")]
        [BridgeArg("path", Required = true, Summary = "Asset path, guid:<guid>, or @instanceId.")]
        [BridgeArg("properties", Type = "object", Required = true,
            Summary = "A map of property path to value, for example {\"m_Name\": \"Thing\"}.")]
        public static Json Set(Json args)
        {
            Object asset = BridgeObjects.RequireAsset(args["path"].AsString());
            Json properties = args["properties"];
            if (!properties.IsObject) throw new ArgumentException("'properties' must be an object.");

            Json applied = BridgeSerialized.Apply(asset, properties, "Bridge set asset properties");
            AssetDatabase.SaveAssets();

            return Json.Object()
                .Set("asset", BridgeValues.DescribeObject(asset))
                .Set("applied", applied);
        }

        [BridgeCommand("asset.labels", Mutating = true, Summary = "Read or replace an asset's labels.")]
        [BridgeArg("path", Required = true)]
        [BridgeArg("set", Type = "array", Summary = "Replace the labels with these. Omit to only read them.")]
        public static Json Labels(Json args)
        {
            Object asset = BridgeObjects.RequireAsset(args["path"].AsString());

            if (args.Has("set"))
            {
                string[] labels = args["set"].AsStringList().ToArray();
                AssetDatabase.SetLabels(asset, labels);
                AssetDatabase.SaveAssets();
            }

            return Json.Object()
                .Set("asset", BridgeValues.DescribeObject(asset))
                .Set("labels", Json.FromStrings(AssetDatabase.GetLabels(asset)));
        }

        internal static string ResolvePath(string selector)
        {
            if (string.IsNullOrEmpty(selector)) throw new ArgumentException("An asset path is required.");
            selector = selector.Trim();

            if (selector.StartsWith("guid:", StringComparison.OrdinalIgnoreCase))
            {
                string path = AssetDatabase.GUIDToAssetPath(selector.Substring(5));
                if (string.IsNullOrEmpty(path))
                    throw new ArgumentException("No asset has guid '" + selector.Substring(5) + "'.");
                return path;
            }

            if (selector.StartsWith("@", StringComparison.Ordinal) &&
                int.TryParse(selector.Substring(1), out int instanceId))
            {
                Object instance = BridgeObjects.FromInstanceId(instanceId);
                string path = instance == null ? null : AssetDatabase.GetAssetPath(instance);
                if (string.IsNullOrEmpty(path))
                    throw new ArgumentException("Instance " + instanceId + " is not a saved asset.");
                return path;
            }

            return selector.Replace('\\', '/');
        }

        internal static void EnsureParentFolder(string assetPath)
        {
            string parent = Path.GetDirectoryName(assetPath)?.Replace('\\', '/');
            if (string.IsNullOrEmpty(parent) || AssetDatabase.IsValidFolder(parent)) return;
            CreateFolder(Json.Object().Set("path", parent));
        }
    }
}
