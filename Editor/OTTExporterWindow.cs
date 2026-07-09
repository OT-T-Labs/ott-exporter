using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace OTTLabs.Editor
{
    /// <summary>
    /// A more thorough UnityPackage exporter that catches files Unity's built-in
    /// exporter tends to miss: shaders, .cginc/.hlsl includes, .asmdef/.asmref,
    /// .compute shaders, ScriptableObject assets referenced only via GUID, etc.
    ///
    /// Strategy:
    ///   1. Recursively collect every asset path under the chosen root folders.
    ///   2. Run AssetDatabase.GetDependencies (recursive) over the whole set so
    ///      cross-folder references are never missed.
    ///   3. Force-include any file whose extension is on the "always include" list
    ///      even if GetDependencies didn't surface it (Unity skips some types).
    ///   4. Export via AssetDatabase.ExportPackage.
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
        private Vector2 _rootScroll;
        private Vector2 _excludeScroll;
        private Vector2 _previewScroll;

        private enum ExportFormat { UnityPackage, Zip }

        private string _packageName = "MyPackage";
        private bool _includeDependencies = true;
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
                "Drag folders or assets from the Project window into the list below, " +
                "then click Collect to preview what will be exported.",
                MessageType.Info);

            EditorGUILayout.Space(6);

            // ── Package name ──────────────────────────────────────────────────
            _packageName = EditorGUILayout.TextField("Package Name", _packageName);

            // ── Options ───────────────────────────────────────────────────────
            _includeDependencies = EditorGUILayout.Toggle(
                new GUIContent("Include Dependencies",
                    "Run GetDependencies() to pull in assets referenced by the selected files."),
                _includeDependencies);

            _exportFormat = (ExportFormat)EditorGUILayout.EnumPopup(
                new GUIContent("Export Format",
                    "UnityPackage: standard .unitypackage importable by Unity.\n" +
                    "Zip: plain ZIP preserving the Assets/… folder structure."),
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
                EditorGUILayout.Space(4);
                EditorGUILayout.LabelField(
                    $"Preview — {_collectedPaths.Count} asset(s) will be exported:",
                    EditorStyles.boldLabel);

                _previewScroll = EditorGUILayout.BeginScrollView(_previewScroll, GUILayout.Height(160));
                foreach (var p in _collectedPaths)
                    EditorGUILayout.LabelField(p, EditorStyles.label);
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

        private void AddRootPath(string path)
        {
            path = path.Replace('\\', '/');
            if (!path.StartsWith("Assets/") && path != "Assets")
                return;
            if (!_rootPaths.Contains(path))
                _rootPaths.Add(path);
        }

        private void AddExcludePath(string path)
        {
            path = path.Replace('\\', '/');
            if (!path.StartsWith("Assets/") && path != "Assets")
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

        // ── Collection logic ─────────────────────────────────────────────────────

        private List<string> CollectAssets()
        {
            var allUnderRoots = new HashSet<string>();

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
                            allUnderRoots.Add(p);
                    }
                }
                else if (!string.IsNullOrEmpty(root))
                {
                    // Single asset
                    allUnderRoots.Add(root);
                }
            }

            var result = new HashSet<string>(allUnderRoots);

            // ── Dependency pass ───────────────────────────────────────────────
            if (_includeDependencies)
            {
                var deps = AssetDatabase.GetDependencies(allUnderRoots.ToArray(), recursive: true);
                foreach (var d in deps)
                    result.Add(d);
            }

            // ── Force-include pass ────────────────────────────────────────────
            // Unity's GetDependencies doesn't always walk .asmdef, .shader include
            // chains, etc. Scan every file in the root folders explicitly.
            foreach (var root in _rootPaths)
            {
                if (!AssetDatabase.IsValidFolder(root))
                    continue;

                var absRoot = Path.GetFullPath(root);
                if (!Directory.Exists(absRoot))
                    continue;

                foreach (var file in Directory.EnumerateFiles(absRoot, "*", SearchOption.AllDirectories))
                {
                    var ext = Path.GetExtension(file);
                    if (ext.Equals(".meta", System.StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (!ForceIncludeExtensions.Contains(ext))
                        continue;

                    // Convert absolute path back to a project-relative "Assets/…" path.
                    var rel = "Assets" + file
                        .Replace('\\', '/')
                        .Substring(Application.dataPath.Length);

                    if (!string.IsNullOrEmpty(AssetDatabase.AssetPathToGUID(rel)))
                        result.Add(rel);
                }
            }

            // Remove folder entries and anything from the Packages/ cache —
            // ExportPackage wants project-local asset paths only.
            // Also strip anything under an excluded path.
            var final = result
                .Where(p => !AssetDatabase.IsValidFolder(p) && !p.StartsWith("Packages/"))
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

        private void DoExportUnityPackage(List<string> paths, string name)
        {
            var savePath = EditorUtility.SaveFilePanel("Save Unity Package", "", name, "unitypackage");
            if (string.IsNullOrEmpty(savePath))
                return;

            try
            {
                EditorUtility.DisplayProgressBar("OTT Exporter", "Exporting package…", 0f);
                AssetDatabase.ExportPackage(paths.ToArray(), savePath, ExportPackageOptions.Default);
                EditorUtility.ClearProgressBar();
                EditorUtility.DisplayDialog("OTT Exporter", $"Exported {paths.Count} assets to:\n{savePath}", "OK");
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
                // dataPath is "<project>/Assets" — parent is the project root.
                var projectRoot = Path.GetFullPath(Path.Combine(Application.dataPath, ".."))
                    .Replace('\\', '/').TrimEnd('/') + '/';

                using (var zip = ZipFile.Open(savePath, ZipArchiveMode.Create))
                {
                    for (int i = 0; i < paths.Count; i++)
                    {
                        var assetPath = paths[i]; // e.g. "Assets/Foo/Bar.shader"
                        EditorUtility.DisplayProgressBar(
                            "OTT Exporter",
                            $"Zipping {Path.GetFileName(assetPath)}…",
                            (float)i / paths.Count);

                        // Add the asset file itself.
                        var absAsset = projectRoot + assetPath;
                        if (File.Exists(absAsset))
                            zip.CreateEntryFromFile(absAsset, assetPath, System.IO.Compression.CompressionLevel.Optimal);

                        // Also add the companion .meta so Unity can reimport cleanly.
                        var absMeta = absAsset + ".meta";
                        if (File.Exists(absMeta))
                            zip.CreateEntryFromFile(absMeta, assetPath + ".meta", System.IO.Compression.CompressionLevel.Optimal);
                    }
                }

                EditorUtility.ClearProgressBar();
                EditorUtility.DisplayDialog("OTT Exporter", $"Exported {paths.Count} assets to:\n{savePath}", "OK");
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
