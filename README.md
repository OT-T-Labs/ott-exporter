# OTT Package Exporter

A more thorough `.unitypackage` / ZIP exporter for Unity. The built-in exporter
routinely misses files that are only referenced indirectly (or not at all) by the
asset database — shader include files, assembly definitions, compute shaders.
This window catches them.

Open via **OTT Labs → Tools → OTT Package Exporter**.

## How it works

1. Recursively collects every asset under the chosen root folders (drag & drop
   folders or assets into the window, or add the current Project selection).
2. Runs `AssetDatabase.GetDependencies` (recursive) over the whole set so
   cross-folder references are never missed.
3. Force-includes any file whose extension Unity's exporter tends to drop, even
   when the dependency walk didn't surface it:
   `.asmdef`, `.asmref`, `.shader`, `.cginc`, `.hlsl`, `.glsl`, `.compute`,
   `.shadergraph`, `.shadersubgraph`, `.raytrace`, `.rsp`, `.inputactions`,
   `.uss`, `.uxml`.
4. Exports either a standard `.unitypackage` or a plain ZIP that preserves the
   `Assets/…` folder structure (including `.meta` files).

## Features

- Multiple export roots plus an explicit exclude list (single assets or whole folders).
- Optional dependency collection (toggle off for a strict folder export).
- "Collect Assets" preview of the exact file list before exporting.
- Assets from `Packages/` are filtered out automatically — only project-local
  `Assets/…` paths are exported.

## Install

Add via VCC from the OTT Labs VPM listing, or drop the `Editor/` folder anywhere
inside `Assets/`. Editor-only; no runtime code.

## License

MIT — see [LICENSE](LICENSE).
