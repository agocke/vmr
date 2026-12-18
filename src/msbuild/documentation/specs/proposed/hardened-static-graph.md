# Hardened action graph

## Purpose and status

MSBuild becomes a graph compiler: it evaluates projects and target bodies,
writes an executor graph (a BuildXL configuration or `build.ninja`) and concrete
task-invocation manifests, and exits. BuildXL or Ninja then launches independent
task-host console processes. Execution requires
neither the MSBuild engine nor another target interpreter or custom scheduler.

This is experimental, opt-in behavior. Hardened mode requires graph emission
and never falls back to ordinary target execution. A first graph-only path
emits single-project Ninja bundles for the supported subset. Existing
builds remain unchanged outside the opt-in graph/Restore workflow. The
[roadmap](hardened-static-graph-implementation.md) describes the implementation.
For practical migration patterns, see the
[conversion cookbook](hardened-static-graph-migration.md).
The [capture-once fetch proposal](#proposed-capture-once-fetch) describes a
replacement for per-configuration preparation, not implemented behavior.

## Pipeline

1. Run ordinary Restore with `MSBuildRestoreGraphInputs=true` to complete
   restore/fetch and capture the known discovery and cache inputs.
2. In a fresh evaluation, construct the complete requested target closure,
   executing only zero-I/O task invocations.
3. Validate and publish the executor graph and invocation manifests, then exit
   without ordinary target execution.
4. Run BuildXL or Ninja separately to execute the actions.

The current prototype uses global properties; all three paths are absolute.
Restore must have completed before this invocation:

```sh
msbuild Demo.proj -target:Restore -p:MSBuildRestoreGraphInputs=true
msbuild Demo.proj --hardened-graph -target:Build \
  -p:MSBuildEmitActionGraph=/workspace/out/build.ninja \
  -p:MSBuildActionTaskHost=/tools/MSBuild.ActionTaskHost.dll \
  -p:MSBuildActionDotNetHost=/tools/dotnet
ninja -f /workspace/out/build.ninja
```

The `MSBuildEmitActionGraph` extension selects the executor: `.dsc` emits a
[BuildXL graph](#buildxl-graph); any other destination emits Ninja. For example,
`-p:MSBuildEmitActionGraph=/workspace/out/config.dsc` is executed with
`bxl /c:/workspace/out/config.dsc`.

Graph generation must work from clean task outputs. Recording an ordinary
build after executing its tasks does not satisfy this contract.

For this prototype, Restore is deliberately unrestricted, trusted
preparation. It runs without `--hardened-graph`; only the subsequent Build
evaluation constructs an action graph. Use the same configuration,
framework/platform selection, and intermediate paths for both invocations.
Making Restore itself a standalone action graph is deferred.

### Entry requests and expansion

Given explicit entry requests (project, global properties, and targets),
Restore-time input capture must cover the transitive closure of configured
requests needed to construct them, including requests used to discover that
closure. Unsupported requests must be rejected explicitly, not silently omitted.

An outer multi-target build dispatches a separate graph construction for each
selected target framework. For example, `net8.0;net10.0;net11.0` means three
selected inner-build requests and three graphs, not one combined graph. Each
graph contains its own negotiated project-reference closure, which may include
dependencies targeting other compatible frameworks. An explicitly supplied
`TargetFramework` selects one such inner build. The prototype currently requires
selected inner builds; automatic outer-build graph dispatch remains a follow-up.

`Configuration`, `Platform`, and runtime identifiers use their supplied values or
authored defaults. Enumerating possible values does not itself request a
cross-product of builds. Further expansion requires explicit authored dispatch.
Project-reference property overrides and metadata requests remain part of the
reachable request closure. Inspecting another framework's metadata does not
implicitly request its compilation.

NuGet JSON data that influences graph construction must be prepared as MSBuild
item/property facts during Restore, not just a snapshot of a task's selected
outputs. Preserve the underlying framework/RID, dependency, asset and metadata
facts so configuration-dependent selection remains a pure construction-time
operation. Files produced by project references remain future artifact paths
with producer edges; preparation must not require those binaries to exist.
The [initial fact capture](hardened-static-graph-implementation.md#nuget-fact-capture)
serves construction-time consumers; it need not replace execution-time JSON reads.

A file-producing action may read declared JSON directly when that JSON and its
other explicit inputs fully determine the result and its complete footprint is
known during construction. `WriteRuntimeConfig` and `WriteDepsFile` remain
execution actions: framework/dependency-model selection that only affects their
output contents may run there, without returning values to MSBuild or changing
the graph. Declare assets JSON, any selected template/runtime-graph JSON, and
runtime binaries whose versions are read. This does not authorize ambient
package/settings discovery or defer selection needed to bind another action's
parameters, inputs or outputs.

### Configured framework discovery

Restore collects resource bindings and machine observations during the existing
NuGet per-framework acquisition visits. Successful acquisition publishes native
framework/package facts and required source-control and Common cache/platform
imports. It does not negotiate a separate configured compilation closure or run
nested child Restore, fresh capture or framework-discovery preparation requests.
Outer cross-targeting Restore is acquisition-only.

Fresh Build imports acquired facts and restored package authoring before
`GetTargetFrameworksWithPlatformForSingleTargetFramework` and configured
project-reference selection run. Reference property overrides and removals stay
in ordinary Build negotiation. Package-only authoring cannot introduce
acquisition requirements retroactively; declare those requirements before
acquisition rather than adding another project traversal.

Hardened evaluation requires the explicitly named framework, NuGet,
and enabled source-control/Common imports for every reached inner build. Missing
discovered inputs fail their imports without publishing a partial graph.
Do not make those imports optional to conceal an incomplete capture closure,
or add a metadata-only evaluation mode. Capturing a framework's facts does not
request its compilation.

Hardened SDK evaluation also defaults `EnableFrameworkPathOverride=false`,
including for .NET Framework metadata probes. The legacy framework-installation
lookup is not an alternative to prepared build inputs.

## One task contract

An audited task uses `[MSBuildDeclaredIOTask]` and explicitly supplies both
`DeclaredInputs` and `DeclaredOutputs`: finite, exact filesystem path lists,
separate from its operational parameters. An empty value means an empty list;
an omitted declaration is an error.

Removing the nonempty-footprint invocations leaves the pure construction
language: property/item computations and audited zero-I/O tasks assemble
concrete actions. No file action runs to discover its own parameters or later
work. Apart from writing the graph bundle, construction has no output effects
under this contract. A future sandbox can verify the contract; dynamic
side-effect tracing is not required for graph emission. Engine-managed reads
of projects, imports, and source globs remain graph-input discovery.

The contract asserts deterministic results from explicit parameters, declared
input contents, and fixed implementation/host context. It excludes undeclared
filesystem, network, clock, environment, or other ambient observations,
including observations made by loaded analyzers, generators, or tools.
Annotations are trusted assertions, not a sandbox or an implementation proof.

Treatment is per invocation:

| Declared filesystem footprint | Treatment with known parameters |
| --- | --- |
| Both lists empty without `DeclaredTool` | Audit the implementation, bind, and execute during construction |
| Nonempty outputs, registered as `GenBuild.Tasks.DeclaredExec` | Lower to a direct process action without loading the task |
| Nonempty outputs and `DeclaredTool="hosted"` | Capture unbound parameters for a typed tool; load and bind only at execution |
| Nonempty outputs and `Persistant="true"` | Capture unbound parameters for a task in a reusable unsandboxed host |
| Other nonempty outputs | Use the selected registration's `TaskFactory="HostedTool"` if present, otherwise capture a single-use task action |
| Missing or invalid declarations | Reject graph generation |

`DeclaredTool` is a literal opt-in, not a task setter; `hosted` is its only value.

### Declared processes

[`DeclaredExec`](../../../../../genbuild/tasks/DeclaredExec.cs) runs one
program as a build action with a complete declared footprint. Pure zero-I/O
tasks such as `FormatCsc` (for isolated compilation) and `FormatILLink`
compute the response text for a following `DeclaredExec`. Construction recognizes
the registered type name `GenBuild.Tasks.DeclaredExec` and lowers it natively without
loading or binding the task, so the registration's assembly is not a
dependency. A registration under the short name `DeclaredExec` is rejected,
because the type cannot be identified without loading it. Ordinary MSBuild
runs `GenBuild.Tasks.dll`, a netstandard2.0 implementation of the same
contract that uses only long-standing MSBuild APIs, so the same targets also
build with an unmodified SDK.

| Parameter | Contract |
| --- | --- |
| `Executable` (required) | Absolute path that is also a declared input; `PATH` is not searched |
| `Arguments` | One process argument per item, without a shell. Item-list binding applies: `;` separates items (`%3B` is a literal semicolon), surrounding whitespace is trimmed, empty items are dropped and Unix item specs normalize `\` to `/` |
| `ResponseFileCommands` | When nonempty, UTF-8 text without a BOM passed as a final `@file`. Genbuild names it by content under `<graph>.actions/`; ordinary builds use a temporary file |
| `EnvironmentVariables` | `NAME=value` items added to an otherwise empty environment. Duplicates, executor-owned names (`TMPDIR`, `TMP`, `TEMP`, `SystemRoot`, `MSBUILD_ACTION_*`) and names selected by `MSBuildActionEnvironment` are errors |
| `DeclaredInputs`, `DeclaredOutputs` (required) | The complete footprint; outputs are distinct regular files and at least one is required |
| `DeclaredOutputTrees` | At most one generated-source tree; graph executors only |
| `Sandbox` | Omitted or empty uses the executor's normal policy. `none` (case-insensitive) opts this process out of sandboxing. Other values are errors. Ordinary MSBuild validates the option but has no sandbox |

Other parameters, `<Output>` mappings, host objects and hosted bindings are
errors; the task returns no values. The process starts in the project
directory. Its environment contains the executor's temporary-directory
variables, genbuild's `MSBuildActionEnvironment` selection, and the declared
variables. A nonzero exit code fails the action. Canonical
`file(line,col): error CODE: text` lines become diagnostics. How it differs
from the built-in `Exec`:

| | `Exec` | `DeclaredExec` |
| --- | --- | --- |
| Command | One string run by `cmd` or `sh` | An executable and exact argument vector; no shell |
| Program lookup | Shell `PATH` lookup | Absolute, declared executable |
| Files | Undeclared | Declared; stale outputs are deleted first and every output must exist afterwards |
| Environment | MSBuild's environment plus additions | Executor-owned variables plus declared values only |
| Working directory | `WorkingDirectory` parameter | Project directory |
| Failure | `IgnoreExitCode`, `IgnoreStandardErrorWarningFormat`, custom regular expressions | Nonzero exit code; canonical error and warning lines |
| Values returned | `ExitCode`, `ConsoleOutput` | None |
| Hardened graph | Rejected | Native process action |

Ordinary execution enforces only what it can check without a sandbox: a
rooted, declared executable, existing input files, distinct outputs that are
not inputs, and every output produced. Graph executors also confine access:
by default BuildXL monitors each declared process, and Ninja's Linux `--enforce-reads`
restricts reads. `Sandbox="none"` opts one invocation out, without requesting
a persistent worker or changing the program's arguments. The declared
footprint still defines the action and its cache key, but nothing checks the
process against it, and the process and its descendants may outlive the
action. Ninja omits the read-enforcement launcher. BuildXL runs the
executable through `/bin/sh`, lets the executable's process tree break away from
its sandbox, records the declared footprint as the observed accesses, and
gives it BuildXL's shared temporary directory, because it can outlive the pip.
This is separate from [persistent tasks](#persistent-tasks). The command,
footprint and environment define the action. Neither the
formatter assembly nor the `DeclaredExec` registration is an implicit
dependency, so a formatter change that produces the same command need not
invalidate cached outputs. The executable can be the output of an earlier
action; a formatter that runs during construction must already be available.

Construction does not load, instantiate, or reflect over a legacy file
task. Its existing `UsingTask` registration supplies the assembly artifact and
task name; no additional registration annotation is needed. The standalone
executor checks the implementation's declared-I/O contract and parameter types
before `Execute`. Invalid implementation contracts and type-dependent binding
errors therefore fail execution, not construction. Zero-I/O invocations still
need an available, audited implementation before they can run during construction.

Value tasks and formatters are pure by contract. Genbuild builds its formatter
assembly, including linked task sources, with banned-API diagnostics as errors.
This checks direct API use, not transitive calls or arbitrary task assemblies.
Zero-I/O tasks may still accept values and return properties, items, and
metadata through ordinary `<Output>` mappings. Their results are available
to subsequent construction. Fixed host context includes the configured
project directory and path semantics, not an ambient current directory.

Explicit fail-fast `ContinueOnError` values, such as `false` and `ErrorAndStop`,
are accepted after static expansion. Values that continue after failure,
invalid values, and unavailable control expressions are rejected. An explicitly
empty value is not equivalent to omitting the attribute. Active `OnError`
handlers and task-host overrides remain unsupported. An `OnError` handler may
be skipped only when its condition is provably false across the target's
possible failure states.

Common's `CoreBuild` uses an explicit fail-fast profile in hardened mode:
failure does not run post-build events or update the clean-file ledger with
partial writes. Automatic incremental cleanup and clean-ledger bookkeeping are
also omitted on success; ordinary MSBuild retains its cleanup and failure
handlers. A nonempty `PostBuildEvent` with
`RunPostBuildEvent=Always` or `OnOutputUpdated` fails with MSB3670 rather than
silently losing failure-time behavior. Use `OnBuildSuccess` or no event.
This profile does not implement general failure-path execution.

Cleaning is execution-system functionality, not a file-producing build action.
Hardened Build omits `IncrementalClean`, `_CleanGetCurrentAndPriorFileWrites`
and `_CleanRecordFileWrites`, without reading, replaying or updating the legacy
clean ledger. Product `FileWrites` and semantic producer prerequisites remain
available independently of that bookkeeping.

Generated Ninja graphs expose `ninja -f <graph> clean` for current declared
outputs. Before Ninja removes regular outputs, the action host preflights every
current generated-source tree against its ownership receipt. It rejects unowned
files, invalid receipts and links without changing outputs, then deletes owned
members and removes empty directories bottom-up, including the root. Missing
owned members are harmless; an absent receipt permits only empty scaffolding.
Cleaning uses only invocations referenced by the current graph, not stale
sidecars. Use this target rather than raw `ninja -t clean`, which cannot run the
ownership preflight or recursively remove directory scaffolding. Run cleaning
separately from builds of the same outputs.

Safely pruning outputs absent from a later graph still requires persistent
cross-graph ownership; stale outputs remain untouched. Explicit MSBuild
Clean/Rebuild and arbitrary semantic Delete operations remain unsupported.

File-I/O actions cannot return MSBuild values in the prototype. A generator's
output path, for example, must be established through static items or
properties and passed to both generator and compiler. Construction knows the
path; execution supplies the contents. Only zero-I/O invocations may use
ordinary task `<Output>` mappings. Engine construction intrinsics return
construction-time target values instead, as described below.

### Intrinsic project requests

`MSBuild` is represented as a task in project XML, but the bound engine
intrinsic is special-cased as a graph-construction operation, like `CallTarget`.
It does not require an ordinary task's DeclaredIO annotation and is not emitted
as a file-I/O action. This exception does not apply to custom tasks merely named
`MSBuild`.

With statically known projects and request parameters, the intrinsic constructs
the referenced configured-project subgraphs as part of the same root graph.
Each child's evaluation and target construction must obey the same hardened
restrictions as the parent: engine-managed discovery stays constrained,
construction values must be available, ordinary tasks need audited DeclaredIO,
only zero-I/O task invocations execute, and file-I/O actions cannot use
`<Output>` mappings. Recursing through `MSBuild` does not permit an unrestricted
nested build or a fallback to ordinary task execution. A violation in any child
fails the root construction without publishing a partial graph.

The intrinsic's `<Output TaskParameter="TargetOutputs" ...>` mappings return
the child's construction-time `Returns` values, including supported legacy
`Outputs` returns. These may describe paths whose producer actions have been
recorded but not executed; they cannot depend on file-action results or reads
of not-yet-produced files. Normal parameter binding, metadata propagation and
configured-project identity are preserved.

An empty `Projects` list is a construction-time no-op: `TargetOutputs` is
empty, item outputs append nothing, property outputs become empty, and
`MSBuildLastTaskResult` becomes `true`. Unavailable project lists or request
parameters remain unsupported.

### Construction diagnostics and publication

An explicitly declared zero-I/O `Warning` runs during construction with ordinary
task semantics: it logs a warning and returns success. MSBuild's logging policy
still controls promotion to errors, exclusions and demotion to messages.
Diagnostics from child requests belong to the same root submission.

The emitter validates and formats the complete graph into an in-memory publication
plan. It writes no Ninja file or sidecars until root-submission completion has
both the build result and completed logging, including warning promotion. Only a
successful result publishes the graph. Pending publication follows in-process
result copies, not serialized result caches; construction requires a single
in-process node.

Failed construction leaves any previous graph and manifests unchanged. Successful
publication writes content-addressed sidecars before atomically replacing the
Ninja entry point. Publication I/O failures fail the submission and remove newly
created metadata, without removing pre-existing files or directories.

### Output parent directories

The standalone host validates the complete invocation, then ensures the parent
directories of its declared output files exist before executing the task.
Parent directories are execution scaffolding, not owned directory-tree
artifacts. No directory action, timestamp dependency, or success stamp is
emitted. File/directory collisions fail without deleting existing paths.

Common's participating `MakeDir` call sites retain their ordinary behavior outside
hardened mode. During construction they instead use the audited zero-I/O
`RemoveDuplicates` task to accumulate `_MSBuildRequiredOutputDirectory` items.
The emitter captures these requirements as tasks return, including from
`CallTarget` scopes, and checks the complete action closure before publication:
each directory must be an ancestor of a declared file output. Repeated and
nested requirements are allowed; preexisting directories do not bypass the
check. Uncovered requests, including arbitrary `CreateDirectory` entries, fail
rather than disappearing or being created during construction.

This is a structural-directory profile, not support for general `MakeDir`
actions, `DirectoriesCreated` mappings, empty-directory products, or tree
artifacts. Directory-creation errors in hardened execution are fail-fast;
ordinary `PrepareForBuild` retains `ContinueOnError=true`.

### Repository-bounded directory imports

Standard directory imports are engine-managed source discovery, not external
facts to snapshot during Restore. During project evaluation, the engine supports
`GetDirectoryNameOfFileAbove` and `GetPathOfFileAbove` for exactly
`Directory.Build.props`, `Directory.Build.targets`, and `Directory.Packages.props`.
The existing Common and NuGet authoring therefore retains its nearest-file
selection, import order, enable switches, and explicit path overrides.

Supply `MSBuildGraphRepositoryRoot` as an absolute global property to both
preparation and hardened Build. The evaluator captures this global input before
project authoring; an environment value, an authored property, or an authored
replacement through `TreatAsLocalProperty` cannot supply or change the boundary.
It is not inferred from the current directory, Git, or an imported props file.
The search start must also be absolute and inside the root. Search includes the
root itself and returns an empty result if no file exists through that directory,
without probing any parent above it. Lexical paths and resolved symlinks must stay
inside the boundary. This constrains automatic discovery, not every explicit
import path.

The same opt-in boundary applies during ordinary preparation so it evaluates the
same directory authoring. Ordinary evaluation without the global input is
unchanged. Other ancestor-search filenames retain ordinary behavior outside
graph construction but remain prohibited in hardened Build. Target construction
does not receive this evaluation-only capability; general filesystem property
functions are not newly allowed.

Imports remain live source inputs to fresh evaluation, not captured evaluated
properties or task outputs. This feature does not implement persistent tracking
of negative lookup probes or automatic graph regeneration. Callers reusing an
evaluation context must discard its filesystem cache after source changes.

### Prepared SDK imports

SDK package selection and location discovery belong to ordinary preparation.
With `MSBuildRestoreGraphInputs=true` and an absolute global
`MSBuildGraphSdkBindingsDirectory`, evaluation saves successful resolver results
as versioned XML binding facts. The standalone driver supplies this directory
automatically; programmatic callers must supply it to both preparation and the
fresh graph evaluation. The directory is inherited by project requests.

Bindings are keyed by project, solution, expanded SDK name/version/minimum
version, interactive mode, and Visual Studio context. They preserve the original
result reference, resolved version, ordered absolute SDK paths, resolver-supplied
properties, items and metadata, environment values, and warnings. Literal values
are XML-encoded without evaluating or expanding MSBuild expressions. Atomic
replacement avoids publishing a partially written binding.

Hardened evaluation reads the matching binding before loading SDK imports,
without invoking registered SDK resolver plugins. The existing import machinery
still evaluates the SDK's actual props and targets and applies resolver-provided
values in their normal order. It does not flatten evaluated SDK authoring into
Restore snapshots. A missing binding permits only the default resolver's direct
lookup in the configured toolset's `Sdks` directory; the standalone app supplies
that root explicitly. A package merely existing in a NuGet cache is not enough.
Missing package bindings, malformed data, unsupported formats, mismatched
contexts, and nonabsolute paths fail without plugin discovery or graph publication.

Changing a package-SDK request requires a new matching Restore. Changes to
`global.json`, NuGet configuration, or resolver implementations also require
preparation again; this feature does not implement general content-based
invalidation of those external discovery inputs. Use a separate binding directory
for independent preparation profiles. Ordinary evaluation without the opt-in
capture inputs is unchanged.

### Captured construction platform

Machine information is predefined construction context, like predefined
variables, rather than a requirement to thread machine properties through
project authoring. The command-line launcher captures its host OS, process
architecture and runtime identifier once as the global properties
`MSBuildGraphHostOS`, `MSBuildGraphHostArchitecture` and
`MSBuildGraphHostRuntimeIdentifier`. Defaults come from the launcher automatically;
explicit overrides such as `-p:MSBuildGraphHostOS=linux`,
`-p:MSBuildGraphHostArchitecture=arm64` or
`-p:MSBuildGraphHostRuntimeIdentifier=linux-musl-arm64` select a different fixed context.
OS values are `windows`, `linux`, `osx`, and `freebsd`; architecture values must
name a member of `System.Runtime.InteropServices.Architecture`, such as `x64`
or `arm64`. Names are case-insensitive; numeric and compound values are rejected.
The RID is a nonempty, case-preserving token containing ASCII letters, digits,
periods, hyphens or underscores; custom RID names do not require a registry.
Programmatic callers supply all three global inputs before evaluating a
graph-emission project. Environment and project properties do not replace them.
`TreatAsLocalProperty`, target assignments, and task output mappings cannot
make them mutable, and child projects cannot change the context.

During hardened evaluation and target construction, `[MSBuild]::IsOSPlatform`
compares its argument with the captured OS.
`[System.Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture`
returns the captured `Architecture` enum, preserving ordinary enum formatting
and chains such as `.ToString().ToLowerInvariant()`.
`[System.Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier`
returns the captured RID string, including ordinary string chains. None reads live
machine state during construction. Other `RuntimeInformation` members are not newly
allowed; ordinary builds retain their existing runtime queries.
The emitter records `msbuild_construction_host_os`,
`msbuild_construction_host_architecture` and
`msbuild_construction_host_runtime_identifier` values in the Ninja file, so changing
any of them changes graph identity even when no action parameter depends on it.
Future construction-cache keys must include this context; no such cache is
implemented yet.

This describes the construction process, not the underlying OS architecture,
action execution platform, or artifact's target platform. Target architecture
remains an independent project input. An override does not virtualize
filesystem/path semantics, change executors, or supply a different toolchain.
Remote execution and cross-platform toolchain selection remain separate
configuration work.

### Restore-time platform SDK discovery

Platform SDK machine searches belong to Restore, not graph construction:

```sh
msbuild Demo.csproj -target:Restore -p:MSBuildRestoreGraphInputs=true
```

That ordinary Restore invocation records SDK location/registry lookups,
display-name discovery, and metadata-path existence checks in a generated
import. It records empty results too: no installed SDK is a discovery result,
not permission to search again during graph construction.

The import contains discovery facts, not final build properties. In the fresh
hardened evaluation, the existing defaulting, path selection, moniker
construction, and explicit overrides execute normally using those facts.
For example, changing a display-name or WinMD override does not require
Restore when it does not affect discovery.

The default import path is
`$(BaseIntermediateOutputPath)/hardened/$(Configuration)/$(Platform)/$(TargetFramework)/$(MSBuildProjectFile).platform-sdk.props`
(`obj` is used when the base path is empty). `MSBuildPlatformSDKRestoreFile`
can select a different file. The Restore hook runs for each framework's
restore-graph traversal, as well as direct `Restore` targets.

Hardened evaluation requires this import; a missing file fails rather than
falling back to machine discovery. Before constructing actions, an initial
target checks the discovery inputs, including platform identifier/version,
SDK path/metadata overrides, tools/runtime context, and captured host OS.
A mismatch reports MSB3668 and requires Restore again. Repeating Restore with
unchanged discovery preserves the file's timestamp.

In this prototype, the queries run during ordinary Restore's evaluation and
the Restore target hook persists their results. Ordinary non-hardened builds
retain their existing discovery behavior.

The same flag also snapshots the presence of the unmanaged-registration cache into
`$(BaseIntermediateOutputPath)/hardened/$(Configuration)/$(Platform)/$(TargetFramework)/$(MSBuildProjectFile).UnmanagedRegistration.cache.props`.
Absent caches still produce valid imports. The hook participates in each
framework's Restore traversal, and unchanged snapshots are not rewritten.
The per-configuration/framework paths prevent concurrent captures from
overwriting one another.
The prior clean-file ledger is not a Restore discovery input: it is neither
captured nor replayed, and obsolete `$(CleanFile).hardened.props` files are ignored.

With the coordinated SDK, SourceLink, and Roslyn overlays, the same Restore
flag also prepares framework-reference and repository snapshots and initializes
the analyzer semaphore used as a stable compilation input. The selected target
framework can have zero, one or multiple `FrameworkReference` items; ordinary SDK
authoring decomposes their targeting packs into item/property facts. Package-backed
frameworks such as `netstandard2.0` retain normal package-authored explicit reference
items and need no synthetic framework reference or special preparation path.
Package/project references and explicit assembly paths are supported, but runtime
identifiers are not. The
[SDK preparation targets](../../../../sdk/src/Tasks/Microsoft.NET.Build.Tasks/sdk/Sdk.targets)
leaves project-declared references in authoring; hardened resolution rejects
assembly names even with `HintPath`. Legacy manifest-only mode still rejects
`Reference` items. Retained `TargetFrameworks` is supported when an inner
`TargetFramework` is selected; outer preparation is not.

Roslyn excludes the analyzer semaphore from `CustomAdditionalCompileInputs` when
analyzers are skipped. In that configuration, an overwrite-only file action
publishes an empty marker and declares the intermediate assembly as its input,
preserving the post-compilation dependency without an input/output overlap.
Graph construction never initializes or advances the marker. Ordinary builds
retain `Touch`; its explicit clock read and preservation of prior marker bytes
are not asserted as a deterministic action contract.

Legacy opt-in framework snapshots live in
`$(MSBuildProjectExtensionsPath)frameworkreferences/$(MSBuildProjectFile).g.props`;
repository snapshots live in
`$(MSBuildProjectExtensionsPath)sourcelink/$(MSBuildProjectFile).g.targets`.
For configured legacy framework capture and repository replay, those defaults insert
`$(Configuration)/$(Platform)/$(TargetFramework)/` beneath the snapshot directory;
explicit legacy manifest switches retain the unqualified defaults. Direct acquisition
instead publishes an unconfigured
`$(MSBuildProjectExtensionsPath)frameworkpackinputs/$(MSBuildProjectFile).g.props`
locator for shared pack facts. Those facts import an acquisition-time native catalog
of installed platform SDK display-name overrides. Framework metadata queries select
the current platform's name without I/O, or derive the ordinary identifier/version
fallback; they do not require a matching configured acquisition visit.
NuGet models use an unconfigured per-project manifest as well; compiler marker
imports still use the configuration-qualified layout. Other input-affecting
global properties require distinct intermediate paths.
Dedicated directories prevent automatic Common project-extension imports from
replaying stale snapshots during Restore. Capture ignores existing snapshots
and refreshes them from current inputs, preserving timestamps when unchanged.
Hardened evaluation requires the snapshots and never regenerates them.
SourceLink capture still respects `EnableSourceControlManagerQueries=false`.
Arcade requests provider translation through `SourceControlManagerTranslateUrls`,
which skips it when the manifest already contains translated URLs. Its separate
Azure DevOps-to-GitHub mirror remapping still runs over the prepared metadata.
During construction, `RewriteRepositoryUrls` applies the existing authored regex
and replacement to the repository URL and cloned source-root metadata without
filesystem access. Ordinary builds retain the original regex expressions.
This changes neither SourceLink enablement policy nor the snapshot format.
The analyzer marker is prepared during Restore, not written as an in-place
action during graph construction.

Hardened compiler evaluation consumes the packaged `CompilerInputs.props` tool
catalog directly rather than enumerating or snapshotting the compiler directory.
Compiler preparation no longer invokes
`ResolvePackageAssets`, `ResolveTargetingPackAssets`, or `ResolveLockFileAnalyzers`.
The existing pure NuGet selection publishes dependency candidates from the
package file lists in its already-reconstructed assets model. Immediately before
declared compilation, `ResolveCompilerDependencies` selects candidates below the
directories of the final analyzers, including analyzers added by package targets.
The same selection handles the packaged SDK analyzer catalog without filesystem
discovery. Loose and generated analyzer companions require explicit
`AnalyzerDependency` authoring; project-dependent inputs stay in authoring rather
than being duplicated into compiler snapshots. Framework-pack member catalogs
also come from acquisition; empty C#/VB manifest obligations and the separate
configured preparation traversal are removed.

Roslyn and SDK analyzer-package generators publish deterministic inventories of
their emitted global configs in package authoring. Hardened targets select from
these items using the existing version, mode, category and warnings-as-errors
policy, without probing config-file presence or snapshotting the final selection.
Empty and unsupported selections remain empty. Ordinary builds retain discovery
for custom config directories; those overrides fail hardened construction
unless their authoring provides explicit inputs.

Without the flag, ordinary Restore writes none of these additional imports.
The earlier `MSBuildRestorePlatformSDK=true` flag remains supported for
SDK-only capture; prefer `MSBuildRestoreGraphInputs=true` to prepare all known
graph inputs. Explicit legacy framework-reference and SourceLink manifest
switches remain supported; they are not required for umbrella-flag capture.
Configured preparation restores each selected project without forcing its global
framework onto dependencies, then captures with a fresh evaluation and follows
normal project-reference framework/configuration/property negotiation.
It explicitly rejects standard product/tool build targets during preparation;
generated-tool dependencies must remain connected to their graph producers.
Framework preparation captures targeting-pack reference and analyzer candidates
owned by the selected `FrameworkReferenceName`, excluding unrelated project/package
items, before project-dependent filtering. Runtime filters those candidates immediately
before final assembly-reference resolution, when project output metadata is
available; it must not pull `ResolveProjectReferences` into pack discovery.
Snapshot replay must participate in that filtering, not bypass it.

### Framework inventories and final reference selection

A framework snapshot records the selected targeting packs' candidate inventories,
not the final compiler reference set. Restore may acquire packs and capture their
membership, paths, and metadata. It must not freeze the winning references across
framework, package, project-output, and explicit-file candidates.
An empty pack inventory is valid. References introduced by package build targets
remain ordinary authoring, not pack inventory. Replay checks the current
framework-reference identity set against the prepared set and requires fresh Restore
if they differ.

Graph construction combines those candidates and applies reference-selection
policy using prepared facts and project authoring. For example, when a newer
`System.Collections.Immutable` package supplies the selected compatible compile
asset, the compiler receives the other net11 framework references plus that
package asset, not both versions of `System.Collections.Immutable.dll`.
Keeping an explicit file reference out of the framework inventory does not exempt
it from final selection. Generated candidates retain their producer dependencies.

The existing SDK splits these responsibilities:
[`ProcessFrameworkReferences` and `ResolveTargetingPackAssets`](../../../../sdk/src/Tasks/Microsoft.NET.Build.Tasks/targets/Microsoft.NET.Sdk.FrameworkReferenceResolution.targets)
select packs and obtain their inventories and conflict-policy information;
`ResolvePackageFileConflicts` performs framework/package arbitration. Migrate
that arbitration separately from its filesystem discovery, rather than running
it during Restore and snapshotting its winners.

The prototype now implements bounded framework/package selection through
[`ResolvePreparedConflicts`](../../../../sdk/src/Tasks/Microsoft.NET.Build.Tasks/ResolvePreparedConflicts.cs).
Restore captures package asset assembly/file versions and the targeting pack's
platform manifests, override rules and preferred-package ordering. Graph construction
invokes the shared SDK conflict policy after runtime filtering and explicit path
normalization, updating compile/analyzer/copy-local items and dependency conflict
records. It does not reopen manifests or binaries, probe existence, or use `HintPath`
as a second identity. Runtime-provided references can remain compile inputs without
being copied, and a losing direct reference's symbols are not published.

Noncolliding producer outputs require no version facts. Collisions can use declared
version metadata or prepared external facts; missing/invalid facts and unresolved
distinct-artifact ties fail with NETSDK1255 rather than falling back to discovery.
SDK project-output queries propagate the producer's generated assembly/file
versions, normalized to four numeric parts through zero-I/O tasks. An attribute
disabled by `GenerateAssemblyInfo`, `GenerateAssemblyVersionAttribute` or
`GenerateAssemblyFileVersionAttribute` supplies no inferred fact; custom
assembly-info producers remain responsible for truthful output metadata.
The ordinary SDK conflict target remains unchanged for non-hardened builds.
Package/package compile, analyzer and runtime duplicates still fail in the bounded
package-selection profile; this is not a general replacement for RAR.

### Explicit reference-resolution sources

Hardened SDK builds do not discover assemblies through installation-wide
`AssemblyFolders.config`, registry entries, legacy assembly folders, or the
GAC. They also disable automatic `ReferencePath`, output-directory, and
raw-filename searches. `Microsoft.Common.props` selects this profile before
the SDK initializes its search paths, and Common targets skip the
`GetToolsDirectory32` call and assembly-folder configuration existence probe.
Visual Studio directory-layout discovery is disabled in this profile.
Ordinary builds retain their previous behavior.

The Common reference-resolution target validates the effective
`AssemblySearchPaths` before its resolution dependencies. Permitted entries
are `{CandidateAssemblyFiles}`, `{HintPathFromItem}`,
`{TargetFrameworkDirectory}`, `{RawFileName}`, and explicitly configured fully qualified
directories. Unsupported tokens or relative search directories fail with
MSB3669 rather than being silently removed from an explicit override.
This guard does not enable searches: hardened `ResolveAssemblyReferences`
selects zero-I/O `ResolveReferencePaths`, not stock RAR. `{RawFileName}` permits
explicit path binding, not an existence-based fallback. Every reference identity
must already be a file path, relative to the captured project directory or
absolute. Simple/display assembly names, search tokens, wildcards and URIs fail;
`HintPath` does not make a non-path identity acceptable.

Reference inputs must supply the complete closure from workspace artifacts,
pinned/restored reference packs and packages, including explicit generated
project outputs. Capturing an installation path alone does not pin its contents.
Resolution normalizes paths and preserves supplied metadata without opening
assemblies, checking existence, discovering dependencies or unifying versions.
Generated references must remain execution-time artifacts, not Restore snapshots.
Explicit `ReferenceAssembly` metadata supplies the compile contract; implementation
identities and optional `DebugSymbolsFile` metadata supply copy-local artifacts.
Framework/copy-local/private metadata controls publication without inspecting
assemblies. Related-file and satellite discovery remain outside this profile.

### Resource names and signing keys

Hardened C# resource naming uses the audited zero-I/O `FormatResourceNames`
task. It shares the ordinary name formatter over resource paths, `TargetPath`,
root namespace and supplied culture metadata, using the fixed culture-name set.
It preserves resource metadata and explicit logical names. The dependent-upon
convention and `DependentUpon` metadata fail with MSB3672 rather than probing
adjacent files or parsing source. Explicit `ManifestResourceName` metadata
bypasses naming as in ordinary builds. Resource contents remain execution inputs;
neither resource files nor generated source must exist to construct their names.

Hardened `ResolveKeySource` forwards the explicit non-PFX
`AssemblyOriginatorKeyFile` to `KeyOriginatorFile` without opening it. The
compiler declares that file as an input; its bytes can come from a producer.
Manifest signing, certificate-file/store lookup and key containers fail with
MSB3673. The compiler's existing public/delay-signing restriction still applies.
Ordinary resource and signing tasks retain their existing behavior. Neither
metadata transformation requires a new Restore snapshot.

### Resource compilation

Hardened `CoreResGen` assigns `OutputResource` metadata and `FileWrites` from
the existing intermediate path and manifest resource name. It schedules one
declared-I/O `CompileResources` action per resource without consuming task
outputs during construction. Generated `.resx` files need not exist yet.

The action shares the ordinary RESX parser and uses `ResourceWriter` to
compile inline strings into explicit `.resources` outputs. Both the hosted
tool and the MSBuild adapter validate the exact input/output declarations
and reject linked files, typed payloads and serialized objects before reading
any referenced file or creating the output. Malformed resource XML is
diagnosed at execution.

This profile excludes strongly typed source generation, preserialized-resource
mode, external resgen tools/environment overrides and non-current task hosts;
these options fail construction with MSB3674. Ordinary builds retain their
existing task and host-selection behavior. Hardened compilation has no
`GenerateResource.cache`: Ninja owns incrementality, and resource contents
remain execution inputs rather than new Restore snapshots.

### Arcade resource-source generation

Arcade's `GenerateResxSource` is a declared-I/O execution task: it reads only
`ResourceFile` and writes only `OutputPath`. Existing target authoring computes
`SourceOutputPath`, `GeneratedResxSource`, `Compile` and `FileWrites` without
reading resource contents or consuming task outputs. The invocation declares
those exact paths, so both the RESX and generated accessor source can be future
producer outputs. No additional preparation snapshot is needed.

The generator implementation and options are unchanged. Hardened registration
uses the current action host; ordinary builds retain the existing specialized
host registration. Source-language validation supplies empty I/O declarations
and runs during construction. This is independent of `GenerateResource`'s
unsupported strongly typed source-generation mode.

## Graph construction

Reuse MSBuild's target ordering, expression expansion, batching, and
property/item scope semantics for the supported subset.

The current path reuses the existing hardened construction walk and its
task-builder callback. File actions are captured before task loading and typed
parameter binding; zero-I/O invocations use ordinary binding, execute, and
gather outputs normally. Successful construction returns before ordinary
`BuildTargets`, so target timestamp skipping cannot erase actions or execute
construction tasks a second time. No additional target interpreter is added.

- Record graph inputs: projects/imports, global properties, declared
  environment values, pinned SDK resolution, and glob results. Imports resolve
  to exact paths; built-in globs are deterministic and workspace-bounded.
  Engine-managed reads are recorded; ambient or user-programmed I/O is not
  permitted during construction.
- Conditions, target/project routing, batch membership, all emitted parameter
  values, and item metadata must resolve during construction. Property
  functions are restricted to the hardened allowlist. The condition `Exists`
  can return false for an operand that expands to an empty file list; nonempty
  operands still require a prohibited filesystem probe. Array indexing uses
  the existing read-only `Array.GetValue` binding, including computed indices
  and chained expressions; bounds/conversion errors still fail construction.
  Other array methods and arbitrary object indexers are not admitted by this
  allowance. File-I/O tasks must never run to make an unavailable construction
  value known.
- Expand supported `MSBuild` and `CallTarget` intrinsics into construction
  state and dependency edges, not host commands that invoke MSBuild.
  Configured projects retain their global-property and inner-build identity.
  [Intrinsic project requests](#intrinsic-project-requests) construct child
  subgraphs under the same restrictions and return construction-time values,
  not execution results.
- Preserve required file and control dependencies, initially conservatively.
  Associate generated inputs with their producers, reject conflicting output
  ownership and cycles, and do not mistake stale generated files for sources.

Target `Inputs` and `Outputs` retain their batching roles, and `Returns`
retains its static value role, including legacy `Outputs` returns. Target
timestamp skipping must not omit actions from the graph. Unsupported
constructs fail with source locations and useful origin chains before graph
publication; there is no partial fallback to ordinary execution.

Targets whose empty input selection means no work must express that intent with
an explicit condition. They cannot rely on legacy empty-input/output target
skipping. For example, Arcade's resource-source batch target requires a nonempty
`EmbeddedResourceSGResx` list; otherwise no generator invocation is constructed.

## Persistent graph

The graph bundle consists of the executor entry point (`build.ninja`, or a
[BuildXL configuration and spec](#buildxl-graph)), tool response files and versioned
legacy invocation manifests. No separate whole-graph JSON format is required.

Each manifest contains:

- invocation identity, including configured project, target, and batch;
- registered task name, assembly artifact, and pinned code/tool dependencies;
- expanded scalar and item-vector parameter values, preserving order and metadata;
- working directory, explicit environment, and runtime/host context;
- canonical declared paths and original diagnostic locations.

Each action is one Ninja build edge, including all outputs of a multi-output
invocation. Declared input files, manifests, and host/tool dependencies are
normal explicit or implicit inputs. Required ordering without content
invalidation uses order-only edges, never as a substitute for consumed files.
Default roots represent the requested target closure.

Legacy task assemblies are ordinary file inputs, including when an earlier action
produces them. Construction does not enumerate a generated assembly's future
directory. Its producer and consumers must declare any other generated tool
artifacts they need. Registration selection follows authored override and
registration order, without probing assemblies for alternative task types;
use unambiguous registrations rather than assembly-content fallback.

Direct commands run in the declaring project directory with `env -i` and
explicit variables. The final argument names a content-addressed CLI response
file (`.rsp`) or hosted invocation (`.json`). Plain Ninja provides no staging
or rollback for these external processes.
With Linux read enforcement, the launcher prepares fresh output files for
read/write opens and restores previous files on failure.
Host commands receive manifest paths, not MSBuild expressions or serialized
engine objects. Ninja escaping and platform command quoting are separate
concerns. Rewrite manifests only when their contents change, use consistent
path spellings, and publish the complete bundle only after successful
construction. Generation metadata is separate from task outputs.

Ninja initially provides file/timestamp and command-change incrementality,
not content-addressed caching. Timestamp-preserving content changes are not
reliably detected. `restat` is optional and does not change this limitation.
See the [Ninja manual](https://ninja-build.org/manual.html).

Graph-input changes, including source-set changes, require explicitly rerunning
MSBuild. The prototype does not install a Ninja regeneration rule that calls
MSBuild. Ninja executes from the recorded graph working directory; hosts apply
their invocation-specific execution directories.

### BuildXL graph

A `.dsc` destination publishes the same response files and invocation manifests
with a BuildXL configuration at the destination and a DScript spec at
`<destination>.actions/graph.dsc`. Each action is one `Transformer.execute` pip
with the same declared inputs, outputs and host/tool files as its Ninja edge.
Actions are published in producer order, so a consumer references its producer's
`getOutputFile` result rather than a source-file literal. A utility pip after
direct compilation, or the persistent `Csc` pip itself, indexes the generated-source
archive for dyndep. A separate pip materializes the archive into an exclusive
opaque directory and publishes its receipt.

The configuration declares one writable, non-scrubbable mount for each minimal
output directory. The managed host's .NET installation (the resolved directory
of `MSBuildActionDotNetHost`) is a sealed source directory, so runtime files are
tracked by content without enumerating them during construction. Pips depend on
the host operating-system directories and receive BuildXL's private temporary
directory. A `Sandbox="none"` process or `Persistant="true"` task instead
runs its executable through
`/bin/sh` with `childProcessesToBreakawayFromSandbox` and
`trustStaticallyDeclaredAccesses`, so BuildXL records its declared footprint as
the observed accesses and keeps it cacheable. BuildXL allows that only without
sealed-directory dependencies, so the pip omits the runtime directory. Because
the process can outlive the pip, it gets BuildXL's shared temporary directory.
BuildXL reserves `Out` beside the configuration for objects, cache
and logs; task outputs may not overlap it.

BuildXL monitors every other pip's file accesses and fails the build on undeclared
reads or writes outside those system directories, rather than relying on
timestamps. Its incrementality and cache are content-addressed: deleted outputs
are restored from cache, and reverting an input reuses the earlier result.
Because BuildXL already observes reads and blocks undeclared writes, the
Landlock launcher is not nested inside it; combining
`MSBuildActionSandboxLauncher` with a `.dsc` destination is a construction
error. BuildXL removes declared outputs before running a pip and discards a
failed pip's outputs, so its single-use host commands pass `--direct-publication`.
BuildXL has no generated clean target; remove outputs directly.

## Standalone task hosts

`DeclaredTool="hosted"` uses `UsingTask` to name a fully qualified
`GenBuild.ITool` type and its assembly, which can be a future output. The
engine emits `dotnet GenBuild.ToolHost.dll @<digest>.json` as a direct action
with the project working directory and selected environment. The manifest
contains `version`, `taskAssembly`, `taskType`, `workingDirectory` and the same
unbound `parameters` as the version 2 format below. No MSBuild assemblies are needed by
the host. Genbuild supplies `MSBuildActionToolHost` as an absolute global
property. The graph tracks the runtime host, tool host and its `.deps.json`
and `.runtimeconfig.json`, and the implementation DLL. Additional dependencies
must be declared; managed sibling DLLs are resolved only from declared inputs.

The host consumes the footprint declarations and optionally binds them to
matching properties for tool-specific validation. It binds parameters to
public writable properties, checks C# `required` properties and calls
`int Execute()`. Scalar conversions use invariant culture; `GenBuild.ToolItem`
and arrays use the item representation. An empty optional boolean or single
item retains its default. An empty optional nullable string or array is also
unset, as MSBuild leaves empty task parameters unset; other empty strings and
arrays are bound.
Binding errors, nonzero exits and
missing output files fail the action. As with other direct tools, there is
no legacy task staging or MSBuild `<Output>` mapping.

Alternatively, `TaskFactory="HostedTool"` on `UsingTask` selects the same
binding for all file actions using that registration. It names a graph-only
mode, not a factory to instantiate. Use `AssemblyFile` without inline code,
parameter declarations or runtime/architecture overrides. The usual task
registration precedence applies. Genbuild ships `GenBuild.tasks` ahead of
`Microsoft.Common.tasks` to register `CopyFiles`, `WriteText`, `WriteLinesToFile`,
`WriteCodeFragment` and `CompileResources` from `GenBuild.FileTools.dll` when
emitting a graph with the tool host, along with `XslTransformation`'s declared
mode. Only `WriteCodeFragment` needs the sibling `System.CodeDom.dll` in
`DeclaredInputs`. The same registration file selects `WriteDepsFile`,
`WriteRuntimeConfig` and `GenerateSatelliteAssemblySource` from
`GenBuild.SdkTools.dll`. The SDK targets declare the model libraries listed in
`GenBuild.SdkTools.props` for the assets readers and `System.CodeDom.dll` for
the satellite source, so other tools do not depend on NuGet or the SDK writer.
Project registrations still win; ordinary builds retain the MSBuild implementations.

Tasks owned by other repositories become hosted tools the same way, without
changing their packages' ordinary behavior. The owner's source keeps its `ITask`
part under `#if !GENBUILD` and moves the work into an MSBuild-free core,
parameterized by the path mappings `TaskEnvironment` supplies. A toolset
assembly compiles that core with `GENBUILD` and a `GenBuild.ITool` part that
declares the same parameters. The owner registration is conditioned off when
both `MSBuildEmitActionGraph` and `MSBuildActionToolHost` are set, so the
toolset's registration is selected, including for short task names. The toolset
hosts Arcade's `GenerateResxSource`, `RegexReplaceFile`, `ReplaceTextFile`,
`GenerateFileFromTemplate`, GenFacades and XLIFF tasks (`GenBuild.ArcadeTools.dll`),
ILLink's descriptor tasks (`GenBuild.RuntimeTools.dll`) and ApiCompat's
`ValidateAssembliesTask` (`GenBuild.ApiCompatTools.dll`, which ships its
ApiCompatibility libraries beside it). In graph builds, these implementations
replace the version of the task a repository pins, so the toolset and the
pinned packages must come from matching sources.

A call site declares each managed runfile its tool loads: `System.CodeDom.dll`,
ApiCompat's libraries or the SDK model closure. The host resolves a dependency
from a declared sibling of the tool, otherwise from the unique declared input
with that file name, as for the Roslyn assemblies named by ApiCompat's
`RoslynAssembliesPath`. Since an action is its outputs' only writer, a tool
writes them directly; temporary-file replacement would write undeclared siblings.

`MSBuild.ActionTaskHost` accepts `--invocation <file.json>` for single-use
managed tasks and `--worker <pipe> <task assembly>` for persistent tasks.
The `--write-dyndep` and `--materialize-tree` commands read only the tree
footprint from the manifest, without loading or executing the compiler task.
Version 2 task invocations preserve both expanded interpretations of
each authored parameter without inspecting the task's property types:

```json
{
  "version": 2,
  "taskAssembly": "/tools/Microsoft.Build.Tasks.Core.dll",
  "taskType": "Microsoft.Build.Tasks.WriteLinesToFile",
  "workingDirectory": "/workspace",
  "environment": {},
  "parameters": {
    "File": {
      "scalar": "obj/generated.txt",
      "items": [{"itemSpec": "obj/generated.txt", "metadata": {}}]
    },
    "Lines": {
      "scalar": "first line;second line",
      "items": [
        {"itemSpec": "first line", "metadata": {}},
        {"itemSpec": "second line", "metadata": {}}
      ]
    },
    "Overwrite": {
      "scalar": "true",
      "items": [{"itemSpec": "true", "metadata": {}}]
    },
    "DeclaredInputs": {"scalar": "", "items": []},
    "DeclaredOutputs": {
      "scalar": "obj/generated.txt",
      "items": [{"itemSpec": "obj/generated.txt", "metadata": {}}]
    }
  }
}
```

Assembly and working-directory paths are absolute; task paths are relative
to that directory. `scalar` is expanded and unescaped text; `items` preserves
item boundaries and custom metadata. Item text and metadata are literal, not
MSBuild-escaped or expression-expanded at execution. If an expression is valid
only as a scalar, `items` is null; this fails only when the actual parameter
needs an item/vector representation. The executor selects the representation
using the real property type and performs invariant MSBuild conversions.
An `ITaskItem` scalar needs exactly one item; arrays preserve all items.
Omitted parameters and explicitly empty optional values retain constructor
defaults, as in ordinary binding. Required empty arrays bind as empty arrays;
the two footprint declarations always bind, even when empty.

The executor also accepts version 1 pre-bound JSON values for direct callers.
That format uses scalar strings/numbers/booleans and explicit arrays; items
are literal strings or `{"itemSpec":"file.cs","metadata":{"Tag":"value"}}`.
Explicit empty values remain empty in version 1. Null parameter values are
rejected in both formats.

The environment replaces inherited task environment variables and defaults to
empty; culture is invariant. Optional `projectFile`, `lineNumber`, and
`columnNumber` supply diagnostic locations. Unknown fields, unsupported
versions/types, duplicate parameter names ignoring case, and missing required
parameters fail explicitly. This file format is experimental, not a public
serialization API.

During emission, `MSBuildActionEnvironment` optionally selects a semicolon-
separated list of environment variable names whose current values are captured.
Without it, action environments are empty; the engine's entire ambient
environment is not implicitly persisted.

By default the host starts in a fresh process for each action. It loads a
pinned managed task, binds supported parameter types, reconstructs items and
metadata, applies explicit execution context and stages file access.

The host may use `Microsoft.Build.Framework` and task utilities, but not the
`Microsoft.Build` engine. A small `IBuildEngine` compatibility implementation
provides supported diagnostics and services; nested builds and unsupported
services fail explicitly. The engine-dependent `TaskExecutionHost` is not
reused wholesale, although small binding helpers may be extracted.

False results, exceptions, logged errors, or missing required output files
produce nonzero exit codes and useful diagnostics. Checking required outputs
is not an audit for undeclared I/O. Ninja blocks dependents after failure;
already-running independent commands may finish.

### Persistent tasks

`Persistant` is an invocation attribute, not a task parameter. Construction
expands it as `true` or `false`, removes it before serialization and rejects it
on zero-I/O tasks, `DeclaredExec` and hosted tools. `false` retains single-use
execution. `true` requires a declared-I/O `ITask` implementing
`IMultiThreadableTask` and marked `MSBuildMultiThreadableTask`. The worker
checks these contracts before construction of the task. It runs outside the
sandbox on logical paths, so `MSBuildActionSandboxLauncher` and persistent
tasks cannot be combined. The executor still tracks each invocation's inputs,
outputs, manifest and tools independently.

Genbuild passes `MSBuildActionTaskClient` as a global absolute path to a
Native AOT executable. Standalone MSBuild without this property runs the
same client code through `MSBuild.ActionTaskHost.dll`. On execution, the
client uses a current-user-only pipe scoped to the toolset and a digest of
the paths and contents of the runtime host, managed host, task assembly and
tracked adjacent dependencies. This works even when the graph outlives the
generator or a tool changes in place. A mutex serializes cold starts.

One connection carries one manifest path, diagnostics and completion. A client
may reconnect before submission, never afterwards. The worker can run requests
concurrently against the loaded assembly. Each gets a new task instance,
`TaskEnvironment`, scratch directory and logging context. Client disconnect
cancels that request, calling `ICancelableTask.Cancel` when available.
The worker moves old outputs aside before execution and restores them if the
task fails or omits a required file. It exits after two idle minutes or drains
active requests on the client's `--shutdown`.

The first consumer is shared C# compilation. `FormatCsc` prepares the
deterministic arguments and footprint without I/O; the worker runs `Csc`,
which speaks Roslyn's normal protocol to a separate `VBCSCompiler` server.
`UseSharedCompilation=false` or `--enforce-reads` selects a direct compiler
process instead. VB always uses the direct path.

## Sandbox enforcement (deferred)

Sandboxing is deliberately deferred, not a prerequisite for the current compiler
or analyzer/generator profile. The prototype trusts audited task contracts and
plugins' nominal compiler-input-only contract. Declaration validation, separate
processes and required-output checks do not enforce actual access or make
untrusted tasks safe to run. Deferring enforcement does not relax the contract:
DeclaredIO still promises deterministic, machine-independent results, not merely
a list of filenames.

A future general enforcement layer must:

- Limit task reads to declared inputs and explicit implementation/tool/host
  context; keep inputs read-only. Undeclared filesystem observations, including
  existence probes and directory enumeration, are not implicit discovery rights.
  Writes are limited to declared outputs and private ephemeral scratch, with no
  undeclared persistent artifacts. Path aliases and symlinks must not bypass the
  boundary.
- Apply the same boundary to child tools and loaded analyzers/generators, without
  per-plugin exemptions or admission allowlists. Zero-I/O construction tasks
  must remain zero-I/O; engine-managed project/import/glob discovery is a separate
  capability, not permission inherited by tasks.
- Deny undeclared network access and control working-directory, environment and
  toolchain context. Clock, randomness and machine-specific state must not become
  hidden semantic inputs. Report violations as failures identifying the task and
  attempted access, rather than silently widening declarations or discovering
  new graph dependencies during execution.

Filesystem/network confinement alone cannot prove determinism or relocation
independence. Deterministic compiler settings, automatic path mapping and
relocation/output comparisons remain necessary alongside future sandboxing.
Enforcement belongs in the general construction/execution infrastructure, not
task-specific sandbox implementations.

## Proposed capture-once fetch

**Status: incremental migration.** NuGet assets facts are processed directly from
acquisition bindings. The additional preparation walk and mandatory imports
described above remain for the other resource producers until their producers
and consumers are migrated together.

### Boundary and success criteria

Capture the state of external resources, not the result of preparing a
configured build. Acquisition may walk declared dependencies to determine what
to fetch; it must not negotiate the configured build-reference graph.

First ask whether the task contract should eliminate discovery. An existing
helper's directory search or assembly inspection is not by itself a reason to
capture that behavior during Restore. If Build can supply a finite explicit
file set from authored items, acquisition manifests and producer outputs, the
action should consume that set. File-content analysis belongs in execution when
it does not need to return new graph structure or change the declared footprint.
Inputs may conservatively include candidates; they need not predict the minimal
set of files the tool ultimately reads.

```text
existing Restore evaluations -> acquisition requests + fetch intents
acquire dependencies          -> final package/pack/tool locations
capture external resources   -> one immutable fetch catalog
fresh hardened evaluation    -> pure selection + complete action graph
Ninja                        -> declared product actions
```

Capture introduces no additional project-evaluation pass. It does not invoke
`PrepareProjectReferences`, `ResolvePackageDependenciesForBuild`, or a fresh
SDK project evaluation to obtain already-selected references or analyzers.
Ordinary Restore keeps the framework/package processing it requires for
acquisition. Additional evaluations required by genuinely distinct acquisition
requests are not replaced by a path-only deduplication.

"Once" means once per resource observation within one Restore invocation,
including requests arriving from different projects, frameworks, or workers.
It is not a persistent cache keyed by path or an assertion that package/tool
directories never change. Cross-invocation reuse is deferred.

Success requires an evaluation/request count near conventional acquisition,
plus separately measured resource-capture work. Fewer snapshot writes alone
do not establish this. Capture's project-evaluation count must be zero, and
metadata discovery during construction must not initiate capture.

### Collect intents in the acquisition walk

Extend the existing Restore metadata collection to return typed `FetchIntent`
records alongside its acquisition requests. An intent contains a resource
kind, explicit path/root or acquisition locator, discovery options, required
fact facets, and origin for diagnostics. It does not contain a selected
compile-reference closure, winning project-reference framework, or evaluated
project-property dump.
An explicit action input is not automatically a fetch intent. Authored reference,
descriptor and source paths, and known producer outputs, do not require Restore
to inspect their contents when the action can consume them at execution.

SDK integration registers toolset roots, runtime-graph paths, platform SDK
requests, and explicit external roots already visible in Restore. NuGet supplies
the successful assets models, acquired package roots, pack requests, and package
SDK bindings. Repository integrations register Git scopes and exact mutable
cache/marker paths. These records are aggregated at the root; collecting them
must not schedule another project walk.

Preserve authored reference properties and removals when issuing acquisition
requests. The
[path collector](../../../../nuget-client/src/NuGet.Core/NuGet.Build.Tasks/NuGet.targets)
retains the request identity in the prototype profile and applies
explicit `AdditionalProperties`, property removals, and supplied
configuration/platform/framework assignments. It does not run
`AssignProjectConfiguration` or nearest-framework selection to manufacture
those assignments.

Request identity and resource identity are separate. Different configurations
may acquire the same physical package and share its inventory. Configurations
that change package requirements cannot be collapsed merely because their
project paths match. If NuGet cannot express both specifications in one
dependency specification, partition acquisition into compatible batches.
Conflicting specifications that write the same assets/output path are rejected
until authoring supplies disjoint restore paths; do not silently keep the last
writer or pretend path metadata solves NuGet's identity constraints. The target
is one Restore operation per compatible acquisition batch, not one per project.

Package props/targets and restored SDK imports remain live source authoring in
the fresh hardened evaluation. Capture does not evaluate them again. Acquired
package and tool roots provide inventories and supported metadata facets for
later pure selection, including analyzers named only by package imports.
Authoring that needs otherwise unavailable external state to shape the graph
must declare an acquisition-time intent. An additional explicit action-input
path alone does not require one. Missing fact coverage is an error, not a reason
to discover that state during construction. Likewise, Restore-generated authoring
that needs external state must register the intent before the root capture barrier.

Post-acquisition processing needs an explicit migration contract. A child project's
ordinary NuGet graph visit does not execute that child's `Restore` target or
its `AfterTargets="Restore"` hooks. Do not preserve those effects by restoring
every child again. Prefer direct processing of successful acquisition results
plus finite resource bindings collected in the existing acquisition visits.
Ninja needs the resulting resource facts, not retained Restore project instances.
Do not introduce instance retention or a target-dispatch coordinator unless a
concrete resource producer demonstrates why its finite bindings are insufficient.
Processing must not change global properties, reload imports, walk references,
or use SDK build resolution as a discovery helper.

The NuGet integration collects assets/output paths and compiler/language identity
during existing per-framework Restore visits. After successful acquisition, a
single root task validates the bindings and writes each distinct output once,
including on an up-to-date Restore. Equivalent admitted request contexts retain
all their resource bindings. The default manifest is shared across frameworks
and configurations because it contains the whole assets model, not a configured
selection; conflicting bindings for one destination fail. This first producer
migration does not remove the remaining preparation walk.

Framework-pack bindings use the same boundary: existing acquisition visits record
pack requirements, lookup/version observations, explicit member catalogs and
runtime-graph/resource-output identities. Successful acquisition supplies ordered
package folders; the root translator compiles compatible bindings into a shared
resource manifest without another framework-resolution pass. Preserve original
installed misses separately from package fallback hits. Reject incompatible
machine context, folder precedence or same-root explicit catalogs rather than
quietly merging them; separate scopes can use separate outputs. Resources may be
shared without equating their acquisition request or configured Build identities.
Platform display-name observations are a separate native acquisition catalog.
An unconfigured locator finds the shared pack manifest before its resource facts
are imported. There is no additional configured preparation traversal.

Child Restore/capture hooks are not replayed; producers must use this result/intent
contract, as the acquisition-only fresh-import regression does. Package-only hooks invisible
to the Restore evaluation cannot be invoked magically after acquisition:
acquired package inventories cover package-local inputs, and other external
requirements need an explicit acquisition-side declaration. The legacy profile
retains its current hooks until this authoring migration is validated.

### Resource contracts

An inventory records names, existence, and required contents/metadata without
applying project-specific build selection. Typed collectors bound their reads
to the requested resources; a directory root is not permission for arbitrary
filesystem exploration.

Resource capture is a translation/compilation boundary: encode consumed external
formats as MSBuild items, properties and metadata, not opaque XML/JSON/text blobs
inside generated props. Preserve ordering, identities, empty/absent distinctions
and data needed by selection. Construction may rebuild typed models from these
facts, but should not need the original serialization or its parser.

| Resource | Capture | Pure construction-time work |
| --- | --- | --- |
| Assets and packages | Successful assets data, package locations/folder precedence, package file inventory, conflict versions, related-file presence, locale facts | Framework/RID assets, dependency, analyzer, copy-local and conflict selection |
| Framework/host packs | Available/missing pack locations, raw framework/platform/override data, legacy inventories, path-convention existence facts, host files | Framework/profile/language filtering, references/analyzers, runtime frameworks, preferred packages and apphost choice |
| Compiler/analyzer tools | Unavoidable tool-location/identity facts; reuse packaged tool and dependency manifests rather than assume directory enumeration is required | Supply the finite compiler/analyzer dependency set from explicit items, manifests and producer outputs |
| Runtime graph | Explicit graph identity, ordered RID imports, dependency sets/ranges and compatibility-profile records | Framework and RID compatibility |
| Git | Repository/worktree, remote/configuration scope, roots/revision/branch and tracked/untracked state | Project `Compile` intersection, source-root projection and URL translation |
| Platform SDK | Location/discovery options and results, relevant existence and metadata-directory facts | Derive platform properties and reference paths |
| Unavoidable external presence facts | Presence values that actually affect graph structure, such as an optional suppression file | Derive explicit references and companion inputs; keep file-content analysis within declared actions |
| Mutable caches/markers | Exact existence observations and required marker initialization | Consume the recorded pre-build state under existing semantics |

The existing
[NuGet writer](../../../../sdk/src/Tasks/Microsoft.NET.Build.Tasks/WriteNuGetInputs.cs)
already encodes assets structurally as native facts.
The [SDK pack writer](../../../../sdk/src/Tasks/Microsoft.NET.Build.Tasks/WriteFrameworkPackInputs.cs)
likewise translates pack contents and its runtime graph rather than recording winners.
The [shared runtime-graph writer](../../../../sdk/src/Tasks/Microsoft.NET.Build.Tasks/WriteRuntimeGraphInputs.cs)
compiles acquisition-visible graph bindings into native rows for both SDK and
Arcade consumers. Unconfigured project manifests import the shared resources;
Arcade's zero-I/O selectors reconstruct typed models directly from those items.
Additional external graphs require acquisition-visible `RuntimeGraphResource`
declarations, including when package targets become available only in fresh Build.
The ordinary opt-in
[framework manifest](../../../../sdk/src/Tasks/Microsoft.NET.Build.Tasks/WriteFrameworkReferenceFetchManifest.cs)
continues to receive selected references and analyzers. Hardened resources preserve
all inputs to the selection in
[targeting-pack resolution](../../../../sdk/src/Tasks/Microsoft.NET.Build.Tasks/ResolveTargetingPackAssets.cs),
including profile and language metadata, legacy enumeration, duplicate rules,
`net5.0` path fallback, first-reference existence fallback, and conflict data.

For compiler inputs,
[directory expansion](../../../../roslyn/src/Compilers/Core/MSBuildTask/Microsoft.CSharp.Core.targets)
currently occurs before the writer receives its file list. Audit whether tool
and acquired-package manifests can replace that expansion before introducing
new catalog inventories. Where an unavoidable inventory remains, construction
uses it to supply explicit files, not an open-ended tool search. Incidental
acquisition must not add files to actions or create product dependencies.

The prototype applies this rule to ILLink: its declared-I/O profile rejects `-d` search-directory
arguments and implicit filesystem search fallbacks. It takes explicit assembly
and reference paths, descriptors, symbols/companions and tool files. The existing
task already exposes `AssemblyPaths` and `ReferenceAssemblyPaths` as explicit
`-reference` inputs; runtime authoring supplies references in project-reference
precedence order and known output files instead of deriving `-d` directories.
External companions are explicit `ILLinkAdditionalInput` items; future companions
and tool runfiles come from known producer outputs.
Assembly resolution and metadata inspection then happen during execution,
within that declared set. Undeclared file access is an error, not permission to
search the containing directory. Unresolved assembly identities follow explicit
linker options, such as `--skip-unresolved`, without a filesystem-search fallback.

The per-project `WriteILLinkInputs` directory/PE scan has been removed, not
centralized in Restore. Symbols and other companions retain their declared producers.
Custom steps, dependency dumps, multi-module assemblies and linked resources
currently fail closed in the explicit profile; supporting them requires equally
explicit file contracts.
Adapt ApiCompat and other directory-searching consumers under the same rule
where explicit file inputs suffice. Preserve ordinary tool behavior outside
the opt-in declared-I/O profile; these task/authoring changes need their own
correctness and independent-execution validation.

Empty and negative observations are explicit facts. Cataloging a pack known
only from an unselected framework may record that it is unavailable without
trying to prepare that framework's references. Selecting an unavailable required
pack during construction still fails. A required external file that acquisition
promised to supply must exist before catalog publication.
Inventory coverage records its root, depth and filters. Absence can be inferred
only inside a completely recorded scope; an uncaptured path or facet is unknown,
not false. Physical sidecars and directory members matter where current behavior
enumerates them; a package's advertised file list is not a substitute for those
observations.

Product-generated tools/references are never external inventory roots. Their
known paths retain producer edges. If their future contents would be needed to
discover more graph structure, authoring must declare that structure or split
the build; capture must not build the product, enable `DesignTimeBuild`, or
suppress a missing-pack check.

### Coordinator, keys, and overlapping reads

The root Restore owns a `FetchCoordinator`. Workers return intents; the root
merges and executes resource collectors after acquisition and Restore extension
writes finish. No process-local worker cache is relied upon for cross-node
"once" semantics. A collector may parallelize independent resources without
evaluating projects or scheduling product targets.

Conceptually, a resource key is:

```text
ResourceKey = (collector/schema version, kind, absolute logical locator,
               discovery-option signature)
ObservationKey = (absolute observed path, observation kind, read options)
```

Configuration, project path, and target framework do not enter a resource key
unless they actually change its locator or discovery options. Ordered fallback
roots, Git remote/configuration/worktree scope, platform overrides and host
context are semantic inputs. Case comparison follows the explicit host/path
rules; locale-dependent string comparison is not a key algorithm.

Keep exact action-path spellings and logical-root identities. Lexical path
normalization does not prove that symlink aliases are interchangeable. Capture
records or rejects aliases under the collector's root policy; construction
does not resolve them through new ambient probes. Links or metadata paths that
escape a requested root require a separate explicit resource or are rejected.

Before capture, union required facets for a resource: for example file names,
text contents or presence facts that cannot be eliminated by an explicit action
contract. Do not add PE/module or companion discovery merely to preserve an
existing task's directory-search interface. The invocation
observation table reuses identical reads across collectors and overlapping roots.
One unavoidable directory enumeration may serve multiple genuine discovery
requests; one file read may serve multiple necessary facts. Typed parsing can differ,
but observation sharing does not merge different discovery semantics.

Resource metadata can reveal more necessary external observations, such as
pack manifest paths. Collectors may expand that resource-only
worklist with provenance and cycle handling. This is not a project-reference
walk and cannot create configured build requests.

Do not eagerly inspect every binary in every acquired package. Successful
assets/package manifests identify candidate files and roles across their
targets; those bound the metadata facets that later selection can need.
Collecting that resource inventory is distinct from choosing a project's
winning assets. New facts needed for graph construction require a declared
collector contract, not a speculative scan of the package cache or the whole
machine. Explicit action-input files do not need metadata capture merely because
they are outside those inventories.

Each resource/facet computation has one shared result, including failure, in
the invocation. Concurrent duplicates join it rather than starting another
read. A missing facet requested after the capture barrier is a coverage error;
there is no construction-time "capture on miss." Capture failures require a
new Restore, not an unchecked stale-cache result.

### Catalog representation and publication

Use one profile directory supplied by the driver, with immutable generation
directories and an atomic current-generation record. Proposed logical records:

```text
FetchCatalog:
  format/schema, generation, producer/toolset identity, host context
  acquisition requests and assets/package/SDK-binding associations
  resource keys, coverage/facets, fact payload digests and provenance

ResourceFacts:
  explicit discovery inputs
  availability, inventories, contents and metadata
  subordinate observation identities
```

These are data records, not evaluated SDK/property snapshots. Physical payloads
may be split by resource, but a project does not receive its own serialized copy
of the same resource facts.

At Restore start, atomically mark the profile as preparing a new generation.
Capture writes staging payloads after acquisition, validates all required
resources, and finalizes the immutable generation before atomically marking it
complete. Publication must remain on a filesystem supporting the required
atomic replacement operations. A failed Restore leaves the new profile
incomplete: ordinary Build cannot silently use its previous successful catalog.
Concurrent writers to one profile are rejected. Existing committed generations
and diagnostics need not be deleted to recover.

Capture freshness is invocation-scoped. Repeating Restore reads external state
again, including mutable tool directories and caches. Do not use mtimes, path
identity, or a package's apparent immutability as an unproven freshness check.
Changing state that affects facts requires a new Restore and graph generation;
automatic external-change detection and persistent resource caching are separate
future designs.

Atomic catalog publication is not an atomic snapshot of the whole filesystem.
Acquisition and registered finalization must finish before observations begin,
and external resources must be stable while their capture-dependent data is
used. Report detectable changes during a read as failures; do not claim that
mtime checks can prove global consistency. Mutable caches/markers keep their
explicit pre-build observation semantics and execution ownership. Stronger
filesystem snapshotting is outside this first design.

### Consume without another input-evaluation pass

The engine loads and validates the named completed catalog once, before fresh
hardened project evaluation, as a narrowly defined graph-input capability.
It checks generation/schema/context and payload associations/digests. This
does not grant tasks filesystem access or broaden ordinary property-function
permissions. SDK binding replay uses that same generation.

The engine supplies an immutable catalog context to evaluation and audited
zero-I/O selectors. Selectors receive the catalog identity, resource key and
ordinary explicit selection parameters; their results depend on those facts,
not an ambient service or mutable process cache. Evaluation-time platform/SDK
fact lookups use the same restricted, deterministic context. Parsing and sharing
the catalog once avoids importing/recreating a large common item collection
for every configured project.
Selectors cannot mutate shared models; they return project-local items from
the immutable data.

Graph construction performs framework/profile/analyzer/asset/reference
selection during its normal fresh evaluations and target walk. It does not
run a preliminary graph to determine fetch scope. Source authoring and permitted
source-glob discovery retain their existing engine capabilities.

Separate validation of acquisition coverage from resource freshness.
Construction validates its Restore-relevant requests against the recorded
acquisition records using metadata already available in its normal evaluation.
Initially retain the existing requirement for matching entry configuration and
explicit input context. Do not hash all live authoring into a frozen project
snapshot: evaluation-only source/SDK authoring changes remain supported when
acquisition requests and needed resource coverage still match. A changed package
request or external locator requires Restore, even if a same-named old assets
file exists.

Missing keys/facets, incompatible context, malformed data, and incomplete
publication fail before graph publication. Absence facts may drive only the
explicitly supported selection rules. There is no legacy-manifest or live-machine
fallback. Selected external files still enter action `DeclaredInputs`; catalog
identity also participates in graph-input identity. A broad inventory is not
itself a broad action-input list.

### Migration and validation

Audit and tighten directory-searching task contracts first, starting with
ILLink's explicit references and outputs. Remove unnecessary preparation
consumers before defining the catalog's remaining required resources.
Implement the coordinator/catalog spine and existing-Restore intent aggregation
with a bounded fixture. Add raw framework-pack facts and a zero-I/O
replacement for manifest replay, then compiler/analyzer selection from acquired
tool/package inventories. Adapt NuGet/runtime-graph payload storage and the
remaining genuinely necessary Git/platform/presence/cache consumers to the same generation.
Package-specific or repository-specific external state that must shape the
graph requires authored intents, not additional capture evaluations. Explicit
action inputs are not extra catalog requirements.

Develop behind an explicit proposed capture-once profile. Keep ordinary builds
and the current legacy profile unchanged until migration is complete. Compare
separate profiles; do not fill missing new facts from old per-project snapshots.
Framework migration alone is a contract milestone, not a claim that the
Restore evaluation regression has been fixed.

Before enabling the replacement for the runtime-library profile, verify:

- One observation per unique invocation key/facet under diamond references,
  multiple TFMs, overlapping roots and multi-node acquisition. Count actual
  opens/enumerations, not just writer calls or distinct item identities.
- No added capture evaluations, build-edge negotiation, or per-project nested
  Restore. Report required acquisition batches separately from capture work.
- Fresh imports and explicit child configuration/property removals still work;
  conflicting assets specifications fail instead of overwriting one another.
- Late package analyzers are covered by acquired inventories; unregistered loose
  roots fail; generated tools retain producers and no DLL/resources are built
  during capture.
- Declared-I/O ILLink uses explicit references rather than `-d` or implicit
  directory fallbacks; undeclared file access fails, metadata reads occur only
  during execution, and the input/output set covers supported symbols and tool
  companions without a Restore-time linker inventory. Unsupported modules and
  linked resources fail closed.
- Profile/language filtering, framework/path fallbacks, conflict facts and
  metadata probes match existing behavior, including unselected unavailable packs.
- Mutation between Restore invocations refreshes facts; capture failure,
  partial publication, incompatible contexts and concurrent writers cannot
  consume a stale or partial default catalog.
- Prepared selections, action descriptors and normalized Ninja graphs match;
  focused fixtures execute independently. Repeat full execution if graph or
  output semantics intentionally change.
- Matched Release timings account separately for acquisition evaluations,
  unique external observations, capture serialization and graph construction.
  Do not infer the required fetch time from the current writer-task timings.

## Prototype boundary and later work

The implemented emitter supports Unix shell commands, one root project with
supported configured-project requests, conservative action ordering, and
dependencies on earlier producers. It rejects forward-produced inputs,
ordinary tasks without DeclaredIO, and unsupported hosting/error-control modes.
`DependsOnTargets`, before/after targets, batching, and supported `CallTarget`
construction use the existing hardened walk. Participating zero-I/O tasks
must use explicit DeclaredIO with empty declarations. The separate Pure
annotation, interface, and environment have been retired; participating tasks
use the existing `TaskEnvironment` for project-directory context.

`--hardened-graph` always constructs a graph. `MSBuildEmitActionGraph`,
`MSBuildActionTaskHost`, and `MSBuildActionDotNetHost` must be configured; there
is no validation-then-execution fallback. Restore must run separately without
`--hardened-graph`, before starting construction.

Manifests have content-derived names and are written before the Ninja entry
point is atomically replaced; unchanged manifests and entry points retain
their timestamps. Adjacent managed assemblies, runtime configuration files,
and native libraries in the host/task directories are conservative tool
dependencies. Tools loaded elsewhere must still appear in declared inputs.
Automatic runtime/tool-closure discovery and graph-input inventories are not
implemented. Property functions in graph mode have a narrow allowlist,
including during evaluation; unsupported SDK imports must be adapted rather
than silently allowed. This is not yet a general SDK or runtime-repository build.

Every file-I/O action must produce at least one persistent regular file, and
every declared output must exist on success. Inputs are existing external
regular files or required outputs of predecessor actions; generated inputs
need not exist during construction.

`DeclaredExec` and persistent `Csc` additionally support one compiler-owned
generated-source tree through `DeclaredOutputTrees`: an absolute root with
`ArchiveFile`, `DyndepFile` and `ReceiptFile` metadata. Archive and dyndep are
regular compiler outputs; a separate materializer owns the root, receipt and
dynamic members. All paths are disjoint from other owned outputs, inputs and
graph metadata. Tree item values and metadata must be static. Compilation retains
logical generator paths and emits a deterministic archive; the host publishes
dyndep only after compiler success. Ninja dyndep tracks every member plus the root
directory so deletion, including an empty-tree root, reruns materialization rather
than compilation. Replacement and pruning require prior receipt ownership;
unowned files and linked/traversing paths are errors. Files are published
individually, not through an atomic whole-tree transaction. Trees are outputs
only, not directory inputs or construction-time item discovery.

Reject unaudited ordinary tasks, unresolved parameters, task factories, specialized
runtime/architecture hosting, `OnError`, non-default `ContinueOnError`,
execution-time status control, general directory outputs, optional input absences,
optional/deleted outputs, in-place updates, and outputless file-I/O actions.
Synthetic success stamps must not hide unsupported filesystem effects.

The first milestone is a small task chain, then a pinned framework-only C#
compilation and a two-project build. Start with conservative ordering and
`ninja -j1`; allow concurrency only where dependencies establish its safety.
The explicit Hello World fixture now demonstrates real compiler execution,
runtime-config generation, source invalidation, and compiler failure through
standalone hosts. It does not yet admit an ordinary SDK `Build` target chain;
see the [prototype roadmap](hardened-static-graph-implementation.md#5-compile-with-the-pinned-sdk).

Content caching, generalized fetch, deferred value flow, richer failure
handling, relocation, automatic regeneration, and persistent analysis are
later work. Action identity is not a future cache key: generated input
digests become available only during execution, and consumer keys should use
consumed artifact digests rather than producer action keys.
[Named products](hardened-named-products.md) separately describes future root
selection and artifact demand.
