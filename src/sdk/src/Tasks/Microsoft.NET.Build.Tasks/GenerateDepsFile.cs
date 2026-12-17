// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#nullable disable

global using DepsFileParameters = Microsoft.NET.Build.Tasks.GenerateDepsFile;
global using DepsItem = Microsoft.Build.Framework.ITaskItem;

using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;
using Microsoft.Extensions.DependencyModel;
using NuGet.ProjectModel;
using NuGet.RuntimeModel;

namespace Microsoft.NET.Build.Tasks
{
    /// <summary>
    /// Generates the $(project).deps.json file.
    /// </summary>
    [MSBuildMultiThreadableTask]
    public class GenerateDepsFile : TaskBase, IMultiThreadableTask
    {
        public TaskEnvironment TaskEnvironment { get; set; } = TaskEnvironment.Fallback;

        [Required]
        public string ProjectPath { get; set; }

        public string AssetsFilePath { get; set; }

        [Required]
        public string DepsFilePath { get; set; }

        [Required]
        public string TargetFramework { get; set; }

        public string RuntimeIdentifier { get; set; }

        public string PlatformLibraryName { get; set; }

        public ITaskItem[] RuntimeFrameworks { get; set; }

        [Required]
        public string AssemblyName { get; set; }

        [Required]
        public string AssemblyExtension { get; set; }

        [Required]
        public string AssemblyVersion { get; set; }

        public ITaskItem[] AssemblySatelliteAssemblies { get; set; } = Array.Empty<ITaskItem>();

        [Required]
        public bool IncludeMainProject { get; set; }

        public bool TrimDepsJsonLibrariesWithoutAssets { get; set; }

        // @(ReferencePath) that will be passed to
        public ITaskItem[] ReferencePaths { get; set; } = Array.Empty<ITaskItem>();

        // Full set of @(ReferenceDependencyPaths) found by RAR
        public ITaskItem[] ReferenceDependencyPaths { get; set; } = Array.Empty<ITaskItem>();

        // Full set of @(ReferenceSatellitePaths) found by RAR
        public ITaskItem[] ReferenceSatellitePaths { get; set; } = Array.Empty<ITaskItem>();

        // Subset of @(ReferencePath) that is not CopyLocal, used for compilation, but not runtime assets
        public ITaskItem[] ReferenceAssemblies { get; set; } = Array.Empty<ITaskItem>();

        // Runtime assets for self-contained deployment from runtime pack
        public ITaskItem[] RuntimePackAssets { get; set; } = Array.Empty<ITaskItem>();

        public ITaskItem CompilerOptions { get; set; }

        public ITaskItem[] RuntimeStorePackages { get; set; }

        // NuGet compilation assets
        [Required]
        public ITaskItem[] CompileReferences { get; set; }

        // NuGet runtime assets for root directory: @(NativeCopyLocalItems), @(ResourceCopyLocalItems), @(RuntimeCopyLocalItems)
        [Required]
        public ITaskItem[] ResolvedNuGetFiles { get; set; }

        // NuGet runtime assets for runtimes* directory
        [Required]
        public ITaskItem[] ResolvedRuntimeTargetsFiles { get; set; }

        // CopyLocal subset ot of @(ReferencePath), @(ReferenceDependencyPath)
        // Used to filter out non-runtime assemblies from deps file. Only project and direct references in this
        // set will be written to deps file as runtime dependencies.
        public ITaskItem[] UserRuntimeAssemblies { get; set; } = [];

        public bool IsSelfContained { get; set; }

        public bool IsSingleFile { get; set; }

        public bool IncludeRuntimeFileVersions { get; set; }

        public bool IncludeProjectsNotInAssetsFile { get; set; }

        // List of runtime identifier (platform part only) to validate for runtime assets
        // If set, the task will warn on any RIDs that aren't in the list
        public string[] ValidRuntimeIdentifierPlatformsForAssets { get; set; }

        [Required]
        public string RuntimeGraphPath { get; set; }

        List<ITaskItem> _filesWritten = new();

        [Output]
        public ITaskItem[] FilesWritten
        {
            get { return _filesWritten.ToArray(); }
        }

        private void WriteDepsFile(AbsolutePath projectPath, AbsolutePath depsFilePath)
        {
            LockFile lockFile = AssetsFilePath != null
                ? new LockFileCache(this).GetLockFile(
                    string.IsNullOrEmpty(AssetsFilePath) ? AssetsFilePath : TaskEnvironment.GetAbsolutePath(AssetsFilePath))
                : null;
            RuntimeGraph runtimeGraph = lockFile != null && IsSelfContained
                ? new RuntimeGraphCache(this).GetRuntimeGraph(
                    string.IsNullOrEmpty(RuntimeGraphPath) ? RuntimeGraphPath : TaskEnvironment.GetAbsolutePath(RuntimeGraphPath))
                : null;
            string referenceAssembliesPath = new FrameworkReferenceResolver(TaskEnvironment.GetEnvironmentVariable).GetDefaultReferenceAssembliesPath();
            WriteDependencyContext(
                BuildDependencyContext(projectPath, lockFile, runtimeGraph, referenceAssembliesPath),
                depsFilePath);
        }

        protected DependencyContext BuildDependencyContext(
            AbsolutePath projectPath,
            LockFile lockFile,
            RuntimeGraph runtimeGraph,
            string referenceAssembliesPath,
            Func<string, string, string, RuntimeFile> runtimeFileResolver = null)
        {
            return DependencyManifest.Create(this, projectPath.Value, lockFile, runtimeGraph, referenceAssembliesPath,
                path => Path.GetFullPath(TaskEnvironment.GetAbsolutePath(path).Value), runtimeFileResolver);
        }

        protected void WriteDependencyContext(DependencyContext dependencyContext, AbsolutePath depsFilePath)
        {
            DependencyManifest.Write(dependencyContext, TaskEnvironment.GetOutputPath(depsFilePath.Value).Value);
            _filesWritten.Add(new TaskItem(depsFilePath.OriginalValue));
            DependencyManifest.CheckRuntimeIdentifiers(dependencyContext, ValidRuntimeIdentifierPlatformsForAssets, (rids, libraries) =>
                Log.LogWarning(Strings.NonPortableRuntimeIdentifierDetected, rids, libraries));
        }

        protected override void ExecuteCore()
        {
            AbsolutePath absoluteProjectPath = TaskEnvironment.GetAbsolutePath(ProjectPath);
            AbsolutePath absoluteDepsFilePath = TaskEnvironment.GetAbsolutePath(DepsFilePath);
            WriteDepsFile(absoluteProjectPath, absoluteDepsFilePath);
        }
    }
}
