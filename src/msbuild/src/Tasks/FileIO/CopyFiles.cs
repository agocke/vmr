// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using Microsoft.Build.Framework;

#nullable enable

namespace Microsoft.Build.Tasks;

/// <summary>
/// Copies file contents between explicit, disjoint input and output paths.
/// </summary>
[MSBuildDeclaredIOTask(SandboxVersion = 1)]
[MSBuildMultiThreadableTask]
public sealed class CopyFiles : TaskExtension, IMultiThreadableTask
{
    public ITaskItem[] SourceFiles { get; set; } = [];
    public ITaskItem[] DestinationFiles { get; set; } = [];
    public ITaskItem[] DeclaredInputs { get; set; } = [];
    public ITaskItem[] DeclaredOutputs { get; set; } = [];

    public TaskEnvironment TaskEnvironment { get; set; } = TaskEnvironment.Fallback;

    public override bool Execute()
    {
        if (SourceFiles.Length != DestinationFiles.Length)
        {
            Log.LogErrorWithCodeFromResources("General.TwoVectorsMustHaveSameLength",
                SourceFiles.Length, DestinationFiles.Length, nameof(SourceFiles), nameof(DestinationFiles));
            return false;
        }

        string[] sources = GetPaths(SourceFiles);
        string[] destinations = GetPaths(DestinationFiles);
        string? invalid = DeclaredFileOperations.InvalidCopyParameter(sources, destinations,
            GetPaths(DeclaredInputs), GetPaths(DeclaredOutputs), FileUtilities.PathComparer);
        if (invalid is not null)
        {
            Log.LogErrorWithCodeFromResources("General.InvalidValue", invalid, nameof(CopyFiles));
            return false;
        }

        for (int i = 0; i < sources.Length; i++)
        {
            try
            {
                DeclaredFileOperations.Copy(TaskEnvironment.GetInputPath(sources[i]), TaskEnvironment.GetOutputPath(destinations[i]));
            }
            catch (Exception e) when (ExceptionHandling.IsIoRelatedException(e))
            {
                Log.LogErrorWithCodeFromResources("Copy.Error", sources[i], destinations[i], e.Message);
                return false;
            }
        }

        return true;
    }

    private string[] GetPaths(ITaskItem[] items) =>
        Array.ConvertAll(items, item => FileUtilities.NormalizePath(TaskEnvironment.GetAbsolutePath(item.ItemSpec)).Value);
}
