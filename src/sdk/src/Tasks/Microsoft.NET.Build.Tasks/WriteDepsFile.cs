// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#if !GENBUILD
using Microsoft.Build.Framework;
#endif
using Microsoft.Extensions.DependencyModel;
using NuGet.ProjectModel;
using NuGet.RuntimeModel;

namespace Microsoft.NET.Build.Tasks;

#if !GENBUILD
/// <summary>
/// Writes a dependency manifest from explicit metadata and declared file contents.
/// </summary>
[MSBuildDeclaredIOTask(SandboxVersion = 1)]
[MSBuildMultiThreadableTask]
public sealed partial class WriteDepsFile : GenerateDepsFile
{
    protected override void ExecuteCore()
    {
        DependencyContext context = CreateDeclaredManifest(
            path => TaskEnvironment.GetAbsolutePath(path).Value,
            path => TaskEnvironment.GetInputPath(path).Value,
            path => LockFileCache.ReadLockFile(path, Log));
        WriteDependencyContext(context, TaskEnvironment.GetAbsolutePath(DepsFilePath));
    }
}
#endif

public sealed partial class WriteDepsFile
{
    public DepsItem[] DeclaredInputs { get; set; } = [];
    public DepsItem[] DeclaredOutputs { get; set; } = [];
    public string? ReferenceAssembliesPath { get; set; }

    private DependencyContext CreateDeclaredManifest(Func<string, string> absolutePath,
        Func<string, string> inputPath, Func<string, LockFile> readLockFile)
    {
        var inputs = new HashSet<string>(DeclaredInputs.Select(item => absolutePath(item.ItemSpec)), PathComparer);
        string output = absolutePath(DepsFilePath);
        if (DeclaredOutputs.Length != 1 || !PathComparer.Equals(output, absolutePath(DeclaredOutputs[0].ItemSpec)))
        {
            throw new BuildErrorException(Strings.UnsupportedDepsFileParameter, nameof(DeclaredOutputs), DepsFilePath);
        }

        string assetsPath = Input(AssetsFilePath);
        var lockFile = readLockFile(assetsPath);
        RuntimeGraph? runtimeGraph = IsSelfContained ? JsonRuntimeFormat.ReadRuntimeGraph(Input(RuntimeGraphPath)) : null;
        var context = DependencyManifest.Create(
            this,
            absolutePath(ProjectPath),
            lockFile,
            runtimeGraph,
            ReferenceAssembliesPath,
            path => Path.GetFullPath(absolutePath(path)),
            ResolveRuntimeFile);
        ValidatePaths(context);
        return context;

        string Input(string path)
        {
            if (string.IsNullOrEmpty(path))
            {
                throw new BuildErrorException(Strings.UnsupportedDepsFileParameter, nameof(DeclaredInputs), path);
            }

            string logicalPath = absolutePath(path);
            if (!inputs.Contains(logicalPath))
            {
                throw new BuildErrorException(Strings.UndeclaredDepsFileInput, logicalPath);
            }

            return inputPath(path);
        }

        RuntimeFile ResolveRuntimeFile(string path, string sourcePath, string localPath)
        {
            if (!IncludeRuntimeFileVersions)
            {
                return new RuntimeFile(path, null, null, localPath);
            }

            var versions = RuntimeFileVersions.Read(Input(sourcePath));
            return new RuntimeFile(path, versions.AssemblyVersion, versions.FileVersion, localPath);
        }
    }

    private static StringComparer PathComparer => Path.DirectorySeparatorChar == '\\' ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static void ValidatePaths(DependencyContext context)
    {
        RelativePath(context.CompilationOptions.KeyFile);
        foreach (var library in context.CompileLibraries)
        {
            RelativePath(library.Path);
            RelativePath(library.HashPath);
            foreach (string path in library.Assemblies)
            {
                RelativePath(path);
            }
        }

        foreach (var library in context.RuntimeLibraries)
        {
            RelativePath(library.Path);
            RelativePath(library.HashPath);
            RelativePath(library.RuntimeStoreManifestName);
            foreach (var file in library.RuntimeAssemblyGroups.Concat(library.NativeLibraryGroups).SelectMany(group => group.RuntimeFiles))
            {
                RelativePath(file.Path);
                RelativePath(file.LocalPath);
            }

            foreach (var resource in library.ResourceAssemblies)
            {
                RelativePath(resource.Path);
                RelativePath(resource.LocalPath);
            }
        }
    }

    private static void RelativePath(string? path)
    {
        if (!string.IsNullOrEmpty(path) && (path[0] is '/' or '\\' || (path.Length > 1 && path[1] == ':')))
        {
            throw new BuildErrorException(Strings.UnsupportedDepsFileParameter, "manifest path", path);
        }
    }
}
