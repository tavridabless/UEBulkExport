<div align="center">

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/logo-dark.png">
  <img src="docs/images/logo.png" alt="UEBulkExport" width="560">
</picture>

**Browse and export Unreal Engine containers from a desktop interface.**

[![License](https://img.shields.io/badge/license-Apache--2.0-blue.svg)](LICENSE)
[![.NET](https://img.shields.io/badge/.NET-10.0-512BD4.svg)](https://dotnet.microsoft.com/download)
[![Built on CUE4Parse](https://img.shields.io/badge/built%20on-CUE4Parse-orange.svg)](https://github.com/FabianFG/CUE4Parse)
[![CI](https://github.com/tavridabless/UEBulkExport/actions/workflows/ci.yml/badge.svg)](https://github.com/tavridabless/UEBulkExport/actions/workflows/ci.yml)
[![Release](https://img.shields.io/github/v/release/tavridabless/UEBulkExport?include_prereleases)](https://github.com/tavridabless/UEBulkExport/releases)

[Русский](README.ru.md) · [Plugins](docs/plugins.md) · [Mappings guide](docs/mappings.md) · [Third-party notices](THIRD-PARTY-NOTICES.md)

</div>

**Official links** · [Source code](https://github.com/tavridabless/UEBulkExport) · [Downloads and SHA-256 checksums](https://github.com/tavridabless/UEBulkExport/releases) · [Game compatibility](https://github.com/tavridabless/UEBulkExport/discussions/categories/general) · [Feature ideas](https://github.com/tavridabless/UEBulkExport/discussions/categories/ideas)

> [!CAUTION]
> **Unofficial copy of UEBulkExport and suspected malware**
>
> The repository `https://github.com/Sniiper0/ue-bulk-export-tool` presents itself as a version of UEBulkExport and has no affiliation with this project. Its downloads may contain information-stealing malware (an infostealer). Do not download or run files from that repository. Use the [official UEBulkExport releases](https://github.com/tavridabless/UEBulkExport/releases). A high star count does not establish authenticity, and the stars on the copy may have been artificially inflated.
>
> If you come across the copy, please [report it to GitHub Support](https://support.github.com/contact/report-abuse?category=report-abuse&report=other&report_type=unspecified) for project impersonation and suspected malware distribution.

<p align="center">
  <img src="docs/images/readme-hero.webp" alt="UEBulkExport turns Unreal containers into an organised asset tree" width="980">
</p>

## What is new in UEBulkExport 3.1

UEBulkExport 3.1 shares the active game source across Export, Browser and Blueprints, stores recent AES keys in the operating system vault, and adds local tool checks, three-step workflows and common diagnostics.

[Changelog](CHANGELOG.md)

## UEBulkExport 3.0.0 in action

**MP3 and OGG export.** On the Export page, select **Converted files** and choose **MP3** or **OGG** under **Audio format**, next to the mesh format. The app uses FFmpeg from PATH or the executable selected under **Helper tools**.

![The v3.0.0 Formats section with MP3 selected](docs/images/v3-audio-mp3.jpg)

**Blueprint recovery coverage.** In **Blueprints**, choose a container and click **Assess coverage** to see which classes and functions can be recovered, which need stubs, and the decoded instructions. This report is from a small demo Blueprint cooked in Unreal Engine 5.8.

![Coverage and decoded instructions for the demo Blueprint](docs/images/v3-blueprint-coverage.jpg)

---

## What this is

UEBulkExport is a Windows desktop application for inspecting and exporting complete cooked
Unreal Engine containers (`.pak`, `.utoc` and `.ucas`). It can extract cooked packages, convert
supported assets to common formats, dump serialized properties to JSON, or make a byte-exact copy
of container entries. The original directory tree is preserved in the output.

The default **Game packages** result (`legacy` mode) extracts `.uasset`/`.umap` packages together
with their `.uexp`/`.ubulk`/`.uptnl` payloads and does not write JSON. IoStore packages are
converted from Zen to the traditional cooked package layout with
[retoc](https://github.com/trumank/retoc). Choose **Converted files** (`full`) or **Data for
comparison** (`json`) when you need converted files or property data instead.

### What it is built on

**Container reading and asset conversion use
[CUE4Parse](https://github.com/FabianFG/CUE4Parse) and CUE4Parse-Conversion.** IoStore-to-legacy
cooked package conversion uses [retoc](https://github.com/trumank/retoc). CUE4Parse and
CUE4Parse-Conversion are Apache-2.0; retoc is MIT licensed.

UEBulkExport provides the desktop workflow and the orchestration around those libraries: path
discovery, container scanning, selection and filtering, work scheduling, multi-pass export,
resumable runs, progress reporting, and diagnostics. The desktop application and the optional
command-line frontend use the same core, and the
[notices](THIRD-PARTY-NOTICES.md) spell out exactly who did what.

**This is not an uncooker.** Cooking removes editor-only data, so extracted packages are not the
original editable assets. Unreal Editor supports opening only some cooked asset types, generally
read-only, with cooked-content support enabled in the project. Blueprint source graphs cannot be
recovered from cooked packages. The explicit `json` mode still writes serialised properties.

---

## Desktop interface

`UEBulkExport.exe` is a desktop application built with [Avalonia](https://avaloniaui.net/)
(MIT). It is the main way to use the tool: install the release, start UEBulkExport and
configure the export without writing a command.

![The Export page of UEBulkExport](docs/screenshot.png)

The pages:

- **Export** — point it at a game and the window reads it by itself: it finds the containers,
  reads the engine version from the game executable, reports encrypted containers (and asks for an
  AES key only then) and looks for a mappings file. You choose what you want to get and where to
  save it. Mesh and audio formats appear under **Converted files**. Filters, other formats, worker
  threads, helper tools and the equivalent command line are under **Advanced options**.
  The bottom bar shows readiness. **Check export plan** beside the start button previews the job. Live progress
  includes throughput and ETA, followed by a result summary and shortcuts to the output, log and
  `errors.csv`. **Select failed files** lets you adjust the current settings and export those
  inputs again. Recent games are one click away.
- **Performance** — while an export or a migration runs, a panel on its page charts disk read
  and write speed and the processor, memory and graphics load of the whole computer, second by
  second, and names what holds the run back (for example *Disk-bound · busy 96 %*). Hover over a
  chart for the readings at any moment; the history stays after the run for a look back.
- **Migrate to UE** — rebuilds assets from a UE4 cooked dump inside your own Unreal project; see
  [Migrating assets to another engine version](#migrating-assets-to-another-engine-version).
- **Plugins** — discovers extension manifests without executing their DLLs, shows their icon,
  description and compatibility status, and loads only explicitly enabled plugins after restart.
  A plugin can add its own navigation page; see [Desktop plugins](docs/plugins.md).
- **Browser** — inspect the mounted folder tree, search and filter entries by type, view paths and
  sizes, select individual files or folders, export only the selection, or add it to the exclusion
  list. Locked containers are identified when an AES key is missing or incorrect.
  Large folders use pages of 5000 rows with a total match count and Previous/Next navigation;
  checked files remain selected across pages and filters until the source changes.
  Select a folder row and press Enter or use **Open folder** in the details panel.
  **Go to Export** opens the Export page with the displayed scope. Check the mode and destination
  there before starting.
- **Log** — everything the exporter reports, filtered by level, with copy, clear and follow.
  The window retains the latest 20,000 entries, with a bounded pending queue; the export's file
  log is not truncated. Follow also scrolls to the latest records when opening the page or enabling it.
- **Settings** — language (English / Russian; a restart notice appears after a change), theme
  (Light / Dark / System), remember last paths, confirm closing while an export runs, default
  worker threads, system notifications, default helper binary paths, reset.
- **About** — version, dependencies, licence, documentation and project links.

The **Command line** section of the Export page shows the current export options for
`UEBulkExport.Cli.exe`. The copied command omits saved and typed AES keys. Supply any required
keys separately with `--aes`.

Use **Settings → Advanced → Check tools** to see resolved paths, file versions when available,
and which tools need attention. From a terminal, run `UEBulkExport.Cli tools` or `UEBulkExport.Cli tools --help`.
The check reads local files without starting tools or downloading components.

Dropping a game folder or a `.utoc`/`.pak` file onto the window fills in the source; dropping a
`.uproject` opens **Migrate to UE** with it as the target project. A fresh install starts in the
language chosen in the installer (English otherwise) with the light theme; both are changed on
the Settings page and remembered. Settings are stored per user in
`%LOCALAPPDATA%\UEBulkExport\settings.json`. Should the window fail to start, the exception is
written to `%LOCALAPPDATA%\UEBulkExport\crash.log`.

Recent game profiles keep the path to the selected mappings file. Their AES keys are stored in
Windows Credential Manager, or in Secret Service on Linux builds with `secret-tool` installed.
On startup, UEBulkExport migrates keys from older settings. If the vault is unavailable, the
original file is kept so migration can be retried. Selecting a recent game restores its saved
keys and mappings path. Newly typed keys remain usable in the current export if they cannot be saved.

On Windows, the application posts a system notification when an export, dry run or migration
finishes, fails, is cancelled, or pauses for a decision. Clicking it restores UEBulkExport and
opens the relevant page. Per-file failures are combined into one final notification, and the
Settings page includes a **Test notification** button. Windows 10/11 uses a real toast retained in
Action Center, with the notification-area balloon kept as a fallback for portable and older systems.
The feature can be disabled in **Settings**.

For scripts and CI, use `UEBulkExport.Cli.exe`. The GUI executable also accepts command-line
arguments for compatibility, but as a Windows GUI-subsystem executable it does not reliably block
an interactive shell or return its exit code there.

---

## Workflow controls

The Export page keeps the source, mode and destination together. Recipes have their own menu.
Open **Advanced options** for formats, filters, helper paths and the equivalent command line.
When whole-container IoStore conversion conflicts with a selection, **Choose byte-for-byte copy** keeps
the selection and changes the mode before export.

In **Full** mode, **Asset sample** converts a small selection of textures, meshes, animations,
audio, levels or materials. The separate report shows requested, tested and converted counts
for each type, plus candidates that produced no file or failed. The search continues for
working candidates within its package limit. The CLI returns 2 if coverage remains incomplete
or a read or conversion failed. Output from successful probes is kept.

Use **Compare** to find added, removed or changed packages and files. The fast check compares
paths and sizes. Enable SHA-256 to detect same-size edits. Each package lists the files that
changed, and checked rows survive path and change-type filters. When the newer source is a
folder with unique paths, review can include all addressable files of each selected package.
For ambiguous package layouts the comparison shows the affected files individually.

**Save changes** records the chosen changes and fingerprints of both archive sets. Open that
manifest on another computer, choose local sources and supply each build's AES keys as needed.
After verification, additions and changes can be exported with their files from the new build.
Removed groups remain available for review.

Use **Save recipe** and **Open recipe** on the Export page to reuse formats, filters, the engine
profile and optional virtual path selections. Choose local paths and enter any AES keys on the
Export page after opening a recipe.

The Browser can optionally search all subfolders by file name or virtual path. Click the Name,
Type or Size header to change sorting; **Tick this page** and **Tick all matches** are separate
actions. Matching byte totals refer to source metadata, not converted output size.

Export resource presets change only worker count and the raw input budget. In raw mode,
`--max-inflight-mb <MiB>` (default 256, 0 disables) limits concurrent reads using known source
sizes; larger and unknown-size entries run alone. This is not a total RAM limit and more workers
do not guarantee higher throughput. Formats, durable writes and checkpoint compatibility are unchanged.

After a cancelled or unsuccessful export, **Continue previous export** uses the saved request and
file selection, not the current form, with resume enabled. The request lasts for this application
session only. Keep source files and automatically discovered dependencies unchanged; discovery
runs again. A GUI dry run with a Browser selection no longer creates the output or `_selection.txt`.

**Check migration plan** reads source metadata and the `.uproject` descriptor without running
Unreal Editor or external conversion tools, creating working folders or saving target assets.
It reports incomplete payloads, missing tools, Python plugin requirements and cooked-content
limitations. A passed requirements check is not proof that conversion or a particular engine
version works. Actual version migration still needs representative cooked assets and a target editor.
With an existing import record, a later run reports source changes as stale by default.
Choose **Replace changed assets** to reimport the changed assets and keep unchanged results.

## Blueprint and C# recovery preview

The **Blueprints** page and the `blueprint` command inspect generated classes retained in cooked
packages. The report includes parent classes, available members and defaults, function signatures,
decoded Kismet instructions and directly identifiable control-flow edges. Limits and unresolved or
missing data are visible in the report. The CLI exits with 2 for an empty or incomplete scan.

Run `blueprint dump` to recover supported Blueprint classes. It creates a UE 5.8 project, a
dependency map and a coverage report. Editable Blueprints preserve their source mount and folders
under `/Game/RecoveredBlueprints`. For example, `/Game/Actors/BP_Door` becomes
`/Game/RecoveredBlueprints/Game/Actors/BP_Door`.
It transfers referenced `/Game` StaticMeshes from the archives, including meshes used by component
overrides. The new assets keep their original object paths, sockets, readable consecutive render LODs
and supported simple collision primitives. Shared material and texture dependencies are imported
once. The editor creates editable materials from recognized named parameters in cooked material
caches and instance overrides, including emissive color and textures, specular textures and scalar
ambient occlusion. It decodes supported Texture2D inputs. Installed `/Engine` references resolve
in the target editor.
`mesh-imports.json` lists data that could only be partially recovered. Original material graphs,
complex collision data and stripped LODs may be unavailable in the cooked build.
Use `--managed-dir` to scan loose managed binaries for verified original C# in matching Portable PDBs.
Add `--decompile-csharp` to generate C# projects for assemblies with no recovered originals.

```bat
UEBulkExport.Cli blueprint dump --out "D:\Recovery" --editor "C:\UE_5.8\Engine\Binaries\Win64\UnrealEditor-Cmd.exe" --managed-dir "D:\Build\Binaries\Managed" --paks "D:\Build\Paks" --game 5.8
```

The output is stored in a new `recovery-…` folder. Open `Project\RecoveredProject.uproject` when the
run creates assets. `recovery-result.json` points to the generated files, and `blueprint-plan.json`
lists excluded classes and reconstruction gaps. Exit code 2 indicates a saved result with gaps.

The dump scans all selected packages by default. Use `--max-packages` to bound the scan and
`--max-instructions` to set the instruction budget per package. To continue an interrupted dump,
replace `--out` with `--resume "D:\Recovery\recovery-…"` and keep the source and recovery settings.
On the **Blueprints** page, choose the source, assess coverage, then start recovery. **Resume dump**
opens an existing recovery folder. After a run you can open the project, the Blueprint skips or
the dump folder. Use `--batch-plan` or the **Links** menu to save a plan without launching Unreal Editor.

Add `--audio mp3` or `--audio ogg` to save readable project audio in the dump's `Audio` folder.
The audio pass uses the entire selected container source, including when the Blueprint scan targets
a single package. It includes supported standalone media beside the containers, UE sound assets,
Wwise WEM/BNK/PCK, FMOD banks, CRI audio banks and audio tracks in video. Available Wwise event
names are matched by media ID. FMOD and CRI banks use the subsong names exposed by vgmstream.
Set `--ffmpeg` if FFmpeg is outside `PATH`. Game codecs and some banks require
`vgmstream-cli` (`--vgmstream`). Keep `ffprobe` alongside FFmpeg to enumerate all audio tracks in video.

The C# pipeline feeds decoded PCM/WAV to the MP3 or Vorbis encoder through pipes. Valid native
Vorbis is copied directly for OGG output. MP3 downmixes multichannel sources to stereo. Use
`--dump-failed-raw` to retain bytes and format details for failed inputs in `AudioFailed`.

On Windows, supply a RAD Audio decoder with `--radadec "C:\Tools\radadec.exe"` or put
`radadec.exe` on `PATH`. Both inline and stream-cached Unreal RADA SoundWaves are supported.
For encrypted CRI HCA (type 56), pass `--cri-hca-key-file <file>` or place `<bank-name>.hcakey`
or `.hcakey` beside the file. The key file can contain a decimal number, `0x`-prefixed hexadecimal
or the binary CRI key. UEBulkExport verifies the key against the HCA frames and applies the AWB
subkey before encoding. An external ACB cue sheet supplies track names for its AWB.

```bat
UEBulkExport.Cli blueprint --report blueprint.json --pseudocode kismet.txt --dependency-map links.json --linked-plan plan.json --class "/Game/BP_Example.BP_Example_C" --paks "D:\Build\Paks" --game 5.8 --include "/(BP_Example|BFL_Example)[.]uasset$"
UEBulkExport.Cli blueprint restore --plan plan.json --editor "C:\UE_5.8\Engine\Binaries\Win64\UnrealEditor-Cmd.exe" --project "D:\Recovery\Recovery.uproject"
```

Use the exact class path printed by the scan for `--class`. The desktop **Links** tab and the JSON
dependency map show observed parent, function call and directly referenced type relationships.
The map distinguishes inspected targets, references outside the scan, native targets and unresolved
calls. In the desktop, select a linked class to inspect it or show indirect links within the scan.
The optional `--pseudocode` listing shows function signatures, Kismet VM offsets, and bytecode
status. It prints recognized assignments and branches as pseudocode and keeps opcode names for
expressions without a shorthand.

Reconstruction creates editable Actor Blueprints and Blueprint Function Libraries in a Windows UE 5.8
project with the Python Editor Script Plugin. The supported scalar types include Boolean, 32-bit and
64-bit integers, single- and double-precision numbers, strings and Unreal names. Supported bodies
include constant returns, direct parameter returns, a Boolean branch with two literal returns, and
verified calls to pure Blueprint Function Library functions that return their single scalar argument.
They also include subtracting a constant from an `int32` input or from one field of a native
`FIntPoint` input while forwarding the other field. These two shapes use the engine's integer
subtraction node. A linked plan
also supports proven reads and writes of scalar instance members, multiple custom events with
typed scalar parameters and supported assignments, and virtual calls to supported pure functions
without arguments on a typed Blueprint object input. When the editor assigns a generated event
name, recovery can preserve the original callable entry point with a forwarding function.
For a user-defined struct with Name, String, Int32, or Text fields, recovery can recreate the
struct asset, class defaults, and the complete Make/Break pattern that subtracts a literal from
one field, writes the updated instance property, and returns it. The CLI builds a temporary UE
editor bridge for plans with user-defined structs, using the selected UE 5.8 installation and its
supported MSVC toolchain and Windows SDK. The recovered assets use standard Blueprint nodes.

Plans can restore local SceneComponent, StaticMeshComponent and CameraComponent trees on an Actor
Blueprint, including available relative transforms, visibility flags, mesh references and supported
socket attachments. Camera recovery includes available field of view, aspect ratio and pawn-control settings.
Derived Actor Blueprints can inherit the reconstructed parent, override a supported pure function,
and retain serialized scalar defaults and supported component template overrides. The plan creates
the needed classes before their descendants and callers. Include the relevant classes in the scan.

For local SkeletalMeshComponents, the dump imports readable skinned LOD0 geometry and creates one
shared Skeleton for compatible meshes. It can bake a referenced single-node AnimSequence into
editable bone tracks and restore its playback settings. The coverage report flags omissions such as
Animation Blueprint graphs, curve and notify data, extra skeletal LODs, and original physics and materials.

The [Shipping Gauntlet probe](tools/blueprint-recovery/gauntlet/README.md) verifies a live Blueprint
actor in a packaged PAK or IoStore build.

When restoring a standalone plan, use StaticMesh assets available in the target Unreal Editor
project. To use a mesh available at another path, pass `--mesh-map` to `blueprint restore` or
`blueprint dump`. Explicit mappings take precedence over automatic transfer and use exact
Unreal object paths.

```json
{
  "schemaVersion": 1,
  "meshes": {
    "/Game/Geometry/SM_Table.SM_Table": "/Game/Imported/SM_Table.SM_Table"
  }
}
```

Socket attachments require the socket on the selected StaticMesh. Use a prepared target project
with `blueprint restore --project ...` for meshes you imported yourself.
Use `--plan` for a single class.
Other supported signatures receive marked stubs, and the report records omissions. Original editor
layout, macro boundaries, arbitrary event graphs and native function bodies are outside this scope.
Use assets you have the right to recover and supply a local AES key or mappings if required.

The `source` command checks a managed C# assembly for original source stored in its embedded or
matching sidecar Portable PDB. It copies verified bytes into a fresh folder without invoking the
assembly. If the PDB contains no embedded source, the command reports the missing documents.

```bat
UEBulkExport.Cli source --assembly "D:\Build\Binaries\Managed\MyGame.dll" --out "D:\Recovery"
```

`source decompile` uses ILSpy to generate editable `.cs` files and an SDK project from managed IL
without a PDB. It reports unresolved assembly references. Add `--reference-dir` for directories
containing dependencies. Build the generated project with the .NET 10 SDK and the targeting pack
for the framework listed in the report. Decompiled sources approximate the original code.
Project generation completes without compiling or running the assembly.

```bat
UEBulkExport.Cli source decompile --assembly "D:\Build\Binaries\Managed\MyGame.dll" --reference-dir "D:\Build\Dependencies" --out "D:\Recovery"
```

### Scripts stored as container entries

```powershell
UEBulkExport.Cli scripts --paks "D:\Build\Paks" --out "D:\Recovery" --game 5.8
```

The command copies Lua, JavaScript, TypeScript, AngelScript, Python, and JavaScript/TypeScript
source maps byte for byte. It preserves directory paths and keeps bytecode in its original format.
Open `Scripts\scripts-report.json` for the selected paths, export status and any locked containers.
Use `--include` and `--exclude` to filter container paths. Rerunning the command resumes completed
entries whose files still exist with their recorded lengths. Coverage is limited to scripts stored
as separate virtual filesystem entries.

## Output

<p align="center">
  <img src="docs/images/export-pipeline.webp" alt="Export pipeline: reading the container, processing, four kinds of result and the final folder tree" width="920">
</p>

By default, the container's package tree is mirrored. For a package, the output is its cooked
`.uasset` or `.umap` plus any associated `.uexp`, `.ubulk` and `.uptnl`. No `.usmap` is needed.
Legacy `.pak` entries are extracted directly; IoStore packages are converted to legacy cooked
layout by retoc. Neither route recreates uncooked editor data.

With `--mode full`, the tool instead writes converted files:

| Asset | Output |
|---|---|
| any `.uasset` / `.umap` | `.json` with every property of every object; sub-objects under a `<AssetName>/` folder |
| `UTexture2D`, `UTextureCube`, `UTexture2DArray` | `.png` (or `.tga` / `.jpeg` / `.webp`) |
| `UStaticMesh`, `USkeletalMesh` | `.glb` (or ActorX `.psk`/`.pskx`, `.uemodel`, `.usda`) |
| `USkeleton` | `.pskx` — glTF cannot hold a skeleton on its own |
| `UAnimSequence`, `UAnimMontage`, `UAnimComposite` | `.psa` (or `.ueanim`, `.usda`) |
| `USoundWave`, `UAkMediaAssetData` | Original stream and, when supported, a decoded WAV or the selected MP3/OGG |
| `UWorld` (`.umap`) | `.usda` with the full scene graph, plus its referenced meshes |
| materials | `.json`; with `--materials`, a full material export with textures |
| `.ini`, `.png`, `.ttf`, `.svg`, `.locres`, `.mp4`, … | copied verbatim |

---

## Quick start

### 1. Install

UEBulkExport runs on 64-bit Windows 10 version 1607 or later, Windows 11, and Windows Server 2012
or later. The build is self-contained, so no separate .NET installation is needed.

1. Download the latest `UEBulkExport-<version>-win-x64-setup.exe` from
   [Releases](https://github.com/tavridabless/UEBulkExport/releases). `SHA256SUMS.txt` next to it
   lets you check the download: `Get-FileHash .\UEBulkExport-<version>-win-x64-setup.exe`.
2. Run it and choose how to install:
   - **For all users** (recommended) installs into `C:\Program Files\UEBulkExport` and needs
     administrator rights.
   - **Only for me** installs into `%LOCALAPPDATA%\Programs\UEBulkExport` without administrator
     rights.

   The installer is not code-signed yet, so SmartScreen may say *Windows protected your PC*;
   choose **More info**, then **Run anyway**.
3. Pick the installer language (English or Russian); the application starts in the same language
   until you change it in Settings. Accept the Apache-2.0 licence.
4. Choose the folder and the components. **Full installation** is recommended: besides the
   application it adds the native export helpers, the offline documentation and the UE4SS
   mappings helper. **Core application only** installs just the window and the command line
   program.
5. Optionally create a desktop shortcut and add the command line program to `PATH`, then finish;
   the wizard can start UEBulkExport right away.

The Start menu gets two shortcuts: **UEBulkExport** opens the window, and **UEBulkExport CLI**
opens a command prompt with the command line help, ready for the next command. With the `PATH`
option, `UEBulkExport.Cli` works from any console; otherwise call it by its full path, for
example `"C:\Program Files\UEBulkExport\UEBulkExport.Cli.exe" --help`.

**Updating.** Run the setup of the newer version. It recognises the installed copy and says
*Update 2.0.0 → 2.1.0*: the licence, folder, components and shortcuts are taken from the
installed copy, files the new version no longer uses are removed, and your settings are kept.
Close UEBulkExport first; the installer asks you to if it is still running. Running the same
version again reinstalls it and lets you change the components; files of components you deselect
are removed. An older setup asks before it replaces a newer version (unattended installs need
`/ALLOWDOWNGRADE`).

**Uninstalling.** Windows Settings → Apps → Installed apps → UEBulkExport → Uninstall. At the
end, the uninstaller asks whether to delete your settings, recent games and downloaded helper
libraries in `%LOCALAPPDATA%\UEBulkExport` as well; by default they are kept.

**Unattended installation.** The standard Inno Setup switches work, for example
`UEBulkExport-<version>-win-x64-setup.exe /VERYSILENT /ALLUSERS /TASKS="addtopath"`. `/CURRENTUSER`
installs for the current user only; `/LOG="setup.log"` writes a log. Setup always writes a log to
`%TEMP%` as well (`Setup Log <date>.txt`).

### 2. Run an export

Start **UEBulkExport** from the Start menu and select the game directory (or its `Content\Paks`
directory). The window reads it right away and shows what it found: the number of containers and
entries, the engine version and whether anything is encrypted. Choose what you want to get and
where to save it, then press **Start export**. The contents are listed on the Browser page, and
**Check export plan** beside the start button previews the job without exporting files.

For an automated package extraction, run:

```bat
UEBulkExport.Cli --paks "D:\Games\MyGame" --out "D:\Export"
```

`--paks` accepts the game's root folder, the `Content\Paks` folder, or a single `.utoc` file.
Add `--dry-run` to inspect the plan first. On Windows x64, a verified retoc binary is downloaded
on the first IoStore conversion; use `--retoc` to supply your own. The result contains cooked
packages. See [Epic's cooked-content guidance](https://dev.epicgames.com/documentation/unreal-engine/working-with-cooked-content-in-the-unreal-engine)
for editor requirements and type limitations.

### For converted files or JSON: get a `.usmap`

The `full` and `json` modes deserialize properties, and shipping UE5 builds usually store those
properties **unversioned**. Those modes need a mappings file; package extraction does not.

**[docs/mappings.md](docs/mappings.md) explains how to produce one**, which takes about two
minutes with UE4SS. Pick the resulting `.usmap` in the **Mappings** field of the Export page (it
appears when you choose **Converted files** or **Asset properties (.json)**), pass it with `--usmap`, or drop it next to the game's containers, where it is found
automatically.

Run `--mode full` for converted files or `--mode json` for property dumps.

---

## Migrating assets to another engine version

<p align="center">
  <img src="docs/images/asset-migration.webp" alt="Cooked assets migrated into an organised Unreal project" width="920">
</p>

The **Migrate to UE** page turns a loose cooked game dump into ordinary assets of your own Unreal project. It runs
in two stages:

1. [UE Viewer](https://www.gildor.org/en/projects/umodel) handles UE4 dumps, while the built-in
   CUE4Parse path handles UE5 dumps. They export recoverable meshes as glTF, textures as PNG and
   sounds as audio files.
2. Your target `UnrealEditor-Cmd.exe` starts without a window and imports those files into the
   selected project, where they are saved as new assets of that engine version.

Files that are already in the dump as glTF, GLB, FBX, OBJ, PNG, TGA, DDS, JPEG, BMP, EXR, HDR, WAV,
OGG or MP3 are imported directly, without the first stage.

**What you need**

- Windows. The feature is available in the desktop application only; the command line program
  does not have it.
- A loose cooked dump from **UE 4.0–4.27 or UE 5.0–5.8**: a folder of `.uasset` files with their payloads, for
  example the result of a **Game packages** export.
- UE Viewer (`umodel_64.exe`) for UE4. A `.usmap` is optional for UE5 but greatly improves the
  chance of reading every asset; when supplied, it must come from the same game build as the
  dump. Both paths need an installed Unreal Editor. UEBulkExport
  does not download UE Viewer or Unreal Editor.
- A target `.uproject` with the **Python Editor Script Plugin** enabled (*Edit → Plugins*). The
  editor runs the import through Python.

**How to run it**

1. Select the dump folder and the exact engine version it was built with. For UE5, you can leave
   `.usmap` empty and try the migration; if assets fail to read, generate mappings from that same
   build and select them under **Tools**.
2. Choose the target `.uproject`, or press **Suggest** to offer a recently used project when the
   field is empty. UE Viewer and the matching `UnrealEditor-Cmd.exe` are found automatically; the
   **Tools** section shows what was found and opens by itself when something is missing. A path
   you typed is never replaced, and no project is chosen for you at startup.
3. Check the content folder, a path under `/Game` such as `/Game/Migrated`. The bar at the bottom
   of the page says what is still missing.
4. Press **Start migration**. Before anything is written into the project, a confirmation window
   shows the project and the content folder.

If UE Viewer fails on a package, the window shows the error and a **Skip this file and continue**
button. Continuing skips that package and carries on; every skipped or failed file is listed in
`conversion-errors.csv` at the end. Packages with an empty `.uexp` or `.ubulk` payload are
skipped before the export starts. A tool that stops producing output is closed after a long
period of silence (15 minutes for UE Viewer, 30 minutes for the editor), so a hung process does
not block the run.

**Your files stay safe**

- The source dump is only read. Packages that must be skipped are left out of a temporary
  working copy made of hard links (or plain copies on another drive); the dump itself is never
  renamed, moved or changed. The working copy is removed when the run ends.
- With **Replace existing assets** off (the default), a repeated run leaves assets that
  are already in the project untouched and reports them as *Already in the project*, not as
  failures. This also lets you resume an interrupted migration. Turn the option on only when
  you want to import everything again.

**Logs and intermediate files** are kept in the target project, in a separate folder for each
dump: `<project>\Saved\UEBulkExport\DumpConversion\<dump>_<version>_<id>\`. The folder contains:

| File | Contents |
|---|---|
| `Exported\` | Files exported by UE Viewer (UE4) or CUE4Parse (UE5) |
| `umodel.log` | UE Viewer output |
| `unreal-import.log` | Unreal Editor output, including Python errors |
| `conversion-errors.csv` | Files that were skipped or not imported, with the reason |
| `import-ledger.json` | Which source file produced which asset; used by repeated runs |

**Limitations.** Migration rebuilds assets from cooked data; it is not an uncooker. Meshes,
textures and supported audio can be restored. Original Blueprint graphs, materials, levels, Niagara
systems and other editor-only data were removed when the game was cooked and cannot be
recovered. ActorX animation files (`.psa`, `.psk`) are listed in the report but are
not imported, because Unreal Engine 5 cannot read them natively. Only migrate assets you have
the right to use.

---

## Modes

<p align="center">
  <img src="docs/images/export-modes.webp" alt="Four results: game packages, converted files, data for comparison and an exact copy" width="860">
</p>

| Mode | In the window | Mappings | What it does |
|---|---|---|---|
| `legacy` *(default)* | Game packages | not needed | Extracts cooked `.uasset`/`.umap` with payloads; converts IoStore to legacy cooked layout using retoc |
| `full` | Converted files | required | Parses every package and converts it to usable formats |
| `json` | Asset properties (.json) | required | Property dumps only — fast, small, great for diffing two builds |
| `raw` | Byte-for-byte copy | not needed | Byte-exact dump of every container entry |
| `list` | Browser page | not needed | Prints the container's contents and exits |

> **Editor limitation:** `legacy` converts the *package layout*, not cooked assets back to their
> uncooked originals. Unreal Editor opens only supported cooked types, generally read-only, when
> configured to allow cooked content. `raw` keeps IoStore packages in Zen layout; those are not
> ordinary editor packages.

To try cooked packages in an Unreal project on Windows, use the same engine version that built
the game (including its minor version), preserve the original `Content` path, and add this to the
project's `Config/DefaultEngine.ini`:

```ini
[/Script/UnrealEd.CookerSettings]
cook.AllowCookedDataInEditorBuilds=True
s.AllowUnversionedContentInEditor=1
```

Copy the package and every associated payload into the matching `Content` path. Epic notes that
asset editors and many classes remain unsupported; this does not make the package editable.


**Newer engine versions.** retoc 0.1.5 accepts explicit Unreal Engine versions through UE5.7.
For UE5.8 and later, UEBulkExport lets retoc infer the version from the containers. This worked on
the tested UE5.8 fixture. Compatibility depends on the container. If conversion fails, use
**Byte-for-byte copy** (`raw`), **Converted files** (`full`), or a compatible retoc build via
**Helper tools** (`--retoc`).

---

## Options

The desktop interface exposes the normal export workflow. For scripting and advanced automation,
run `UEBulkExport.Cli --help` for the authoritative command-line reference.

### Paths

| Option | Meaning |
|---|---|
| `--paks <path>` | Paks folder, any folder above it, or a single `.utoc` file |
| `--out <dir>` | Destination folder |
| `--usmap <file>` | Mappings file. Auto-detected when exactly one `.usmap` sits next to the executable, in the working directory, or beside the containers |

### Core

| Option | Meaning |
|---|---|
| `--mode legacy\|full\|json\|raw\|list` | See [Modes](#modes) |
| `--game <version>` | Engine version, default `GAME_UE5_3`. Accepts `5.3`, `UE5_3`, `GAME_UE5_3` |
| `--aes 0x…` | AES key for encrypted containers. Repeatable; `--aes <guid>:0x…` ties a key to one container |
| `--threads <n>` | Worker threads, default = CPU count − 1 |
| `--max-inflight-mb <MiB>` | Raw source metadata read budget, default 256; 0 disables; not a total RAM limit |
| `--dry-run` | Report the plan and write nothing |
| `--retoc <file>` | retoc executable for IoStore legacy conversion; auto-downloaded on Windows x64 if omitted |
| `--verbose` | Log every file written |
| `--version` | Print the version and exit |

### Filtering

| Option | Meaning |
|---|---|
| `--include <regex>` | Only entries whose container path matches; unavailable for IoStore in `legacy` mode |
| `--exclude <regex>` | Skip entries whose container path matches; unavailable for IoStore in `legacy` mode |
| `--paths-file <file>` | Export only the entries listed in the file, one container path per line. The window writes `_selection.txt` for its tick-box selections, so a GUI export can be repeated from a script |

### What to write

| Option | Meaning |
|---|---|
| `--no-json` | Skip property dumps |
| `--no-assets` | Skip mesh/texture/audio/animation conversion |
| `--no-raw-misc` | Skip loose non-package files |
| `--no-worlds` | Skip `.umap` levels |
| `--audio <format>` | Select `wav` (default), `ogg` or `mp3` for audio conversion in Full mode |
| `--no-audio-convert` | Keep the original audio streams and skip conversion |
| `--raw-packages` | Also dump the untouched `.uasset`/`.ubulk` bytes |
| `--materials` | Export materials as assets, and let meshes pull in their materials and textures |
| `--overwrite` | Re-export entries already recorded as done |

### Formats

| Option | Values |
|---|---|
| `--mesh` | `gltf2` *(default)*, `actorx`, `ueformat`, `usd` |
| `--anim` | `actorx` *(default)*, `ueformat`, `usd` |
| `--texture` | `png` *(default)*, `tga`, `jpeg`, `webp` |
| `--quality` | `highest` *(default)*, `lowest`, `all` — which mesh LODs to write |
| `--nanite` | `nonanite` *(default)*, `naniteonly`, `nanitefirst`, `nanitelast` |
| `--sockets` | `bone` *(default)*, `socket`, `none` |
| `--all-mips` | Write every texture mip |
| `--no-morphs` | Skip morph targets |
| `--platform` | `DesktopMobile` *(default)*, `XboxAndPlaystation4`, `Playstation5`, `NintendoSwitch` |

### Helper binaries

| Option | Meaning |
|---|---|
| `--oodle <file>` | Oodle library. Auto-detected, else downloaded |
| `--zlib <file>` | zlib-ng library. Same treatment |
| `--vgmstream <file>` | `vgmstream-cli`, used to turn BINKA/ADPCM audio into `.wav` |
| `--ffmpeg <file>` | FFmpeg executable for MP3 and OGG encoding |

### Exit codes

`0` — success. `1` — the run could not start (bad arguments, missing paths) or crashed. `2` — the
run finished with failed entries, or was cancelled.

---

## Recipes

**Game content only, skipping stock engine assets and levels**, in conversion mode:

```bat
UEBulkExport.Cli --paks "D:\Games\MyGame" --out "D:\Export" --mode full --exclude "^Engine/" --no-worlds
```

**Only the textures, as TGA:**

```bat
UEBulkExport.Cli --paks "D:\Games\MyGame" --out "D:\Textures" ^
             --mode full --no-raw-misc --include "/Textures?/" --texture tga
```

**Meshes and skeletons for Blender's PSK/PSA importer:**

```bat
UEBulkExport.Cli --paks "D:\Games\MyGame" --out "D:\Meshes" --mode full --mesh actorx --no-json
```

**Check texture conversion before a bulk export:**

```bat
UEBulkExport.Cli sample --type texture --per-type 2 --paks "D:\Games\MyGame" --out "D:\Checks"
```

**Compare two builds and verify same-size files:**

```bat
UEBulkExport.Cli compare --before "D:\Games\MyGame-1.0" --after "D:\Games\MyGame-1.1" --hash --json
```

Add `--groups --save-manifest "changes.json"` to save the grouped comparison. To verify
and preview the recorded export scope on another machine:

```bat
UEBulkExport.Cli compare --apply-manifest "changes.json" --before "D:\Builds\Old" --after "D:\Builds\New" --out "D:\Changes" --dry-run
```

Use the same command without `--dry-run` to export the recorded scope.

**Save a portable recipe and run it with local inputs:**

```bat
UEBulkExport.Cli recipe save textures.json --mode full --include "/Textures?/" --texture tga
UEBulkExport.Cli recipe run textures.json --paks "D:\Games\MyGame" --out "D:\Textures"
```

For encrypted sources, add `--aes <key>` to `recipe run`, or pass separately scoped
`--before-aes <key>` and `--after-aes <key>` to `compare`. Recipe JSON holds portable options
and virtual paths. Local mappings, helper tools, paths and AES credentials are supplied at run time.

**Encrypted containers:**

```bat
UEBulkExport.Cli --paks "D:\Games\MyGame" --out "D:\Export" ^
             --aes 0x0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF
```

---

## Resuming, logs and errors

Every fully processed entry is appended to `_completed.<mode>.txt` in the output folder. Its files
are first created in staging, flushed to disk, and atomically moved to their final paths. A power
loss therefore cannot turn a truncated `.uasset`, `.uexp`, `.ubulk`, or converted file into a
completed result. The next run verifies the journal, file lengths, source containers, and export
settings, keeps finished work, and retries only incomplete entries.

Legacy IoStore conversion runs through retoc in staging after ordinary entries. Cancelling it keeps
the ordinary files that already finished, while the incomplete retoc phase is safely retried by the
next run. One bad ordinary entry is reported without stopping the remaining work. `--overwrite`
starts fresh. Ctrl+C, Cancel, and closing the window stop active work, flush the journal, and only
then finish the run.

Two more files may land in the output folder:

- **`UEBulkExport.log`** — the full run log. Runs into the same folder are appended, each
  starting with a `----- run started … -----` line.
- **`errors.csv`** — one row per entry that could not be converted, with the exception and
  message. The five most common causes are printed at the end of the run.

The summary counts **failed entries** (container entries that produced nothing) separately from
**failed objects** (single objects inside an otherwise exported package).

In `full` mode, the summary also reports a **`no converter`** count. Those are objects CUE4Parse
has no file format for — components, anim notifies, blueprint nodes, actors inside levels. Their
properties are in the `.json` output. Assets that hold no data on disk are skipped
deliberately: `TextureRenderTarget`, `MediaTexture`, `BinkMediaTexture` (filled by the engine at
runtime) and `BlendSpace` (a set of blending rules, not an animation).

---

## How it works

A few details that are not obvious, and cost time to rediscover:

**The `full` mode needs multiple passes.** CUE4Parse's `ExportSession` keys its queue by object path, so
queuing two exporters for the same object silently drops one. The property dump and the asset
conversion therefore run as separate sessions. Animations, standalone skeletons and levels each
need a format glTF cannot provide, so they run as further passes with their own options —
animations and skeletons as ActorX, levels as USD.

**Levels are expensive.** A `.umap` exported as USD drags in a `.usda` copy of every mesh it
references. Expect hundreds of megabytes and tens of thousands of extra files, partly duplicating
what `.glb` already holds. `--no-worlds` if you only want assets.

**Sound has no exporter.** `USoundWave` is the one asset class CUE4Parse does not export, so
UEBulkExport decodes it directly and, when vgmstream is available, converts Bink to `.wav`.

**Native libraries are fetched, not vendored.** See [Dependencies](#dependencies).

---

## Dependencies

Nothing is committed to this repository except source code. Everything else is restored, unpacked
or downloaded. Full detail, with licences, in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

| Component | Licence | How it arrives |
|---|---|---|
| CUE4Parse, CUE4Parse-Conversion | Apache-2.0 | NuGet, on restore |
| retoc 0.1.5 (IoStore legacy conversion) | MIT | Verified download on Windows x64 or supplied via `--retoc` |
| Newtonsoft.Json | MIT | NuGet, on restore |
| Avalonia, Avalonia.Themes.Fluent, Avalonia.Fonts.Inter (window only) | MIT; Inter font OFL-1.1 | NuGet, on restore |
| CommunityToolkit.Mvvm (window only) | MIT | NuGet, on restore |
| `CUE4Parse-Natives` (ACL animations) | Apache-2.0 | Lifted from the CUE4Parse 1.2.2 package at build time; downloaded at runtime if missing |
| `Detex` (BC/ETC/ASTC textures) | ISC | Unpacked from a resource embedded in CUE4Parse-Conversion |
| `zlib-ng` | zlib | Downloaded on first run |
| Oodle Data Compression | **Proprietary** | Downloaded on first run. Never redistributed here — see the notices |
| vgmstream *(optional)* | ISC | You supply it with `--vgmstream` |
| FFmpeg *(optional)* | Depends on the FFmpeg build | Use a build from `PATH` or supply it with `--ffmpeg` |

---

## Building from source

Requires the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```bash
git clone https://github.com/tavridabless/UEBulkExport.git
cd UEBulkExport
dotnet publish src/UEBulkExport     -f net10.0-windows10.0.18362.0 -c Release -r win-x64 --self-contained -o artifacts/publish
dotnet publish src/UEBulkExport.Cli -c Release -r win-x64 --self-contained -o artifacts/publish
```

`artifacts/publish/` then holds `UEBulkExport.exe` and `UEBulkExport.Cli.exe` side by side; they
run directly, without an installed runtime.

For development, `dotnet build UEBulkExport.slnx -c Release` is enough; it needs .NET 10.
`dotnet test tests/UEBulkExport.Tests -c Release` runs the unit tests, which need neither network
access nor game files.

The solution is laid out as:

| Project | What it is |
|---|---|
| `src/UEBulkExport.Core` | Library with all the export logic: discovery, options, the exporter, retoc, reporting |
| `src/UEBulkExport.Cli` | Console front end → `UEBulkExport.Cli.exe` |
| `src/UEBulkExport` | Desktop window (Avalonia) → `UEBulkExport.exe` |
| `tests/UEBulkExport.Tests` | xunit tests for the core |

Releases ship a Windows build only, and that is a deliberate choice rather than an oversight.
Everything a real export leans on outside managed code — the Oodle decompressor that almost every
modern container needs, the ACL native behind animation export, vgmstream — is published by its
upstream for Windows alone.

Other runtime identifiers do build and are covered by CI, so `linux-x64` and `osx-arm64` are
perfectly usable for containers that avoid Oodle compression. Animation export there needs a
native library built from the `CUE4Parse-Natives` sources in the CUE4Parse repository; without
it, animations are skipped and everything else still works.

---

## Contributing and security

- **[CONTRIBUTING.md](CONTRIBUTING.md)** — how to build the project, shape a change and send a pull request.
- **[CODE_OF_CONDUCT.md](CODE_OF_CONDUCT.md)** — how we treat each other here and how to report a problem.
- **[SECURITY.md](SECURITY.md)** — how to report a vulnerability. Please do not open a public issue
  for it: send a private report from the repository's **Security** tab.

---

## Legal

This tool reads files you already have. It does not circumvent DRM, does not break encryption
(you supply any AES key yourself), and does not redistribute anyone's assets.

What you may do with what comes out is a separate question, governed by the licence of the game
you extracted it from. Exported assets are the property of their owners. Personal study,
modding where the publisher allows it, and working with your own projects are the intended uses.
Redistributing extracted assets generally is not.

UEBulkExport is not affiliated with Epic Games, the CUE4Parse project, or the UE4SS project.
"Unreal" and "Unreal Engine" are trademarks of Epic Games, Inc.

---

## Credits

- **[FabianFG and the CUE4Parse contributors](https://github.com/FabianFG/CUE4Parse)** — the
  library that does the actual work.
- **[The UE4SS contributors](https://github.com/UE4SS-RE/RE-UE4SS)** — for making mappings
  obtainable at all.

## License

[Apache-2.0](LICENSE). See [NOTICE](NOTICE) for the attribution this licence requires you to
carry.

---

<p align="center">
  <img src="docs/images/banner.webp" alt="UEBulkExport: game files flowing out of a container" width="820">
</p>
