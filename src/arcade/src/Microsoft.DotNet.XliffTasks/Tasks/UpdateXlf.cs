// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Microsoft.Build.Framework;
using System.IO;

namespace XliffTasks.Tasks;

[MSBuildMultiThreadableTask]
public sealed class UpdateXlf : XlfTask
{
    [Required]
    public ITaskItem[] Sources { get; set; }

    [Required]
    public string[] Languages { get; set; }

    [Required]
    public bool AllowModification { get; set; }

    protected override void ExecuteCore()
    {
        if (TaskEnvironment.IsSandboxed)
        {
            Log.LogError("UpdateXlf is not supported in sandboxed execution because it modifies XLF files in place.");
            return;
        }

        UpdateSources(Sources, Languages, AllowModification, TaskEnvironment);
    }

    internal static void UpdateSources(
        ITaskItem[] sources, string[] languages, bool allowModification,
        TaskEnvironment taskEnvironment)
    {
        if (allowModification && taskEnvironment.IsSandboxed)
        {
            throw new BuildErrorException("UpdateXlf cannot modify source XLF files in place during sandboxed execution.");
        }

        XlfTask.UpdateSources(sources, languages, allowModification,
            path => taskEnvironment.GetAbsolutePath(path),
            path => taskEnvironment.GetInputPath(path),
            (xlfPath, xlfDocument) =>
            {
                Directory.CreateDirectory(taskEnvironment.GetExecutionDirectory(
                    Path.GetDirectoryName(taskEnvironment.GetAbsolutePath(xlfPath))));
                xlfDocument.Save(new FileInfo(taskEnvironment.GetOutputPath(xlfPath)));
            });
    }
}
