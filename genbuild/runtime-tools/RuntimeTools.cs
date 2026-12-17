// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#nullable enable

using System.Linq;
using GenBuild;

namespace ILLink.Tasks;

public partial class CombineLinkerXmlFiles : ITool
{
    public required ToolItem[] LinkerXmlFiles { get; init; }
    public required string CombinedLinkerXmlFile { get; init; }
    public required string[] DeclaredInputs { get; init; }
    public required string[] DeclaredOutputs { get; init; }

    public int Execute()
    {
        var files = new DeclaredFiles(DeclaredInputs, DeclaredOutputs);
        Combine(LinkerXmlFiles.Select(item => files.Input(item.ItemSpec)), () => files.Output(CombinedLinkerXmlFile));
        return 0;
    }
}

public partial class CreateRuntimeRootILLinkDescriptorFile : ITool
{
    public required ToolItem NamespaceFilePath { get; init; }
    public required ToolItem MscorlibFilePath { get; init; }
    public required ToolItem CortypeFilePath { get; init; }
    public required ToolItem RexcepFilePath { get; init; }
    public required ToolItem ILLinkTrimXmlFilePath { get; init; }
    public ToolItem[]? DefineConstants { get; init; }
    public required ToolItem RuntimeRootDescriptorFilePath { get; init; }
    public required string[] DeclaredInputs { get; init; }
    public required string[] DeclaredOutputs { get; init; }

    public int Execute()
    {
        var files = new DeclaredFiles(DeclaredInputs, DeclaredOutputs);
        return Generate(files.Input, files.Output) ? 0 : 1;
    }

    private partial void LogError(string message) => ToolLog.Error(message);
}
