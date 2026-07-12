# OTT Package Exporter

A more thorough `.unitypackage` / ZIP exporter for Unity. The built-in exporter
routinely misses files that are only referenced indirectly (or not at all) by the
asset database — shader include files, assembly definitions, compute shaders.
This window catches them.

Open via **OTT Labs → Tools → OTT Package Exporter**.

## How it works

1. Recursively collects every asset under the chosen root folders (drag & drop
   folders or assets into the window, or add the current Project selection).
   Roots may live under `Assets/` or `Packages/`.
2. Runs `AssetDatabase.GetDependencies` (recursive) over the whole set so
   cross-folder references are never missed.
3. Dependencies that resolve into `Packages/` are handled per package:
   - **Embedded / local packages** are exported whole — a partial package folder
     (missing `package.json` or sibling scripts) would not compile after import.
     Each discovered package gets its own include checkbox in the preview;
     `com.unity.*` and `com.vrchat.*` default to off since every target project
     already has them.
   - **Immutable packages** (registry, git, built-in) are never file-exported.
     They are listed as external requirements in the preview and in the export
     summary, so you know what the target project must have installed.
4. Force-includes any file whose extension Unity's exporter tends to drop, even
   when the dependency walk didn't surface it:
   `.asmdef`, `.asmref`, `.shader`, `.cginc`, `.hlsl`, `.glsl`, `.compute`,
   `.shadergraph`, `.shadersubgraph`, `.raytrace`, `.rsp`, `.inputactions`,
   `.uss`, `.uxml`.
5. Optionally **relocates package content to `Assets/`** ("Relocate Packages →
   Assets"): every `Packages/<package>/…` path is rewritten to
   `Assets/<Package Name>/…` at export time. GUIDs and `.meta` files are
   untouched, so all references keep working — Unity links by GUID, not by
   path. This makes package content importable as regular assets (even where
   `Packages/` entries would be skipped), lets packages be exported
   individually, and makes **immutable** packages exportable as well (they
   become editable assets, no longer a package). Since
   `AssetDatabase.ExportPackage` cannot rewrite paths, relocated
   `.unitypackage` files are written by the tool itself (gzipped tar of
   `guid/asset` + `guid/asset.meta` + `guid/pathname` entries — no preview
   thumbnails in the import dialog). Don't import the result into a project
   that still has the package installed, or the GUIDs will collide.
   With **"Only Needed Files"** the whole-package bundling is skipped and only
   the files the dependency walk actually reached are exported (no
   `package.json`; relocated scripts compile into `Assembly-CSharp`). Only
   available together with relocation — a trimmed folder under `Packages/`
   would be a broken UPM package, but trimmed files under `Assets/` are just
   assets. Best for asset-style packages; Unity's dependency walk does not
   trace script-to-script references, so code-heavy packages may miss files.
6. Exports either a standard `.unitypackage` or a plain ZIP that preserves the
   `Assets/…` and `Packages/…` folder structure (including `.meta` files).

## Features

- Multiple export roots plus an explicit exclude list (single assets or whole
  folders, under `Assets/` or `Packages/`).
- Optional dependency collection (toggle off for a strict folder export).
- Optional package-dependency collection ("Include Package Deps"): embedded and
  local packages needed by the export are bundled whole; immutable ones are
  reported as external requirements. Explicitly added `Packages/…` roots are
  always exported regardless of the toggle.
- Optional relocation ("Relocate Packages → Assets"): exported package content
  lands under `Assets/<Package Name>/…` instead of `Packages/…`, with GUIDs
  preserved so references survive. Also unlocks exporting immutable packages.
- Optional trimming ("Only Needed Files", requires relocation): export only the
  package files the dependency walk reached instead of whole packages.
- "Collect Assets" preview of the exact file list before exporting, including
  per-package include checkboxes.

## Install

Add via VCC from the OTT Labs VPM listing, or drop the `Editor/` folder anywhere
inside `Assets/`. Editor-only; no runtime code.

## License

MIT — see [LICENSE](LICENSE).
