// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#nullable enable

using System.IO;
using GenBuild;

namespace Microsoft.DotNet.Build.Tasks.Templating;

public partial class GenerateFileFromTemplate : ITool
{
    public required string TemplateFile { get; init; }
    public required string OutputPath { get; init; }
    public required string[] Properties { get; init; }
    public bool SkipUnchanged { get; init; }
    public required string[] DeclaredInputs { get; init; }
    public required string[] DeclaredOutputs { get; init; }

    public int Execute()
    {
        // As in the task, forward slashes let either separator name the output on every platform.
        string outputPath = OutputPath.Replace('\\', '/');
        var files = new DeclaredFiles(DeclaredInputs, DeclaredOutputs);
        if (!files.AreExactly([TemplateFile], [outputPath]))
        {
            ToolLog.Error("Declared I/O must contain exactly TemplateFile and OutputPath.");
            return 1;
        }

        string templateFile = files.Input(TemplateFile);
        string output = files.Output(outputPath);
        if (!File.Exists(templateFile))
        {
            ToolLog.Error($"File {TemplateFile} does not exist");
            return 1;
        }

        byte[] resultBytes = Render(templateFile);
        if (SkipUnchanged && FileContentsMatch(output, resultBytes))
        {
            ToolLog.Message($"Skipping unchanged file {output}");
            return 0;
        }

        File.WriteAllBytes(output, resultBytes);
        return 0;
    }

    private partial void LogTemplateWarning(int line, string message) => ToolLog.Warning(message, TemplateFile, line);

    private partial void LogPropertyWarning(string message) => ToolLog.Warning(message);
}
