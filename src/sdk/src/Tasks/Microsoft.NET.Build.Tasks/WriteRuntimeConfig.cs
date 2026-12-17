// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json.Nodes;
#if !GENBUILD
using Microsoft.Build.Framework;
#endif
using NuGet.ProjectModel;

namespace Microsoft.NET.Build.Tasks;

#if !GENBUILD
/// <summary>
/// Writes runtime configuration from explicit metadata and declared JSON inputs.
/// </summary>
[MSBuildDeclaredIOTask(SandboxVersion = 1)]
[MSBuildMultiThreadableTask]
public sealed partial class WriteRuntimeConfig : GenerateRuntimeConfigurationFiles
{
    protected override void ExecuteCore()
    {
        if (!ValidateOptions())
        {
            return;
        }

        WriteDeclared(
            path => TaskEnvironment.GetAbsolutePath(path).Value,
            path => TaskEnvironment.GetInputPath(path).Value,
            path => LockFileCache.ReadLockFile(path, Log),
            (path, content) => WriteConfiguration(path, content, "\n"));
    }
}
#endif

public sealed partial class WriteRuntimeConfig
{
    public DepsItem[] DeclaredInputs { get; set; } = [];
    public DepsItem[] DeclaredOutputs { get; set; } = [];

    /// <param name="absolutePath">Maps a path to the absolute path that names it.</param>
    /// <param name="inputPath">Maps a declared input to the location from which to read it.</param>
    /// <param name="write">Writes a configuration document to the path that names it.</param>
    private void WriteDeclared(Func<string, string> absolutePath, Func<string, string> inputPath,
        Func<string, LockFile> readLockFile, Action<string, JsonObject> write)
    {
        if ((GenerateProbingPathsToRuntimeConfigDevFile || GenerateHotReloadRuntimeOptionsToRuntimeConfigDevFile) &&
            string.IsNullOrEmpty(RuntimeConfigDevPath))
        {
            throw new BuildErrorException(Strings.UnsupportedRuntimeConfigParameter, nameof(RuntimeConfigDevPath), RuntimeConfigDevPath ?? string.Empty);
        }

        var lockFile = readLockFile(Input(AssetsFilePath));
        var builder = new RuntimeConfiguration(this, () =>
            string.IsNullOrEmpty(UserRuntimeConfig) ? null : RuntimeConfiguration.ReadUserRuntimeOptionsFile(Input(UserRuntimeConfig)));
        var configurations = builder.Create(lockFile).ToArray();
        var outputs = new HashSet<string>(configurations.Select(configuration => absolutePath(configuration.Path)), PathComparer);
        if (outputs.Count != configurations.Length || DeclaredOutputs.Length != outputs.Count ||
            !outputs.SetEquals(DeclaredOutputs.Select(item => absolutePath(item.ItemSpec))))
        {
            throw new BuildErrorException(Strings.UnsupportedRuntimeConfigParameter, nameof(DeclaredOutputs), string.Join(";", DeclaredOutputs.Select(item => item.ItemSpec)));
        }

        foreach (var configuration in configurations)
        {
            RuntimeConfiguration.NormalizeProbingPaths(configuration.Content);
        }

        foreach (var configuration in configurations)
        {
            write(configuration.Path, configuration.Content);
        }

        string Input(string? path)
        {
            if (string.IsNullOrEmpty(path))
            {
                throw new BuildErrorException(Strings.UnsupportedRuntimeConfigParameter, nameof(DeclaredInputs), path ?? string.Empty);
            }

            string logicalPath = absolutePath(path);
            if (!DeclaredInputs.Any(item => PathComparer.Equals(absolutePath(item.ItemSpec), logicalPath)))
            {
                throw new BuildErrorException(Strings.UndeclaredRuntimeConfigInput, logicalPath);
            }

            return inputPath(path);
        }
    }

    private static StringComparer PathComparer => Path.DirectorySeparatorChar == '\\' ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
}
