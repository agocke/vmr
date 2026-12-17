// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;

namespace ILLink.Tasks;

/// <summary>
/// Formats the declared-I/O ILLink response file for <c>DeclaredExec</c> without running the linker.
/// </summary>
/// <remarks>
/// The invocation declares no files itself (<c>DeclaredInputs=""</c>), so it runs during graph
/// construction. The linker's footprint arrives as <see cref="ExplicitInputs"/> and
/// <see cref="ExplicitOutputs"/>, which the response file passes to illink.
/// </remarks>
[MSBuildDeclaredIOTask]
[MSBuildMultiThreadableTask]
public sealed partial class FormatILLink : Task, IMultiThreadableTask
{
    public TaskEnvironment TaskEnvironment { get; set; }

    [Required]
    public string ILLinkPath
    {
        get => _illinkPath;
        set => _illinkPath = value;
    }

    [Required]
    public ITaskItem[] ExplicitInputs { get; set; }

    [Required]
    public ITaskItem[] ExplicitOutputs { get; set; }

    [Output]
    public string ResponseFileCommands { get; private set; } = "";

    public override bool Execute()
    {
        if (TaskEnvironment.IsSandboxed || string.IsNullOrEmpty(DotNetHostPath) ||
            HostObject is not null || DependenciesFileFormat is not null)
        {
            throw new ArgumentException("ILLink requires an explicit host, declared files and no execution overrides.");
        }

        DeclaredInputs = ExplicitInputs;
        DeclaredOutputs = ExplicitOutputs;
        ResponseFileCommands = FormatResponseFileCommands();
        return true;
    }
}
