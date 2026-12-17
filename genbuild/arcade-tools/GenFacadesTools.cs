// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using GenBuild;
using Microsoft.DotNet.Build.Tasks;

namespace Microsoft.DotNet.GenFacades;

public partial class ClearAssemblyReferenceVersions : ITool
{
    public required string Assembly { get; init; }
    public required string OutputAssembly { get; init; }
    public required string[] DeclaredInputs { get; init; }
    public required string[] DeclaredOutputs { get; init; }

    public int Execute()
    {
        var files = new DeclaredFiles(DeclaredInputs, DeclaredOutputs);
        if (!files.AreExactly([Assembly], [OutputAssembly]))
        {
            ToolLog.Error("Declared I/O requires exactly the input assembly and a different output assembly.");
            return 1;
        }

        byte[] contents = ReadCleared(files.Input(Assembly));
        File.WriteAllBytes(files.Output(OutputAssembly), contents);
        return 0;
    }
}

public partial class NotSupportedAssemblyGenerator : ITool
{
    public required ToolItem[] SourceFiles { get; init; }
    public required string Message { get; init; }
    public string? LangVersion { get; init; }
    public string? ApiExclusionListPath { get; init; }
    public required string RoslynAssembliesPath { get; init; }
    public required string[] DeclaredInputs { get; init; }
    public required string[] DeclaredOutputs { get; init; }

    public int Execute()
    {
        if (SourceFiles.Length == 0)
        {
            ToolLog.Error("There are no ref source files.");
            return 1;
        }

        IEnumerable<string> inputs = SourceFiles.Select(item => item.ItemSpec);
        if (!string.IsNullOrEmpty(ApiExclusionListPath))
        {
            inputs = inputs.Append(ApiExclusionListPath);
        }

        if (!GenFacadesTool.Validate(inputs, SourceFiles.Select(item => item.GetMetadata("OutputPath")),
            RoslynAssembliesPath, DeclaredInputs, DeclaredOutputs, out DeclaredFiles files))
        {
            return 1;
        }

        string[]? apiExclusions = null;
        if (!string.IsNullOrEmpty(ApiExclusionListPath) && File.Exists(files.Input(ApiExclusionListPath)))
        {
            apiExclusions = File.ReadAllLines(files.Input(ApiExclusionListPath));
        }

        foreach (ToolItem item in SourceFiles)
        {
            string sourceFile = files.Input(item.ItemSpec);
            if (!File.Exists(sourceFile))
            {
                ToolLog.Error($"File {item.ItemSpec} was not found.");
                continue;
            }

            GenerateNotSupportedAssemblyForSourceFile(sourceFile, files.Output(item.GetMetadata("OutputPath")), apiExclusions);
        }

        return 0;
    }

    private partial void LogError(string message) => ToolLog.Error(message);

    private partial void LogException(Exception exception) => ToolLog.Error(exception.Message);
}

public sealed class GenPartialFacadeSource : ITool
{
    public required ToolItem[] ReferencePaths { get; init; }
    public required string ReferenceAssembly { get; init; }
    public ToolItem[]? CompileFiles { get; init; }
    public string? DefineConstants { get; init; }
    public string? LangVersion { get; init; }
    public bool IgnoreMissingTypes { get; init; }
    public string[]? IgnoreMissingTypesList { get; init; }
    public string[]? OmitTypes { get; init; }
    public ToolItem[]? SeedTypePreferences { get; init; }
    public required string OutputSourcePath { get; init; }
    public required string RoslynAssembliesPath { get; init; }
    public required string[] DeclaredInputs { get; init; }
    public required string[] DeclaredOutputs { get; init; }

    public int Execute()
    {
        string[] inputs = [ReferenceAssembly, .. ReferencePaths.Concat(CompileFiles ?? []).Select(item => item.ItemSpec)];
        if (!GenFacadesTool.Validate(inputs, [OutputSourcePath], RoslynAssembliesPath, DeclaredInputs, DeclaredOutputs,
            out DeclaredFiles files))
        {
            return 1;
        }

        bool result = GenPartialFacadeSourceGenerator.ExecuteCore(
            ReferencePaths.Select(item => item.ItemSpec).ToArray(),
            ReferenceAssembly,
            CompileFiles?.Select(item => item.ItemSpec).ToArray(),
            DefineConstants,
            LangVersion,
            OutputSourcePath,
            IgnoreMissingTypes,
            IgnoreMissingTypesList,
            OmitTypes,
            SeedTypePreferences?.Select(item => (item.ItemSpec, item.GetMetadata("Aliases"))),
            new GeneratorEnvironment(Path.GetFullPath, files.Input, files.Output,
                message => ToolLog.Error(message), message => ToolLog.Warning(message)));
        return result ? 0 : 1;
    }
}

internal static class GenFacadesTool
{
    /// <summary>Requires the declarations to be exactly the generator's files and both Roslyn assemblies.</summary>
    public static bool Validate(IEnumerable<string> inputs, IEnumerable<string> outputs, string roslynAssembliesPath,
        string[] declaredInputs, string[] declaredOutputs, out DeclaredFiles files)
    {
        files = new DeclaredFiles(declaredInputs, declaredOutputs);
        string? error = RoslynDeclaredFiles.Validate(inputs, outputs, roslynAssembliesPath,
            declaredInputs, declaredOutputs, Path.GetFullPath, out _);
        if (error is not null)
        {
            ToolLog.Error(error);
            return false;
        }

        return true;
    }
}
