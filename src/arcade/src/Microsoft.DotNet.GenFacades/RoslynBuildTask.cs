// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#if !GENBUILD
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;
#endif
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;

namespace Microsoft.DotNet.Build.Tasks;

#if !GENBUILD
public abstract partial class RoslynBuildTask : Task, IMultiThreadableTask
{
    /// <summary>Injected by MSBuild so paths resolve against the project directory in multithreaded builds.</summary>
    public TaskEnvironment TaskEnvironment { get; set; } = TaskEnvironment.Fallback;

    [Required]
    public string RoslynAssembliesPath { get; set; }

    public ITaskItem[] DeclaredInputs { get; set; }

    public ITaskItem[] DeclaredOutputs { get; set; }

    public override bool Execute()
    {
        AssemblyLoadContext currentContext = AssemblyLoadContext.GetLoadContext(Assembly.GetExecutingAssembly())!;
        currentContext.Resolving += ResolverForRoslyn;
        try
        {
            return ExecuteCore();
        }
        finally
        {
            currentContext.Resolving -= ResolverForRoslyn;
        }
    }

    public abstract bool ExecuteCore();

    protected bool ValidateDeclaredFiles(IEnumerable<string> inputs, IEnumerable<string> outputs)
    {
        if (DeclaredInputs is null && DeclaredOutputs is null)
        {
            return true;
        }

        string error = RoslynDeclaredFiles.Validate(inputs, outputs, RoslynAssembliesPath,
            DeclaredInputs?.Select(item => item.ItemSpec).ToArray(), DeclaredOutputs?.Select(item => item.ItemSpec).ToArray(),
            path => TaskEnvironment.GetAbsolutePath(path).GetCanonicalForm().Value, out IReadOnlyCollection<string> expectedOutputs);
        if (error is not null)
        {
            Log.LogError(error);
            return false;
        }

        foreach (string output in expectedOutputs)
        {
            Directory.CreateDirectory(TaskEnvironment.GetExecutionDirectory(Path.GetDirectoryName(output)));
        }

        return true;
    }

    private Assembly ResolverForRoslyn(AssemblyLoadContext context, AssemblyName assemblyName)
    {
        return LoadRoslyn(assemblyName, path => context.LoadFromAssemblyPath(path));
    }

    private Assembly LoadRoslyn(AssemblyName name, Func<string, Assembly> loadFromPath)
    {
        const string codeAnalysisName = "Microsoft.CodeAnalysis";
        const string codeAnalysisCsharpName = "Microsoft.CodeAnalysis.CSharp";
        if (name.Name == codeAnalysisName || name.Name == codeAnalysisCsharpName)
        {
            string assemblyPath = TaskEnvironment.GetInputPath(
                Path.Combine(RoslynAssembliesPath!, $"{name.Name}.dll"));
            Assembly asm = loadFromPath(assemblyPath);
            Version resolvedVersion = asm.GetName().Version;
            if (resolvedVersion < name.Version)
            {
                throw new Exception($"The minimum version required of Roslyn is '{name.Version}' and you are using '{resolvedVersion}' version of the Roslyn. You can update the sdk to get the latest version.");
            }

            // Being extra defensive but we want to avoid that we accidentally load two different versions of either
            // of the roslyn assemblies from a different location, so let's load them both on the first request.
            Assembly _ = name.Name == codeAnalysisName ?
                loadFromPath(TaskEnvironment.GetInputPath(Path.Combine(RoslynAssembliesPath!, $"{codeAnalysisCsharpName}.dll"))) :
                loadFromPath(TaskEnvironment.GetInputPath(Path.Combine(RoslynAssembliesPath!, $"{codeAnalysisName}.dll")));

            return asm;
        }

        return null;
    }
}
#endif

/// <summary>Checks that declared I/O names exactly the files a Roslyn-based generator reads and writes.</summary>
internal static class RoslynDeclaredFiles
{
    /// <returns>Why the declarations differ from the expected files, or <see langword="null"/>.</returns>
    internal static string Validate(IEnumerable<string> inputs, IEnumerable<string> outputs, string roslynAssembliesPath,
        string[] declaredInputs, string[] declaredOutputs, Func<string, string> logicalPath,
        out IReadOnlyCollection<string> expectedOutputs)
    {
        StringComparer comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var expectedInputs = new HashSet<string>(inputs.Select(logicalPath), comparer)
        {
            logicalPath(Path.Combine(roslynAssembliesPath, "Microsoft.CodeAnalysis.dll")),
            logicalPath(Path.Combine(roslynAssembliesPath, "Microsoft.CodeAnalysis.CSharp.dll")),
        };
        var outputSet = new HashSet<string>(outputs.Select(logicalPath), comparer);
        expectedOutputs = outputSet;
        if (declaredInputs is null || !expectedInputs.SetEquals(declaredInputs.Select(logicalPath)))
        {
            return "DeclaredInputs must contain exactly the source inputs and both Roslyn assemblies.";
        }

        if (declaredOutputs is null || declaredOutputs.Length != outputSet.Count
            || !outputSet.SetEquals(declaredOutputs.Select(logicalPath)))
        {
            return "DeclaredOutputs must contain exactly the generated source paths.";
        }

        return null;
    }
}
