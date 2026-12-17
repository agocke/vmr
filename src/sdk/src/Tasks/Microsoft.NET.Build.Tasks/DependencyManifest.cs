// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Microsoft.Extensions.DependencyModel;
using NuGet.Packaging.Core;
using NuGet.ProjectModel;
using NuGet.RuntimeModel;

namespace Microsoft.NET.Build.Tasks;

internal static class DependencyManifest
{
    internal static DependencyContext Create(
        DepsFileParameters inputs,
        string projectPath,
        LockFile? lockFile,
        RuntimeGraph? runtimeGraph,
        string? referenceAssembliesPath,
        Func<string, string> getFullPath,
        Func<string, string, string, RuntimeFile>? runtimeFileResolver)
    {
        string? runtime = inputs.RuntimeIdentifier is null or "" or "any" ? null : inputs.RuntimeIdentifier;
        ProjectContext? projectContext = lockFile?.CreateProjectContext(
            inputs.TargetFramework, runtime, inputs.PlatformLibraryName, inputs.RuntimeFrameworks, inputs.IsSelfContained);
        LockFileLookup? lookup = lockFile == null ? null : new LockFileLookup(lockFile, Path.GetDirectoryName(projectPath));
        CompilationOptions options = CompilationOptionsConverter.ConvertFrom(inputs.CompilerOptions);
        SingleProjectInfo mainProject = SingleProjectInfo.Create(
            projectPath, inputs.AssemblyName, inputs.AssemblyExtension, inputs.AssemblyVersion, inputs.AssemblySatelliteAssemblies);

        var runtimePaths = new HashSet<string>(inputs.UserRuntimeAssemblies.Select(i => i.ItemSpec), StringComparer.OrdinalIgnoreCase);
        bool IsRuntimeAssembly(DepsItem item) => runtimePaths.Contains(item.ItemSpec);

        bool ShouldIncludeRuntimeAsset(DepsItem item) => inputs.IsSelfContained
            ? !inputs.IsSingleFile || !item.GetMetadata(MetadataKeys.DropFromSingleFile).Equals("true")
            : item.HasMetadataValue(MetadataKeys.RuntimePackAlwaysCopyLocal, "true");

        // Project references already represented by the assets file aren't direct references.
        IEnumerable<ReferenceInfo> references = ReferenceInfo.CreateReferenceInfos(inputs.ReferenceAssemblies);
        IEnumerable<ReferenceInfo> direct = ReferenceInfo.CreateDirectReferenceInfos(
            inputs.ReferencePaths, inputs.ReferenceSatellitePaths, lookup, IsRuntimeAssembly, inputs.IncludeProjectsNotInAssetsFile);
        IEnumerable<ReferenceInfo> dependencies = ReferenceInfo.CreateDependencyReferenceInfos(
            inputs.ReferenceDependencyPaths, inputs.ReferenceSatellitePaths, IsRuntimeAssembly);
        Dictionary<string, SingleProjectInfo> projects = SingleProjectInfo.CreateProjectReferenceInfos(
            inputs.ReferencePaths, inputs.ReferenceSatellitePaths, IsRuntimeAssembly, getFullPath);

        DependencyContextBuilder builder = projectContext != null
            ? new DependencyContextBuilder(mainProject, inputs.IncludeRuntimeFileVersions, runtimeGraph, projectContext, lookup)
            : new DependencyContextBuilder(mainProject, inputs.IncludeRuntimeFileVersions, inputs.RuntimeFrameworks, runtime,
                inputs.IsSelfContained, inputs.PlatformLibraryName, inputs.TargetFramework);

        builder.WithMainProjectInDepsFile(inputs.IncludeMainProject)
            .WithTrimLibrariesWithoutAssets(inputs.TrimDepsJsonLibrariesWithoutAssets)
            .WithReferenceAssemblies(references)
            .WithDirectReferences(direct)
            .WithDependencyReferences(dependencies)
            .WithReferenceProjectInfos(projects)
            .WithRuntimePackAssets(inputs.RuntimePackAssets.Where(ShouldIncludeRuntimeAsset).Select(RuntimePackAssetInfo.FromItem))
            .WithCompilationOptions(options)
            .WithReferenceAssembliesPath(referenceAssembliesPath)
            .WithRuntimeFileResolver(runtimeFileResolver)
            .WithPackagesThatWereFiltered(GetFilteredPackages(inputs.RuntimeStorePackages));

        if (inputs.CompileReferences.Length > 0)
        {
            builder.WithCompileReferences(ReferenceInfo.CreateReferenceInfos(inputs.CompileReferences));
        }

        builder.WithResolvedNuGetFiles(inputs.ResolvedNuGetFiles.Select(f => new ResolvedFile(f, false))
            .Concat(inputs.ResolvedRuntimeTargetsFiles.Select(f => new ResolvedFile(f, true))));

        return builder.Build(inputs.UserRuntimeAssemblies.Select(item =>
        {
            string directory = item.GetMetadata(MetadataKeys.DestinationSubDirectory);
            string? destination = string.IsNullOrEmpty(directory) ? null : Path.Combine(directory, Path.GetFileName(item.ItemSpec));
            return (getFullPath(item.ItemSpec), destination);
        }).ToArray());
    }

    private static Dictionary<PackageIdentity, string>? GetFilteredPackages(DepsItem[]? runtimeStorePackages)
    {
        if (runtimeStorePackages is not { Length: > 0 })
        {
            return null;
        }

        var packages = new Dictionary<PackageIdentity, string>();
        foreach (var package in runtimeStorePackages)
        {
            packages.Add(ItemUtilities.GetPackageIdentity(package), package.GetMetadata(MetadataKeys.RuntimeStoreManifestNames));
        }
        return packages;
    }

    internal static void Write(DependencyContext context, string output)
    {
        using var stream = File.Create(output);
        new DependencyContextWriter().Write(context, stream);
    }

    internal static void CheckRuntimeIdentifiers(DependencyContext context, string[]? validPlatforms, Action<string, string> warn)
    {
        if (validPlatforms == null)
        {
            return;
        }

        List<string> libraries = [];
        List<string> rids = [];
        foreach (var library in context.RuntimeLibraries)
        {
            int previousCount = rids.Count;
            foreach (var group in library.RuntimeAssemblyGroups.Concat(library.NativeLibraryGroups))
            {
                string? rid = group.Runtime;
                if (!string.IsNullOrEmpty(rid))
                {
                    int separator = rid.LastIndexOf('-');
                    string platform = separator < 0 ? rid : rid.Substring(0, separator);
                    if (Array.IndexOf(validPlatforms, platform.ToLowerInvariant()) == -1)
                    {
                        rids.Add(rid);
                    }
                }
            }
            if (rids.Count != previousCount)
            {
                libraries.Add(library.Name);
            }
        }

        if (rids.Count > 0)
        {
            libraries.Sort();
            rids.Sort();
            warn(string.Join(", ", rids.Distinct()), string.Join(", ", libraries.Distinct()));
        }
    }
}
