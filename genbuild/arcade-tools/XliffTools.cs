// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#nullable enable

global using XlfItem = GenBuild.ToolItem;

using System;
using System.IO;
using GenBuild;

namespace XliffTasks.Tasks;

public sealed partial class TranslateSource : ITool
{
    public required ToolItem XlfFile { get; init; }
    public required string[] DeclaredInputs { get; init; }
    public required string[] DeclaredOutputs { get; init; }

    public int Execute()
    {
        var files = new DeclaredFiles(DeclaredInputs, DeclaredOutputs);
        return XliffTool.Run(() =>
        {
            (string sourcePath, string translatedFullPath) = ReadMetadata();
            var translated = Translate(sourcePath, Path.GetFullPath, Path.GetFullPath, files.Input,
                (line, message) => ToolLog.Error(message, XlfFile.ItemSpec, line));

            // An action is its output's only writer, so it needs no temporary file for atomic replacement.
            using FileStream output = File.Create(files.Output(translatedFullPath));
            translated.Save(output);
        });
    }
}

public sealed partial class ValidateXlf : ITool
{
    public required ToolItem[] Sources { get; init; }
    public required string[] Languages { get; init; }
    public required string ValidationStamp { get; init; }
    public required string[] DeclaredInputs { get; init; }
    public required string[] DeclaredOutputs { get; init; }

    public int Execute()
    {
        var files = new DeclaredFiles(DeclaredInputs, DeclaredOutputs);
        return XliffTool.Run(() =>
        {
            XlfTask.UpdateSources(Sources, Languages, allowModification: false, Path.GetFullPath, files.Input,
                (_, _) => throw new InvalidOperationException("XLF validation does not modify XLF files."));
            WriteStamp(files.Output(ValidationStamp));
        });
    }
}

internal static class XliffTool
{
    /// <summary>Reports an expected XLF failure as the task does, attributed to its file.</summary>
    public static int Run(Action action)
    {
        try
        {
            action();
        }
        catch (BuildErrorException ex)
        {
            ToolLog.Error(ex.Message, ex.RelatedFile);
        }

        return 0;
    }
}
