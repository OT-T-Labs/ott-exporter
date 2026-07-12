using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using UnityEditor;
using UnityEngine;
using PackageInfo = UnityEditor.PackageManager.PackageInfo;
using PackageSource = UnityEditor.PackageManager.PackageSource;

namespace OTTLabs.Editor
{
    /// <summary>
    /// A more thorough UnityPackage exporter that catches files Unity's built-in
    /// exporter tends to miss: shaders, .cginc/.hlsl includes, .asmdef/.asmref,
    /// .compute shaders, ScriptableObject assets referenced only via GUID, etc.
    ///
    /// Strategy:
    ///   1. Recursively collect every asset path under the chosen root folders
    ///      (Assets/… or Packages/…).
    ///   2. Run AssetDatabase.GetDependencies (recursive) over the whole set so
    ///      cross-folder references are never missed.
    ///   3. Dependencies that resolve into Packages/ are handled by package:
    ///      embedded/local packages are exported whole (a partial package folder
    ///      would not compile after import), immutable packages (registry, git,
    ///      built-in) are reported as external requirements instead.
    ///   4. Force-include any file whose extension is on the "always include" list
    ///      even if GetDependencies didn't surface it (Unity skips some types).
    ///   5. Export via AssetDatabase.ExportPackage — or, when "Relocate Packages →
    ///      Assets" is on, via a self-written .unitypackage (gzipped tar of
    ///      guid/asset + guid/asset.meta + guid/pathname entries) so Packages/…
    ///      paths can be rewritten to Assets/<Package Name>/… on the way out.
    ///      GUIDs and .meta files are untouched, so references keep working.
    /// </summary>
    public class OTTExporterWindow : EditorWindow
    {
        // ── Menu ────────────────────────────────────────────────────────────────

        [MenuItem("OTT Labs/Tools/OTT Package Exporter")]
        public static void ShowWindow()
        {
            var win = GetWindow<OTTExporterWindow>("OT&T Package Exporter");
            win.minSize = new Vector2(480, 520);
        }

        // ── State ────────────────────────────────────────────────────────────────

        // Folders (or assets) the user has added to the export list.
        private readonly List<string> _rootPaths = new List<string>();

        // Folders (or assets) explicitly excluded from export.
        private readonly List<string> _excludePaths = new List<string>();

        // Result of the last "Collect" run.
        private List<string> _collectedPaths = new List<string>();

        // Mutable (embedded/local) packages the dependency walk landed in,
        // package name → info. Populated by CollectAssets.
        private readonly SortedDictionary<string, PackageInfo> _discoveredPackages =
            new SortedDictionary<string, PackageInfo>(System.StringComparer.OrdinalIgnoreCase);

        // Per-package include decision for _discoveredPackages (sticky for the session).
        private readonly Dictionary<string, bool> _packageInclude =
            new Dictionary<string, bool>(System.StringComparer.OrdinalIgnoreCase);

        // Immutable packages the export depends on but that cannot be file-exported.
        private List<string> _externalPackages = new List<string>();

        private Vector2 _rootScroll;
        private Vector2 _excludeScroll;
        private Vector2 _previewScroll;

        private enum ExportFormat { UnityPackage, Zip }

        private string _packageName = "MyPackage";
        private bool _includeDependencies = true;
        private bool _includePackageDeps = true;
        private bool _relocateToAssets = false;
        private bool _packagesOnlyNeeded = false;
        private bool _showPreview = false;
        private ExportFormat _exportFormat = ExportFormat.UnityPackage;

        // Extensions Unity's exporter routinely drops — we force-include these
        // whenever they live under any of the root folders.
        private static readonly HashSet<string> ForceIncludeExtensions = new HashSet<string>(
            System.StringComparer.OrdinalIgnoreCase)
        {
            ".asmdef",
            ".asmref",
            ".shader",
            ".cginc",
            ".hlsl",
            ".glsl",
            ".compute",
            ".shadergraph",
            ".shadersubgraph",
            ".raytrace",
            ".rsp",
            ".inputactions",
            ".uss",
            ".uxml",
        };

        // ── GUI ─────────────────────────────────────────────────────────────────

        private void OnGUI()
        {
            EditorGUILayout.Space(4);
            EditorGUILayout.LabelField("OT&T Package Exporter", EditorStyles.boldLabel);
            EditorGUILayout.HelpBox(
                "Drag folders or assets from the Project window (Assets/ or Packages/) " +
                "into the list below, then click Collect to preview what will be exported.",
                MessageType.Info);

            EditorGUILayout.Space(6);

            // ── Package name ──────────────────────────────────────────────────
            _packageName = EditorGUILayout.TextField("Package Name", _packageName);

            // ── Options ───────────────────────────────────────────────────────
            _includeDependencies = EditorGUILayout.Toggle(
                new GUIContent("Include Dependencies",
                    "Run GetDependencies() to pull in assets referenced by the selected files."),
                _includeDependencies);

            _includePackageDeps = EditorGUILayout.Toggle(
                new GUIContent("Include Package Deps",
                    "When dependencies resolve into Packages/: embedded and local packages are " +
                    "exported whole (a partial package folder would not compile after import); " +
                    "immutable packages (registry, git, built-in) are listed as external " +
                    "requirements instead. Explicitly added Packages/ roots are always exported."),
                _includePackageDeps);

            var relocate = EditorGUILayout.Toggle(
                new GUIContent("Relocate Packages → Assets",
                    "Rewrite Packages/<package>/… paths to Assets/<Package Name>/… at export " +
                    "time. GUIDs and .meta files are unchanged, so references keep working. " +
                    "Package content becomes regular assets in the target project (importable " +
                    "even where Packages/ entries would be skipped), and immutable packages " +
                    "become exportable too. Don't import the result into a project that still " +
                    "has the package installed — the GUIDs would collide."),
                _relocateToAssets);
            if (relocate != _relocateToAssets)
            {
                _relocateToAssets = relocate;
                if (_showPreview)
                    _collectedPaths = CollectAssets();
            }

            using (new EditorGUI.DisabledScope(!_relocateToAssets))
            {
                EditorGUI.indentLevel++;
                var onlyNeeded = EditorGUILayout.Toggle(
                    new GUIContent("Only Needed Files",
                        "Instead of bundling included packages whole, export just the files the " +
                        "dependency walk actually reached (plus your explicit roots). No " +
                        "package.json is exported; relocated scripts compile into Assembly-CSharp " +
                        "in the target project. Best for asset-style packages (shaders, prefabs, " +
                        "textures) — Unity's dependency walk does not trace script-to-script " +
                        "references, so code-heavy packages may miss files they need."),
                    _packagesOnlyNeeded);
                EditorGUI.indentLevel--;
                if (onlyNeeded != _packagesOnlyNeeded)
                {
                    _packagesOnlyNeeded = onlyNeeded;
                    if (_showPreview)
                        _collectedPaths = CollectAssets();
                }
            }

            _exportFormat = (ExportFormat)EditorGUILayout.EnumPopup(
                new GUIContent("Export Format",
                    "UnityPackage: standard .unitypackage importable by Unity.\n" +
                    "Zip: plain ZIP preserving the Assets/… and Packages/… folder structure."),
                _exportFormat);

            EditorGUILayout.Space(6);

            // ── Root folders list ─────────────────────────────────────────────
            EditorGUILayout.LabelField("Export Roots", EditorStyles.boldLabel);

            _rootScroll = EditorGUILayout.BeginScrollView(_rootScroll, GUILayout.Height(120));
            for (int i = 0; i < _rootPaths.Count; i++)
            {
                EditorGUILayout.BeginHorizontal();
                EditorGUILayout.LabelField(_rootPaths[i], EditorStyles.label);
                if (GUILayout.Button("X", GUILayout.Width(22)))
                {
                    _rootPaths.RemoveAt(i);
                    _collectedPaths.Clear();
                    _showPreview = false;
                    i--;
                }
                EditorGUILayout.EndHorizontal();
            }
            EditorGUILayout.EndScrollView();

            // Drag-and-drop target
            DrawDropArea();

            EditorGUILayout.BeginHorizontal();
            if (GUILayout.Button("Add Selection"))
                AddSelectionToRoots();
            if (GUILayout.Button("Clear All"))
            {
                _rootPaths.Clear();
                _collectedPaths.Clear();
                _showPreview = false;
            }
            EditorGUILayout.EndHorizontal();

            EditorGUILayout.Space(6);

            // ── Exclude list ──────────────────────────────────────────────────
            EditorGUILayout.LabelField("Exclude", EditorStyles.boldLabel);

            _excludeScroll = EditorGUILayout.BeginScrollView(_excludeScroll, GUILayout.Height(80));
            for (int i = 0; i < _excludePaths.Count; i++)
            {
                EditorGUILayout.BeginHorizontal();
                EditorGUILayout.LabelField(_excludePaths[i], EditorStyles.label);
                if (GUILayout.Button("X", GUILayout.Width(22)))
                {
                    _excludePaths.RemoveAt(i);
                    _collectedPaths.Clear();
                    _showPreview = false;
                    i--;
                }
                EditorGUILayout.EndHorizontal();
            }
            EditorGUILayout.EndScrollView();

            DrawExcludeDropArea();

            EditorGUILayout.BeginHorizontal();
            if (GUILayout.Button("Exclude Selection"))
                AddSelectionToExcludes();
            if (GUILayout.Button("Clear Excludes"))
            {
                _excludePaths.Clear();
                _collectedPaths.Clear();
                _showPreview = false;
            }
            EditorGUILayout.EndHorizontal();

            EditorGUILayout.Space(6);

            // ── Collect / preview ─────────────────────────────────────────────
            if (GUILayout.Button("Collect Assets (Preview)", GUILayout.Height(28)))
            {
                _collectedPaths = CollectAssets();
                _showPreview = true;
            }

            if (_showPreview && _collectedPaths != null)
            {
                DrawPackageSection();

                EditorGUILayout.Space(4);
                EditorGUILayout.LabelField(
                    $"Preview — {_collectedPaths.Count} asset(s) will be exported:",
                    EditorStyles.boldLabel);

                _previewScroll = EditorGUILayout.BeginScrollView(_previewScroll, GUILayout.Height(160));
                foreach (var p in _collectedPaths)
                    EditorGUILayout.LabelField(_relocateToAssets ? RelocatePackagePath(p) : p, EditorStyles.label);
                EditorGUILayout.EndScrollView();
            }

            EditorGUILayout.Space(6);

            // ── Export button ─────────────────────────────────────────────────
            GUI.enabled = _rootPaths.Count > 0;
            var exportLabel = _exportFormat == ExportFormat.Zip ? "Export .zip" : "Export .unitypackage";
            if (GUILayout.Button(exportLabel, GUILayout.Height(36)))
                DoExport();
            GUI.enabled = true;
        }

        // Per-package include toggles plus the list of external (immutable) packages
        // the export depends on. Shown once Collect has run.
        private void DrawPackageSection()
        {
            if (_discoveredPackages.Count > 0)
            {
                EditorGUILayout.Space(4);
                EditorGUILayout.LabelField(
                    !_relocateToAssets
                        ? "Packages pulled in as dependencies (exported whole):"
                        : _packagesOnlyNeeded
                            ? "Packages pulled in as dependencies (only needed files, under Assets/):"
                            : "Packages pulled in as dependencies (exported whole under Assets/):",
                    EditorStyles.boldLabel);

                foreach (var kv in _discoveredPackages)
                {
                    var include = _packageInclude.TryGetValue(kv.Key, out var v) && v;
                    var next = EditorGUILayout.ToggleLeft(
                        $"{kv.Key}@{kv.Value.version} ({kv.Value.source})", include);
                    if (next != include)
                    {
                        _packageInclude[kv.Key] = next;
                        _collectedPaths = CollectAssets();
                    }
                }
            }

            if (_externalPackages.Count > 0)
            {
                EditorGUILayout.Space(4);
                EditorGUILayout.LabelField(
                    "Packages required but not exported (install via VCC/UPM):",
                    EditorStyles.boldLabel);
                foreach (var s in _externalPackages)
                    EditorGUILayout.LabelField("• " + s, EditorStyles.label);
            }
        }

        // ── Drop area ────────────────────────────────────────────────────────────

        private void DrawDropArea()
        {
            var dropRect = GUILayoutUtility.GetRect(0, 36, GUILayout.ExpandWidth(true));
            GUI.Box(dropRect, "— Drop folders / assets here —", EditorStyles.helpBox);

            var evt = Event.current;
            if ((evt.type == EventType.DragUpdated || evt.type == EventType.DragPerform)
                && dropRect.Contains(evt.mousePosition))
            {
                DragAndDrop.visualMode = DragAndDropVisualMode.Copy;
                if (evt.type == EventType.DragPerform)
                {
                    DragAndDrop.AcceptDrag();
                    foreach (var path in DragAndDrop.paths)
                        AddRootPath(path);
                    _collectedPaths.Clear();
                    _showPreview = false;
                }
                evt.Use();
            }
        }

        // ── Helpers ──────────────────────────────────────────────────────────────

        private void AddSelectionToRoots()
        {
            foreach (var obj in Selection.objects)
            {
                var path = AssetDatabase.GetAssetPath(obj);
                if (!string.IsNullOrEmpty(path))
                    AddRootPath(path);
            }
            _collectedPaths.Clear();
            _showPreview = false;
        }

        private void AddSelectionToExcludes()
        {
            foreach (var obj in Selection.objects)
            {
                var path = AssetDatabase.GetAssetPath(obj);
                if (!string.IsNullOrEmpty(path))
                    AddExcludePath(path);
            }
            _collectedPaths.Clear();
            _showPreview = false;
        }

        // Accept project-local Assets/ paths and Packages/ paths (a specific
        // package or something inside one — not the bare "Packages" folder).
        private static bool IsExportablePath(string path)
        {
            return path == "Assets"
                || path.StartsWith("Assets/")
                || path.StartsWith("Packages/");
        }

        private void AddRootPath(string path)
        {
            path = path.Replace('\\', '/');
            if (!IsExportablePath(path))
                return;
            if (!_rootPaths.Contains(path))
                _rootPaths.Add(path);
        }

        private void AddExcludePath(string path)
        {
            path = path.Replace('\\', '/');
            if (!IsExportablePath(path))
                return;
            if (!_excludePaths.Contains(path))
                _excludePaths.Add(path);
        }

        private void DrawExcludeDropArea()
        {
            var dropRect = GUILayoutUtility.GetRect(0, 28, GUILayout.ExpandWidth(true));
            GUI.Box(dropRect, "— Drop folders / assets to exclude here —", EditorStyles.helpBox);

            var evt = Event.current;
            if ((evt.type == EventType.DragUpdated || evt.type == EventType.DragPerform)
                && dropRect.Contains(evt.mousePosition))
            {
                DragAndDrop.visualMode = DragAndDropVisualMode.Copy;
                if (evt.type == EventType.DragPerform)
                {
                    DragAndDrop.AcceptDrag();
                    foreach (var path in DragAndDrop.paths)
                        AddExcludePath(path);
                    _collectedPaths.Clear();
                    _showPreview = false;
                }
                evt.Use();
            }
        }

        // Map a project-relative asset path to an absolute path on disk. Handles
        // Packages/ paths via the Package Manager (works for cached immutable
        // packages whose files live outside the project folder). Returns null when
        // the path cannot be resolved.
        private static string AssetPathToAbsolute(string assetPath)
        {
            assetPath = assetPath.Replace('\\', '/');
            if (assetPath.StartsWith("Packages/"))
            {
                var info = PackageInfo.FindForAssetPath(assetPath);
                if (info == null)
                    return null;
                var resolved = info.resolvedPath.Replace('\\', '/').TrimEnd('/');
                if (assetPath.Length == info.assetPath.Length)
                    return resolved;
                return resolved + assetPath.Substring(info.assetPath.Length);
            }

            var projectRoot = Path.GetFullPath(Path.Combine(Application.dataPath, ".."))
                .Replace('\\', '/').TrimEnd('/');
            return projectRoot + "/" + assetPath;
        }

        // Embedded and local packages are the only ones whose files can be
        // meaningfully re-imported into another project.
        private static bool IsMutablePackage(PackageInfo info)
        {
            return info.source == PackageSource.Embedded
                || info.source == PackageSource.Local;
        }

        // Default include decision for a dependency-discovered package: skip SDK
        // packages every target project already has; include everything else.
        private static bool DefaultPackageInclude(string packageName)
        {
            return !packageName.StartsWith("com.unity.", System.StringComparison.OrdinalIgnoreCase)
                && !packageName.StartsWith("com.vrchat.", System.StringComparison.OrdinalIgnoreCase);
        }

        // ── Relocation (Packages → Assets) ───────────────────────────────────────

        // Rewrite "Packages/<package>/rest" to "Assets/<Package Display Name>/rest".
        // Non-package paths pass through unchanged. Only the path moves — GUIDs and
        // .meta files stay as they are, so references to and from the assets survive.
        private static string RelocatePackagePath(string assetPath)
        {
            assetPath = assetPath.Replace('\\', '/');
            if (!assetPath.StartsWith("Packages/"))
                return assetPath;

            var rootEnd = assetPath.IndexOf('/', "Packages/".Length);
            var pkgName = rootEnd < 0
                ? assetPath.Substring("Packages/".Length)
                : assetPath.Substring("Packages/".Length, rootEnd - "Packages/".Length);

            var info = PackageInfo.FindForAssetPath(assetPath);
            var target = info != null && !string.IsNullOrEmpty(info.displayName)
                ? info.displayName
                : pkgName;
            foreach (var c in Path.GetInvalidFileNameChars())
                target = target.Replace(c, '_');
            target = target.Trim();
            if (target.Length == 0)
                target = pkgName;

            return rootEnd < 0 ? "Assets/" + target : "Assets/" + target + assetPath.Substring(rootEnd);
        }

        // ── UnityPackage writer ──────────────────────────────────────────────────
        // A .unitypackage is a gzipped tar whose entries are, per asset GUID:
        //   <guid>/asset       raw file bytes (absent for folders)
        //   <guid>/asset.meta  the .meta text
        //   <guid>/pathname    the project-relative path Unity restores the file to
        // AssetDatabase.ExportPackage always writes the asset-database path, so
        // relocation needs this hand-rolled writer. Folder entries carry their .meta
        // (and thus GUID) so references to folders survive too; the relocation root
        // itself (the package root) has no .meta and gets a fresh GUID on import.

        private static void WriteUnityPackage(List<string> assetPaths, string savePath, bool relocate)
        {
            // Ancestor folders, deepest first so lookups can stop early.
            var folders = new SortedDictionary<string, string>(System.StringComparer.Ordinal);
            var entries = new List<KeyValuePair<string, string>>(); // original → rewritten

            foreach (var raw in assetPaths)
            {
                var p = raw.Replace('\\', '/');
                entries.Add(new KeyValuePair<string, string>(p, relocate ? RelocatePackagePath(p) : p));

                var dir = p;
                while (true)
                {
                    var i = dir.LastIndexOf('/');
                    if (i <= 0)
                        break;
                    dir = dir.Substring(0, i);
                    if (dir == "Assets" || dir == "Packages")
                        break;
                    // Package roots have no .meta of their own — stop above them.
                    if (dir.StartsWith("Packages/") && dir.IndexOf('/', "Packages/".Length) < 0)
                        break;
                    if (folders.ContainsKey(dir))
                        break; // ancestors of this dir are already recorded
                    folders[dir] = relocate ? RelocatePackagePath(dir) : dir;
                }
            }

            foreach (var kv in folders)
                entries.Add(kv);

            using (var fileStream = new FileStream(savePath, FileMode.Create, FileAccess.Write))
            using (var gzip = new GZipStream(fileStream, System.IO.Compression.CompressionLevel.Optimal))
            {
                foreach (var entry in entries)
                {
                    var guid = AssetDatabase.AssetPathToGUID(entry.Key);
                    if (string.IsNullOrEmpty(guid))
                        continue;
                    var abs = AssetPathToAbsolute(entry.Key);
                    if (abs == null)
                        continue;

                    if (File.Exists(abs))
                        WriteTarEntry(gzip, guid + "/asset", File.ReadAllBytes(abs));
                    if (File.Exists(abs + ".meta"))
                        WriteTarEntry(gzip, guid + "/asset.meta", File.ReadAllBytes(abs + ".meta"));
                    WriteTarEntry(gzip, guid + "/pathname", System.Text.Encoding.UTF8.GetBytes(entry.Value));
                }

                // Tar end-of-archive marker: two zero blocks.
                var zero = new byte[1024];
                gzip.Write(zero, 0, zero.Length);
            }
        }

        private static void WriteTarEntry(Stream stream, string name, byte[] data)
        {
            var header = new byte[512];

            var nameBytes = System.Text.Encoding.UTF8.GetBytes(name);
            System.Array.Copy(nameBytes, header, System.Math.Min(nameBytes.Length, 100));

            WriteTarField(header, 100, "0000644");                                         // mode
            WriteTarField(header, 108, "0000000");                                         // uid
            WriteTarField(header, 116, "0000000");                                         // gid
            WriteTarField(header, 124, System.Convert.ToString(data.Length, 8).PadLeft(11, '0')); // size
            WriteTarField(header, 136, "00000000000");                                     // mtime
            for (int i = 148; i < 156; i++) header[i] = (byte)' ';                          // chksum placeholder
            header[156] = (byte)'0';                                                        // typeflag: regular file
            WriteTarField(header, 257, "ustar");                                            // magic (NUL-terminated)
            header[263] = (byte)'0';                                                        // version
            header[264] = (byte)'0';

            long sum = 0;
            foreach (var b in header)
                sum += b;
            WriteTarField(header, 148, System.Convert.ToString(sum, 8).PadLeft(6, '0'));    // chksum: 6 digits
            header[154] = 0;                                                                //  + NUL
            header[155] = (byte)' ';                                                        //  + space

            stream.Write(header, 0, 512);
            stream.Write(data, 0, data.Length);
            var pad = (512 - data.Length % 512) % 512;
            if (pad > 0)
                stream.Write(new byte[pad], 0, pad);
        }

        private static void WriteTarField(byte[] header, int offset, string value)
        {
            var bytes = System.Text.Encoding.ASCII.GetBytes(value);
            System.Array.Copy(bytes, 0, header, offset, bytes.Length);
        }

        // ── Collection logic ─────────────────────────────────────────────────────

        private List<string> CollectAssets()
        {
            // Paths coming straight from explicit export roots — always kept.
            var explicitPaths = new HashSet<string>();

            foreach (var root in _rootPaths)
            {
                if (AssetDatabase.IsValidFolder(root))
                {
                    // Gather every asset (and meta) under this folder.
                    var guids = AssetDatabase.FindAssets("", new[] { root });
                    foreach (var guid in guids)
                    {
                        var p = AssetDatabase.GUIDToAssetPath(guid);
                        if (!string.IsNullOrEmpty(p))
                            explicitPaths.Add(p);
                    }
                }
                else if (!string.IsNullOrEmpty(root))
                {
                    // Single asset
                    explicitPaths.Add(root);
                }
            }

            var result = new HashSet<string>(explicitPaths);

            // ── Dependency pass ───────────────────────────────────────────────
            if (_includeDependencies && explicitPaths.Count > 0)
            {
                var deps = AssetDatabase.GetDependencies(explicitPaths.ToArray(), recursive: true);
                foreach (var d in deps)
                    result.Add(d);
            }

            // ── Packages pass ─────────────────────────────────────────────────
            // Dependency-discovered Packages/ paths are decided per package;
            // explicitly rooted ones always stay.
            _discoveredPackages.Clear();
            var externalDeps = new SortedDictionary<string, string>(System.StringComparer.OrdinalIgnoreCase);

            foreach (var p in result.Where(x => x.StartsWith("Packages/")).ToList())
            {
                if (explicitPaths.Contains(p))
                    continue;

                var info = PackageInfo.FindForAssetPath(p);
                if (info == null || !_includePackageDeps)
                {
                    result.Remove(p);
                    continue;
                }

                // Immutable packages can't receive files on import — unless the
                // export relocates them into Assets/, where they become regular
                // editable assets.
                if (!IsMutablePackage(info) && !_relocateToAssets)
                {
                    externalDeps[info.name] = $"{info.name}@{info.version} ({info.source})";
                    result.Remove(p);
                    continue;
                }

                if (!_packageInclude.TryGetValue(info.name, out var include))
                {
                    include = DefaultPackageInclude(info.name);
                    _packageInclude[info.name] = include;
                }
                _discoveredPackages[info.name] = info;

                if (!include)
                    result.Remove(p);
            }

            // Whole-package expansion for included packages: a partial package
            // folder (missing package.json or sibling scripts) breaks compilation
            // in the target project, so ship everything under the package root.
            // With "Only Needed Files" (relocation only — a trimmed folder under
            // Packages/ would be a broken UPM package, but trimmed files under
            // Assets/ are just assets) the dependency-traced files are kept as-is.
            var trimToNeeded = _relocateToAssets && _packagesOnlyNeeded;
            foreach (var kv in _discoveredPackages)
            {
                if (trimToNeeded || !_packageInclude[kv.Key])
                    continue;

                foreach (var guid in AssetDatabase.FindAssets("", new[] { kv.Value.assetPath }))
                {
                    var p = AssetDatabase.GUIDToAssetPath(guid);
                    if (!string.IsNullOrEmpty(p))
                        result.Add(p);
                }

                var manifest = kv.Value.assetPath + "/package.json";
                if (!string.IsNullOrEmpty(AssetDatabase.AssetPathToGUID(manifest)))
                    result.Add(manifest);
            }

            // Discovered but unchecked packages are still requirements of the export.
            foreach (var kv in _discoveredPackages)
            {
                if (!_packageInclude[kv.Key])
                    externalDeps[kv.Key] = $"{kv.Key}@{kv.Value.version} ({kv.Value.source})";
            }

            _externalPackages = externalDeps.Values.ToList();

            // ── Force-include pass ────────────────────────────────────────────
            // Unity's GetDependencies doesn't always walk .asmdef, .shader include
            // chains, etc. Scan every file in the root folders explicitly.
            foreach (var root in _rootPaths)
            {
                if (!AssetDatabase.IsValidFolder(root))
                    continue;

                var absRoot = AssetPathToAbsolute(root)?.TrimEnd('/');
                if (absRoot == null || !Directory.Exists(absRoot))
                    continue;

                foreach (var file in Directory.EnumerateFiles(absRoot, "*", SearchOption.AllDirectories))
                {
                    var ext = Path.GetExtension(file);
                    if (ext.Equals(".meta", System.StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (!ForceIncludeExtensions.Contains(ext))
                        continue;

                    // Convert absolute path back to a project-relative path.
                    var rel = root + file.Replace('\\', '/').Substring(absRoot.Length);

                    if (!string.IsNullOrEmpty(AssetDatabase.AssetPathToGUID(rel)))
                        result.Add(rel);
                }
            }

            // Remove folder entries — ExportPackage wants file paths only.
            // Also strip anything under an excluded path.
            var final = result
                .Where(p => !AssetDatabase.IsValidFolder(p))
                .Where(p => !IsExcluded(p))
                .OrderBy(p => p)
                .ToList();

            return final;
        }

        private bool IsExcluded(string path)
        {
            foreach (var ex in _excludePaths)
            {
                if (path == ex) return true;
                // Folder exclude: path is inside the excluded folder
                if (AssetDatabase.IsValidFolder(ex) && path.StartsWith(ex + "/")) return true;
            }
            return false;
        }

        // ── Export ───────────────────────────────────────────────────────────────

        private void DoExport()
        {
            var paths = CollectAssets();
            if (paths.Count == 0)
            {
                EditorUtility.DisplayDialog("OTT Exporter", "No assets found to export.", "OK");
                return;
            }

            var name = string.IsNullOrWhiteSpace(_packageName) ? "Export" : _packageName.Trim();

            if (_exportFormat == ExportFormat.Zip)
                DoExportZip(paths, name);
            else
                DoExportUnityPackage(paths, name);
        }

        private string ExternalDepsNote()
        {
            if (_externalPackages.Count == 0)
                return "";
            return "\n\nRequires these packages in the target project (not exported):\n"
                + string.Join("\n", _externalPackages);
        }

        private void DoExportUnityPackage(List<string> paths, string name)
        {
            var savePath = EditorUtility.SaveFilePanel("Save Unity Package", "", name, "unitypackage");
            if (string.IsNullOrEmpty(savePath))
                return;

            try
            {
                EditorUtility.DisplayProgressBar("OTT Exporter", "Exporting package…", 0f);
                if (_relocateToAssets && paths.Any(p => p.StartsWith("Packages/")))
                    WriteUnityPackage(paths, savePath, relocate: true);
                else
                    AssetDatabase.ExportPackage(paths.ToArray(), savePath, ExportPackageOptions.Default);
                EditorUtility.ClearProgressBar();
                EditorUtility.DisplayDialog("OTT Exporter",
                    $"Exported {paths.Count} assets to:\n{savePath}" + ExternalDepsNote(), "OK");
                _collectedPaths = paths;
                _showPreview = true;
            }
            catch (System.Exception ex)
            {
                EditorUtility.ClearProgressBar();
                EditorUtility.DisplayDialog("OTT Exporter", $"Export failed:\n{ex.Message}", "OK");
                Debug.LogException(ex);
            }
        }

        private void DoExportZip(List<string> paths, string name)
        {
            var savePath = EditorUtility.SaveFilePanel("Save ZIP", "", name, "zip");
            if (string.IsNullOrEmpty(savePath))
                return;

            // Delete any existing file so ZipFile.Open can create a fresh archive.
            if (File.Exists(savePath))
                File.Delete(savePath);

            try
            {
                using (var zip = ZipFile.Open(savePath, ZipArchiveMode.Create))
                {
                    for (int i = 0; i < paths.Count; i++)
                    {
                        var assetPath = paths[i]; // e.g. "Assets/Foo/Bar.shader" or "Packages/com.foo/Bar.cs"
                        EditorUtility.DisplayProgressBar(
                            "OTT Exporter",
                            $"Zipping {Path.GetFileName(assetPath)}…",
                            (float)i / paths.Count);

                        // Add the asset file itself. Packages/ paths are resolved
                        // through the Package Manager so the entry keeps its
                        // project-relative path inside the archive (or its
                        // relocated Assets/… path when relocation is on).
                        var absAsset = AssetPathToAbsolute(assetPath);
                        if (absAsset == null)
                            continue;
                        var entryPath = _relocateToAssets ? RelocatePackagePath(assetPath) : assetPath;
                        if (File.Exists(absAsset))
                            zip.CreateEntryFromFile(absAsset, entryPath, System.IO.Compression.CompressionLevel.Optimal);

                        // Also add the companion .meta so Unity can reimport cleanly.
                        var absMeta = absAsset + ".meta";
                        if (File.Exists(absMeta))
                            zip.CreateEntryFromFile(absMeta, entryPath + ".meta", System.IO.Compression.CompressionLevel.Optimal);
                    }
                }

                EditorUtility.ClearProgressBar();
                EditorUtility.DisplayDialog("OTT Exporter",
                    $"Exported {paths.Count} assets to:\n{savePath}" + ExternalDepsNote(), "OK");
                _collectedPaths = paths;
                _showPreview = true;
            }
            catch (System.Exception ex)
            {
                EditorUtility.ClearProgressBar();
                EditorUtility.DisplayDialog("OTT Exporter", $"ZIP export failed:\n{ex.Message}", "OK");
                Debug.LogException(ex);
            }
        }
    }
}
