// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using Microsoft.Build.Framework;
using Microsoft.Build.Shared;

namespace Microsoft.Build.ActionTaskHost;

internal static class Program
{
    private static int Main(string[] args)
    {
        if (args is ["--request" or "--shutdown", ..])
        {
            return TaskClient.Run(args);
        }

        string? materializeRoot = null;
        bool cleanTrees = false;
        bool directPublication = false;
        string invocationFile;
        if (args is ["--invocation" or "--write-dyndep" or "--materialize-tree", .., "--direct-publication"])
        {
            directPublication = true;
            args = args[..^1];
        }

        if (args is ["--worker", string pipe, string assembly])
        {
            TaskWorker.RunAsync(pipe, assembly).GetAwaiter().GetResult();
            return 0;
        }

        if (args is ["--invocation" or "--write-dyndep", string file])
        {
            invocationFile = file;
        }
        else if (args is ["--materialize-tree", string treeFile, string root])
        {
            invocationFile = treeFile;
            materializeRoot = root;
        }
        else if (args is ["--clean-trees", string firstFile, ..])
        {
            invocationFile = firstFile;
            cleanTrees = true;
        }
        else
        {
            Console.Error.WriteLine(HostResources.Format("Usage"));
            return 1;
        }

        try
        {
            if (cleanTrees)
            {
                List<Action> cleanup = [];
                for (int i = 1; i < args.Length; i++)
                {
                    invocationFile = args[i];
                    foreach (GeneratedSourceTree tree in GeneratedSourceTree.Read(TaskInvocation.Read(invocationFile)))
                    {
                        cleanup.Add(tree.PrepareCleanup());
                    }
                }

                foreach (Action clean in cleanup)
                {
                    clean();
                }

                return 0;
            }

            TaskInvocation invocation = TaskInvocation.Read(invocationFile);
            invocation.DirectPublication = directPublication;
            if (materializeRoot is not null || args[0] == "--write-dyndep")
            {
                GeneratedSourceTree[] trees = GeneratedSourceTree.Read(invocation);
                if (trees.Length != 1 || (materializeRoot is not null && !FileUtilities.PathsEqual(trees[0].Root, materializeRoot)))
                {
                    throw new InvalidDataException(HostResources.Format("InvalidGeneratedTree", materializeRoot));
                }
                if (materializeRoot is null)
                {
                    trees[0].WriteDyndep(direct: directPublication);
                }
                else
                {
                    trees[0].Materialize(directPublication);
                }
                return 0;
            }

            ActionExecution.Prepare(invocation);
            return Execute(invocation, LoadAssembly(invocation.TaskAssembly)) ? 0 : 1;
        }
        catch (Exception ex) when (!ExceptionHandling.IsCriticalException(ex))
        {
            Console.Error.WriteLine(HostResources.Format("InvocationFailed", invocationFile, ex));
            return 1;
        }
    }

    internal static Assembly LoadAssembly(string path)
        => new TaskAssemblyLoadContext(path).LoadFromAssemblyPath(path);

    internal static bool Execute(TaskInvocation invocation, Assembly assembly, Action<string?, bool>? report = null,
        CancellationToken cancellationToken = default)
    {
        bool persistent = report is not null;
        Type taskType = assembly.GetType(invocation.TaskType, throwOnError: false, ignoreCase: true)
            ?? ResolveTaskType(assembly, invocation.TaskType);
        if (!typeof(ITask).IsAssignableFrom(taskType) || taskType.IsAbstract || !taskType.IsPublic)
        {
            throw new InvalidDataException(HostResources.Format("InvalidTaskType", invocation.TaskType));
        }

        ActionExecution.ValidateTaskAttributes(taskType, persistent);
        TaskEnvironment environment = TaskEnvironment.CreateWithProjectDirectoryAndEnvironment(invocation.WorkingDirectory, invocation.Environment);
        try
        {
            ConstructorInfo? constructor = taskType.GetConstructor([typeof(TaskEnvironment)]);
            ITask task = (ITask)(constructor is not null
                ? constructor.Invoke([environment])
                : Activator.CreateInstance(taskType)!);
            using IDisposable? disposable = task as IDisposable;
            ActionBuildEngine engine = ActionExecution.Initialize(task, invocation, environment, report);
            Dictionary<string, object> parameters = TaskParameterBinder.Bind(task, invocation);
            IReadOnlyList<string> outputs = ActionExecution.ValidateFootprint(taskType, parameters, invocation.WorkingDirectory);
            GeneratedSourceTree[] trees = GeneratedSourceTree.Read(taskType, parameters);

            void Publish()
            {
                foreach (GeneratedSourceTree tree in trees)
                {
                    tree.WriteDyndep(environment, direct: persistent);
                }
            }

            return persistent
                ? ActionExecution.ExecutePersistent(task, engine, outputs, invocation, Publish, cancellationToken)
                : ActionExecution.Execute(task, engine, outputs, invocation, parameters, Publish);
        }
        finally
        {
            environment.Dispose();
        }
    }

    private static Type ResolveTaskType(Assembly assembly, string name)
    {
        Type? match = null;
        foreach (Type type in assembly.GetExportedTypes())
        {
            if (!typeof(ITask).IsAssignableFrom(type) || type.IsAbstract ||
                !(type.FullName!.EndsWith("." + name, StringComparison.OrdinalIgnoreCase) ||
                  type.FullName.EndsWith("+" + name, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            if (match is not null)
            {
                throw new InvalidDataException(HostResources.Format("InvalidTaskType", name));
            }

            match = type;
        }

        return match ?? throw new InvalidDataException(HostResources.Format("InvalidTaskType", name));
    }
}
