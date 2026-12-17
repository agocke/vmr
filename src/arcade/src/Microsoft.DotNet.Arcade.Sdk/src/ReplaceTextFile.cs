// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
#if !GENBUILD
using System.Linq;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;
#endif

namespace Microsoft.DotNet.Arcade.Sdk;

#if !GENBUILD
[MSBuildDeclaredIOTask(SandboxVersion = 1)]
public sealed partial class ReplaceTextFile : Task, IMultiThreadableTask
{
    /// <summary>Injected by MSBuild so paths resolve against the project directory in multithreaded builds.</summary>
    public TaskEnvironment TaskEnvironment { get; set; } = TaskEnvironment.Fallback;

    [Required]
    public ITaskItem InputFile { get; set; } = null!;

    [Required]
    public ITaskItem OutputFile { get; set; } = null!;

    [Required]
    public ITaskItem[] Replacements { get; set; } = [];

    public ITaskItem[] DeclaredInputs { get; set; } = [];

    public ITaskItem[] DeclaredOutputs { get; set; } = [];

    public override bool Execute()
    {
        AbsolutePath inputPath = TaskEnvironment.GetInputPath(InputFile.ItemSpec);
        AbsolutePath outputPath = TaskEnvironment.GetOutputPath(OutputFile.ItemSpec);
        string logicalInputPath = TaskEnvironment.GetAbsolutePath(InputFile.ItemSpec).GetCanonicalForm();
        string logicalOutputPath = TaskEnvironment.GetAbsolutePath(OutputFile.ItemSpec).GetCanonicalForm();
        if (TaskEnvironment.IsSandboxed && SamePath(logicalInputPath, logicalOutputPath))
        {
            Log.LogError("Sandboxed file replacement requires distinct input and output paths.");
            return false;
        }

        string contents = Replace(File.ReadAllText(inputPath),
            Replacements.Select(item => (item.ItemSpec, item.GetMetadata("Value"))));
        Directory.CreateDirectory(TaskEnvironment.GetExecutionDirectory(Path.GetDirectoryName(logicalOutputPath)!));
        Write(outputPath, contents);
        return true;
    }
}
#endif

public sealed partial class ReplaceTextFile
{
    internal static bool SamePath(string left, string right) =>
        string.Equals(left, right, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    internal static string Replace(string contents, IEnumerable<(string OldValue, string NewValue)> replacements)
    {
        foreach ((string oldValue, string newValue) in replacements)
        {
            contents = contents.Replace(oldValue, newValue);
        }

        // Preserve the legacy WriteLinesToFile conversion, including whitespace and the
        // MSBuild item-spec normalization of path separators.
        contents = contents.Trim();
        return Path.DirectorySeparatorChar == '\\' ? contents : contents.Replace('\\', '/');
    }

    internal static void Write(string path, string contents) =>
        File.WriteAllText(path, contents.Length == 0 ? "" : contents + Environment.NewLine, new UTF8Encoding(false, true));
}
