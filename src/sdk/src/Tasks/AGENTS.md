# Tasks Agent Instructions

Guidance for changes under `src/Tasks` (MSBuild tasks, targets, and SDK build messages).

## Where things live

`Microsoft.NET.Build.Tasks` and `Microsoft.NET.Build.Extensions.Tasks` build for
both `net472` and current .NET, so code added to them must stay
`net472`-compatible (no .NET-only APIs). `Common` is linked shared source
compiled into each, so it inherits that constraint; `sdk-tasks` is
current-.NET-only:

| Project | Role |
|---------|------|
| `Microsoft.NET.Build.Tasks` | The core `Microsoft.NET.Sdk` task assembly **and** the targets that compose `dotnet build`. Ships in the SDK. |
| `Common` | Common shared source **linked into** both task assemblies — not its own package. |
| `Microsoft.NET.Build.Extensions.Tasks` | Tasks/targets for desktop/.NET Framework projects built **outside** the SDK. |
| `sdk-tasks` | Build-time-only tasks for **this repo's own** build/packaging — never shipped to users. |

### Inside `Microsoft.NET.Build.Tasks`

- Root `*.cs` — the MSBuild `Task` classes.
- `targets/` — the shipping `.targets`/`.props` that drive a build;
  `Microsoft.NET.Sdk.props` / `Microsoft.NET.Sdk.targets` are the top-level entry
  points, and `Microsoft.NET.Sdk.Common.targets` registers the diagnostic tasks.
- `sdk/` — `Sdk.props` / `Sdk.targets`, the entry points when the SDK is referenced
  via the `<Sdk>` attribute.
- `FrameworkPackages/` — per-TFM runtime framework version data.

## Declared compiler package inputs

Hardened `ResolveNuGetAssets` publishes `AnalyzerDependencyCandidates` from the
package file inventories in its already-reconstructed assets model. These are
candidates, not selected analyzer dependencies: Roslyn selects companions after
the final `Analyzer` items are available, including package-target additions.
Do not restore configured analyzer resolution or directory scans in compiler
preparation. Explicit `AnalyzerDependency` authoring covers loose/generated files
and package-adjacent files absent from the acquired inventory.
Both [primary](../../../roslyn/src/Compilers/Core/MSBuildTask/Microsoft.CSharp.Core.targets)
and [satellite](Microsoft.NET.Build.Tasks/targets/Microsoft.NET.Sdk.targets)
C# calls consume `_CompilerToolInput` directly from the packaged Build catalog,
not Restore snapshots. `FormatCsc` prepares the response and footprint during
construction. With `UseSharedCompilation=true`, both call `Csc` with
`Persistant="true"` and explicit declarations. The unsandboxed task host
runs the normal compiler-server client. Otherwise use `DeclaredExec` for
isolated compilation with the same response.
SDK acquisition does not register compiler manifest capture; C# and VB consume
the packaged catalog and acquired inventories directly.

Existing per-framework acquisition visits declare finite pack requests and lookup,
version, member-catalog and resource-output bindings through
[`CollectFrameworkPackInputs`](Microsoft.NET.Build.Tasks/CollectFrameworkPackInputs.cs).
After successful root acquisition,
[`WriteFrameworkRestoreInputs`](Microsoft.NET.Build.Tasks/WriteFrameworkRestoreInputs.cs)
validates compatible resource scopes and invokes
[`WriteFrameworkPackInputs`](Microsoft.NET.Build.Tasks/WriteFrameworkPackInputs.cs)
once per shared output, not once per configured preparation request.
These are raw acquired resources, not configured references, analyzers,
runtime frameworks or apphost paths.
[`PreparedFrameworkTasks`](Microsoft.NET.Build.Tasks/PreparedFrameworkTasks.cs)
reuses SDK selection with those resources during graph construction, without
filesystem/workload discovery fallback. Archive member inventories preserve
analyzer companions absent from FrameworkList; loose packs need explicit catalogs
when FrameworkList is incomplete. `_CompilerFrameworkFile` supplies these candidates
to final analyzer dependency selection.
[`PlatformSDKInputs`](Microsoft.NET.Build.Tasks/PlatformSDKInputs.cs) compiles installed
SDK display-name overrides once at the acquisition boundary, including registered aliases.
[`GetPlatformSDKDisplayNameFromInputs`](Microsoft.NET.Build.Tasks/GetPlatformSDKDisplayNameFromInputs.cs)
selects the current query's name from those native items without I/O, retaining the
ordinary identifier/version fallback. The SDK's late display-name fixup runs at framework
metadata-query/validation time in direct hardened mode, not during evaluation.
Acquisition also publishes the unconfigured `frameworkpackinputs/$(MSBuildProjectFile).g.props`
locator. Import it before the shared facts so alternate Build entry points find the
original acquisition scope. No configured framework/platform writer is registered
in direct mode. The configured preparation closure and framework-discovery
capture are removed. Source-control and Common cache/platform observations use
existing acquisition visits; do not add reference traversal, child Restore or
new configured selection passes just to collect resource facts.
ApiCompat default-suppression facts are also acquisition outputs; no direct
preparation registration depends on the removed framework hook.
Native pack format 2 compiles FrameworkList and RuntimeList attributes, platform rows,
package override relationships and SDK runtime-graph records into item metadata during acquisition.
Do not embed original resource text in `Content` or reparse it during construction;
preserve record order and empty/absent distinctions and leave selection in Build.
The prepared runtime-pack task selects assets from RuntimeList rows, not archive member
names, and shares profile, satellite culture and destination selection with the ordinary task.
SDK and Arcade share the native runtime codec through linked
[`RuntimeGraphInputs`](../../../arcade/src/Shared/RuntimeGraphInputs.cs) source.
[`WriteRuntimeGraphInputs`](Microsoft.NET.Build.Tasks/WriteRuntimeGraphInputs.cs)
compiles acquisition-visible graph bindings into `_RuntimeGraphResource` rows and
unconfigured project import manifests. `RuntimeGraphResource` items declare
additional graphs before acquisition; cold package targets cannot register later
through configured capture. Arcade's FromInputs selectors rebuild the model from
items without JSON parsing or filesystem fallback.

## Dependency manifests

[`GenerateDepsFile`](Microsoft.NET.Build.Tasks/GenerateDepsFile.cs) and
[`WriteDepsFile`](Microsoft.NET.Build.Tasks/WriteDepsFile.cs) identify assets-backed
project references by normalized source-project path, not project, assembly or
package display names. Both use the explicit runtime assembly binding and its
`UserRuntimeAssemblies` destination metadata. Runtime version reads stay in execution;
the declared writer requires the actual DLL input, never a project-file fallback.
Keep [DependencyManifest](Microsoft.NET.Build.Tasks/DependencyManifest.cs) and
its model helpers independent of MSBuild. The SDK binds `DepsItem` to `ITaskItem`;
genbuild compiles the same sources against `ToolItem` in `GenBuild.SdkTools`.
Keep its compile references and declared tool inputs together in
[`GenBuild.SdkTools.props`](../../../../genbuild/sdk-tools/GenBuild.SdkTools.props).
Both writers are file-producing execution actions, not graph-construction tasks.
They may consume assets JSON directly, with explicitly selected template/runtime-graph
JSON and versioned binary inputs as needed. Model selection that only determines
manifest contents belongs inside the action; do not move it to Restore or
construction merely to replace JSON with items. The declared inputs must suffice,
without ambient package/settings lookup or execution-time graph changes.

Hardened Publish selects copy-local conflicts using acquired version facts and
producer metadata. File copies use the statically selected destinations as
declared outputs; the executor owns output directories and cleanup, not
`_IncrementalCleanPublishDirectory` or its legacy file-write ledger.

## Declared ApiCompat reference inputs

The acquisition-visible SDK registers default suppression-file/output bindings
even before newly acquired package targets enable ApiCompat. After successful
root acquisition,
[`WriteApiCompatInputs`](Microsoft.NET.Build.Tasks/WriteApiCompatInputs.cs) observes
presence once per path and publishes one unconfigured
`apicompatinputs/$(MSBuildProjectFile).g.props` per project, with
`_ApiCompatInputsVersion=2`. Preserve negative facts, unchanged-content writes,
up-to-date republication and conflicting-output admission. Direct mode does not
run `_CaptureApiCompatInputs`; its configured writer remains only for legacy
non-direct authoring. Do not add configured package/targeting-pack resolution
or reference-directory inventories to either producer.
[`FormatApiCompatInputs`](../Compatibility/ApiCompat/Microsoft.DotNet.ApiCompat.Task/FormatApiCompatInputs.cs)
selects file inputs during graph construction from existing package inventories,
prepared framework catalogs, current references and explicit `ApiCompatReferenceFile`
items. Loose external directories need an explicit file catalog; do not discover
ambient DLLs. Produced directories use `ApiCompatProducedReferenceFile` members
with required producer ownership, never stale acquired/loose files.
Preserve reference-group ordering and explicit-file precedence in the loader.

## Build diagnostics (NETSDK errors / warnings / info)

These are conventions that aren't visible from the code alone — getting them wrong
breaks localization or silently collides with another PR.

- **Diagnostics are raised from targets, never as literal text.** Use
  `<NETSdkError/>`, `<NETSdkWarning/>`, or `<NETSdkInformation/>` (registered in
  `Microsoft.NET.Build.Tasks/targets/Microsoft.NET.Sdk.Common.targets`) and reference
  the message **by `ResourceName`** from the shared `Common/Resources/Strings.resx`:

  ```xml
  <NETSdkError Condition="'$(TargetFramework)' == ''"
               ResourceName="TargetFrameworkEmpty"
               FormatArguments="$([MSBuild]::Escape('$(SomeValue)'))" />
  ```

- **The NETSDK code lives in the value, not in metadata.** In `Strings.resx` the
  `<value>` begins with the code (`NETSDK1238: The property '{0}' ...`), and the
  `<comment>` carries the localization directives — `{StrBegins="NETSDK1238: "}` plus
  `{Locked="{0}"}` per placeholder (or `{Locked="--option"}` for literal flags).
- **Message entries are append-only.** Add new strings at the **end** of the resx with
  the **next available** NETSDK number, and update the trailing
  `<!-- The latest message added is <Name>. -->` guard comment — it exists so two PRs
  adding a message conflict in git instead of silently reusing a code. (The root
  instructions carry the one-line version of this rule.)
- **`.xlf` files are generated**, never hand-edited — regenerate via `/t:UpdateXlf`.

Diagnostics are covered by tests under `test/Microsoft.NET.Build.Tests/`.
