// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#nullable enable

using System.IO;
using System.Linq;
using GenBuild;

namespace Microsoft.DotNet.Arcade.Sdk;

public sealed partial class ReplaceTextFile : ITool
{
    public required ToolItem InputFile { get; init; }
    public required ToolItem OutputFile { get; init; }
    public required ToolItem[] Replacements { get; init; }
    public required string[] DeclaredInputs { get; init; }
    public required string[] DeclaredOutputs { get; init; }

    public int Execute()
    {
        var files = new DeclaredFiles(DeclaredInputs, DeclaredOutputs);
        string contents = Replace(File.ReadAllText(files.Input(InputFile.ItemSpec)),
            Replacements.Select(item => (item.ItemSpec, item.GetMetadata("Value"))));
        Write(files.Output(OutputFile.ItemSpec), contents);
        return 0;
    }
}

public sealed partial class RegexReplaceFile : ITool
{
    public required ToolItem InputFile { get; init; }
    public required ToolItem OutputFile { get; init; }
    public required string Pattern { get; init; }
    public required string Replacement { get; init; }
    public required string[] DeclaredInputs { get; init; }
    public required string[] DeclaredOutputs { get; init; }

    public int Execute()
    {
        var files = new DeclaredFiles(DeclaredInputs, DeclaredOutputs);
        Rewrite(files.Input(InputFile.ItemSpec), files.Output(OutputFile.ItemSpec), Pattern, Replacement);
        return 0;
    }
}

public sealed partial class GenerateResxSource : ITool
{
    public required string Language { get; init; }
    public required string ResourceFile { get; init; }
    public required string ResourceName { get; init; }
    public string? ResourceClassName { get; init; }
    public bool OmitGetResourceString { get; init; }
    public bool AsConstants { get; init; }
    public bool IncludeDefaultValues { get; init; }
    public bool EmitFormatMethods { get; init; }
    public required string OutputPath { get; init; }
    public required string[] DeclaredInputs { get; init; }
    public required string[] DeclaredOutputs { get; init; }

    public int Execute()
    {
        var files = new DeclaredFiles(DeclaredInputs, DeclaredOutputs);
        return Generate(files.Input(ResourceFile), files.Output(OutputPath), message => ToolLog.Error(message)) ? 0 : 1;
    }
}
