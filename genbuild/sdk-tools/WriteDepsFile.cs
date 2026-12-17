// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

global using DepsFileParameters = Microsoft.NET.Build.Tasks.WriteDepsFile;
global using DepsItem = GenBuild.ToolItem;

using GenBuild;

namespace Microsoft.NET.Build.Tasks;

public sealed partial class WriteDepsFile : ITool
{
    public required string ProjectPath { get; init; }
    public required string AssetsFilePath { get; init; }
    public required string DepsFilePath { get; init; }
    public required string TargetFramework { get; init; }
    public string? RuntimeIdentifier { get; init; }
    public string? PlatformLibraryName { get; init; }
    public ToolItem[]? RuntimeFrameworks { get; init; }
    public required string AssemblyName { get; init; }
    public required string AssemblyExtension { get; init; }
    public required string AssemblyVersion { get; init; }
    public ToolItem[] AssemblySatelliteAssemblies { get; init; } = [];
    public required bool IncludeMainProject { get; init; }
    public bool TrimDepsJsonLibrariesWithoutAssets { get; init; }
    public ToolItem[] ReferencePaths { get; init; } = [];
    public ToolItem[] ReferenceDependencyPaths { get; init; } = [];
    public ToolItem[] ReferenceSatellitePaths { get; init; } = [];
    public ToolItem[] ReferenceAssemblies { get; init; } = [];
    public ToolItem[] RuntimePackAssets { get; init; } = [];
    public ToolItem? CompilerOptions { get; init; }
    public ToolItem[]? RuntimeStorePackages { get; init; }
    public required ToolItem[] CompileReferences { get; init; }
    public required ToolItem[] ResolvedNuGetFiles { get; init; }
    public required ToolItem[] ResolvedRuntimeTargetsFiles { get; init; }
    public ToolItem[] UserRuntimeAssemblies { get; init; } = [];
    public bool IsSelfContained { get; init; }
    public bool IsSingleFile { get; init; }
    public bool IncludeRuntimeFileVersions { get; init; }
    public bool IncludeProjectsNotInAssetsFile { get; init; }
    public string[]? ValidRuntimeIdentifierPlatformsForAssets { get; init; }
    public required string RuntimeGraphPath { get; init; }

    public int Execute()
    {
        var context = CreateDeclaredManifest(Path.GetFullPath, Path.GetFullPath,
            path => LockFileReader.Read(path, message => Console.Error.WriteLine(message.Message)));
        string output = Path.GetFullPath(DepsFilePath);
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        DependencyManifest.Write(context, output);
        if (ValidRuntimeIdentifierPlatformsForAssets is { Length: > 0 })
        {
            DependencyManifest.CheckRuntimeIdentifiers(context, ValidRuntimeIdentifierPlatformsForAssets,
                (rids, libraries) => Console.Error.WriteLine(Strings.NonPortableRuntimeIdentifierDetected, rids, libraries));
        }
        return 0;
    }
}

internal static partial class ItemUtilities
{
    internal static bool? GetBooleanMetadata(this ToolItem item, string name) =>
        bool.TryParse(item.GetMetadata(name), out bool result) ? result : null;

    internal static bool HasMetadataValue(this ToolItem item, string name) => item.GetMetadata(name).Length != 0;

    internal static bool HasMetadataValue(this ToolItem item, string name, string expectedValue) =>
        item.GetMetadata(name).Equals(expectedValue, StringComparison.OrdinalIgnoreCase);
}
