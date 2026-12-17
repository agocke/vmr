// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

global using RuntimeConfigParameters = Microsoft.NET.Build.Tasks.WriteRuntimeConfig;

using GenBuild;

namespace Microsoft.NET.Build.Tasks;

public sealed partial class WriteRuntimeConfig : ITool
{
    public string? AssetsFilePath { get; init; }
    public required string TargetFramework { get; init; }
    public required string TargetFrameworkMoniker { get; init; }
    public required string RuntimeConfigPath { get; init; }
    public string? RuntimeConfigDevPath { get; init; }
    public string? RuntimeIdentifier { get; init; }
    public string? PlatformLibraryName { get; init; }
    public ToolItem[]? RuntimeFrameworks { get; init; }
    public string? RollForward { get; init; }
    public string? UserRuntimeConfig { get; init; }
    public ToolItem[]? HostConfigurationOptions { get; init; }
    public ToolItem[]? AdditionalProbingPaths { get; init; }
    public bool IsSelfContained { get; init; }
    public bool WriteAdditionalProbingPathsToMainConfig { get; init; }
    public bool WriteIncludedFrameworks { get; init; }
    public bool GenerateProbingPathsToRuntimeConfigDevFile { get; init; }
    public bool GenerateHotReloadRuntimeOptionsToRuntimeConfigDevFile { get; init; }
    public bool AlwaysIncludeCoreFramework { get; init; }

    public int Execute()
    {
        if (!RuntimeConfiguration.ValidateOptions(this,
            (format, args) => ToolLog.Warning(string.Format(format, args)),
            (format, args) => ToolLog.Error(string.Format(format, args))))
        {
            return 1;
        }

        WriteDeclared(Path.GetFullPath, Path.GetFullPath,
            path => LockFileReader.Read(path, message => Console.Error.WriteLine(message.Message)),
            (path, content) =>
            {
                string output = Path.GetFullPath(path);
                Directory.CreateDirectory(Path.GetDirectoryName(output)!);
                RuntimeConfiguration.Write(output, content, "\n");
            });
        return 0;
    }
}
