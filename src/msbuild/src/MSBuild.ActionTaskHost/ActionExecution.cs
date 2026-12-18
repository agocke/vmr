// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Threading;
using Microsoft.Build.Framework;
using Microsoft.Build.Shared;
using Microsoft.Build.Utilities;

namespace Microsoft.Build.ActionTaskHost;

internal static class ActionExecution
{
    internal static void Prepare(TaskInvocation invocation, string? scratch = null)
    {
        const string stagingRootVariable = "MSBUILD_ACTION_STAGING_ROOT";
        const string brokerLauncherVariable = "MSBUILD_ACTION_BROKER_LAUNCHER";
        const string brokerSocketVariable = "MSBUILD_ACTION_BROKER_SOCKET";
        foreach (string variable in new[] { stagingRootVariable, brokerLauncherVariable, brokerSocketVariable })
        {
            if (invocation.Environment.ContainsKey(variable))
            {
                throw new InvalidDataException("Launcher control variables cannot be captured as task environment.");
            }
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(invocation.TaskType);
        RequireAbsolutePath(invocation.TaskAssembly);
        RequireAbsolutePath(invocation.WorkingDirectory);
        if (invocation.LineNumber < 0 || invocation.ColumnNumber < 0)
        {
            throw new InvalidDataException(HostResources.Format("InvalidSourceLocation"));
        }

        foreach (KeyValuePair<string, string> variable in invocation.Environment)
        {
            if (variable.Value is null)
            {
                throw new InvalidDataException(HostResources.Format("InvalidEnvironmentValue", variable.Key));
            }
        }

        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
        if (scratch is not null)
        {
            // A worker serves concurrent requests. Only the task's private environment may change.
            if (!Directory.Exists(invocation.WorkingDirectory))
            {
                throw new DirectoryNotFoundException(invocation.WorkingDirectory);
            }

            invocation.Environment["TMPDIR"] = invocation.Environment["TEMP"] = invocation.Environment["TMP"] = scratch;
            return;
        }

        invocation.StagingRoot = Environment.GetEnvironmentVariable(stagingRootVariable);
        string? executorTemporary = invocation.DirectPublication ? Environment.GetEnvironmentVariable("TMPDIR") : null;
        string? brokerLauncher = Environment.GetEnvironmentVariable(brokerLauncherVariable);
        string? brokerSocket = Environment.GetEnvironmentVariable(brokerSocketVariable);
        if (brokerLauncher is not null || brokerSocket is not null)
        {
            if (invocation.StagingRoot is null || string.IsNullOrEmpty(brokerLauncher) ||
                string.IsNullOrEmpty(brokerSocket) || brokerSocket[0] != '@')
            {
                throw new InvalidDataException("An action launch broker requires a staging root, launcher and abstract socket.");
            }

            RequireAbsolutePath(brokerLauncher);
            invocation.ProcessLaunchBroker = (brokerLauncher, brokerSocket);
        }

        Directory.SetCurrentDirectory(invocation.WorkingDirectory);
        foreach (DictionaryEntry variable in Environment.GetEnvironmentVariables())
        {
            Environment.SetEnvironmentVariable((string)variable.Key, null);
        }

        foreach (KeyValuePair<string, string> variable in invocation.Environment)
        {
            Environment.SetEnvironmentVariable(variable.Key, variable.Value);
        }

        string? temporary = invocation.StagingRoot;
        if (temporary is null && !string.IsNullOrEmpty(executorTemporary) && Path.IsPathFullyQualified(executorTemporary))
        {
            // Host-owned staging belongs in the executor's private temporary directory, if it supplies one.
            temporary = executorTemporary;
        }

        if (temporary is not null)
        {
            // Runtime/task initialization can use temporary files before staging is installed.
            foreach (string variable in new[] { "TMPDIR", "TMP", "TEMP" })
            {
                Environment.SetEnvironmentVariable(variable, temporary);
            }
        }
    }

    internal static ActionBuildEngine Initialize(ITask task, TaskInvocation invocation, TaskEnvironment environment, Action<string?, bool>? report)
    {
        ActionBuildEngine engine = new(invocation, report);
        task.BuildEngine = engine;
        if (task is IMultiThreadableTask multiThreadableTask)
        {
            multiThreadableTask.TaskEnvironment = environment;
            multiThreadableTask.TaskEnvironment.ProcessLaunchBroker = invocation.ProcessLaunchBroker;
        }

        return engine;
    }

    internal static bool Execute(ITask task, ActionBuildEngine engine, IReadOnlyList<string> outputs,
        TaskInvocation invocation, Dictionary<string, object> parameters, Action? publish = null)
    {
        if (task is not IMultiThreadableTask isolatedTask)
        {
            throw new NotSupportedException(HostResources.Format("UnsupportedSandboxContract", invocation.TaskType));
        }

        TaskEnvironment environment = isolatedTask.TaskEnvironment;
        FileStagingContext staging = new(environment, invocation.StagingRoot);
        string previousDirectory = Environment.CurrentDirectory;
        string[] temporaryVariables = ["TMPDIR", "TMP", "TEMP"];
        string?[] previousTemporaryValues = new string?[temporaryVariables.Length];
        for (int i = 0; i < temporaryVariables.Length; i++)
        {
            previousTemporaryValues[i] = environment.GetEnvironmentVariable(temporaryVariables[i]);
        }

        try
        {
            staging.Prepare((ITaskItem[])parameters["DeclaredInputs"], (ITaskItem[])parameters["DeclaredOutputs"]);
            environment.SetFilePathResolvers(path => staging.MapFile(path, input: true),
                path => staging.MapFile(path, input: false), staging.WorkingDirectory, staging.MapDirectory);
            Directory.SetCurrentDirectory(staging.WorkingDirectory);
            foreach (string variable in temporaryVariables)
            {
                environment.SetEnvironmentVariable(variable, staging.Scratch);
                Environment.SetEnvironmentVariable(variable, staging.Scratch);
            }

            if (!RunTask(task, engine, invocation))
            {
                return false;
            }

            publish?.Invoke();
            staging.Publish(invocation.DirectPublication);
            Directory.SetCurrentDirectory(previousDirectory);
            foreach (string output in outputs)
            {
                RequireRegularFile(output);
            }

            return true;
        }
        finally
        {
            environment.SetFilePathResolvers(null, null, null);
            Directory.SetCurrentDirectory(previousDirectory);
            for (int i = 0; i < temporaryVariables.Length; i++)
            {
                environment.SetEnvironmentVariable(temporaryVariables[i], previousTemporaryValues[i]);
                Environment.SetEnvironmentVariable(temporaryVariables[i], previousTemporaryValues[i]);
            }

            if (invocation.ProcessLaunchBroker is null)
            {
                staging.Cleanup();
            }
        }
    }

    private static bool RunTask(ITask task, ActionBuildEngine engine, TaskInvocation invocation)
    {
        bool success = task.Execute();
        if (!success && !engine.HasLoggedErrors)
        {
            engine.Write(HostResources.Format("TaskFailed", invocation.TaskType), error: true);
        }

        return success && !engine.HasLoggedErrors;
    }

    internal static bool ExecutePersistent(ITask task, ActionBuildEngine engine, IReadOnlyList<string> outputs,
        TaskInvocation invocation, Action publish, CancellationToken cancellationToken)
    {
        // The worker writes logical paths, without staging inputs. Move old outputs aside so
        // they cannot satisfy a missing write and can be restored after a failed Ninja action.
        List<(string Path, string? Previous)> prepared = new(outputs.Count);
        bool committed = false;
        try
        {
            foreach (string path in outputs)
            {
                FileStagingContext.RejectLinks(path, "/");
                string parent = Path.GetDirectoryName(path)!;
                Directory.CreateDirectory(parent);
                string? previous = null;
                if (File.Exists(path))
                {
                    previous = Path.Combine(parent, Path.GetRandomFileName());
                    File.Move(path, previous);
                }

                prepared.Add((path, previous));
            }

            using CancellationTokenRegistration registration = task is ICancelableTask cancelable
                ? cancellationToken.Register(cancelable.Cancel) : default;
            cancellationToken.ThrowIfCancellationRequested();
            if (!RunTask(task, engine, invocation))
            {
                return false;
            }

            cancellationToken.ThrowIfCancellationRequested();
            publish();
            foreach (string path in outputs)
            {
                FileStagingContext.RejectLinks(path, "/");
                RequireRegularFile(path);
            }

            cancellationToken.ThrowIfCancellationRequested();
            committed = true;
            return true;
        }
        finally
        {
            List<Exception>? errors = null;
            foreach ((string path, string? previous) in prepared)
            {
                try
                {
                    if (committed)
                    {
                        if (previous is not null)
                        {
                            File.Delete(previous);
                        }
                    }
                    else
                    {
                        if (Directory.Exists(path))
                        {
                            Directory.Delete(path);
                        }

                        if (previous is not null)
                        {
                            File.Move(previous, path, overwrite: true);
                        }
                        else
                        {
                            File.Delete(path);
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // One invalid output must not prevent restoring the other files.
                    (errors ??= []).Add(ex);
                }
            }

            if (errors is not null)
            {
                throw new AggregateException(errors);
            }
        }
    }

    internal static void ValidateTaskAttributes(Type type, bool persistent)
    {
        bool declaredIO = false;
        bool stagedIO = false;
        bool multiThreadable = false;
        foreach (CustomAttributeData attribute in type.GetCustomAttributesData())
        {
            string? name = attribute.AttributeType.FullName;
            multiThreadable |= name == typeof(MSBuildMultiThreadableTaskAttribute).FullName;
            if (name == typeof(MSBuildDeclaredIOTaskAttribute).FullName)
            {
                declaredIO = true;
                foreach (CustomAttributeNamedArgument argument in attribute.NamedArguments)
                {
                    if (argument.MemberName == nameof(MSBuildDeclaredIOTaskAttribute.SandboxVersion))
                    {
                        stagedIO = argument.TypedValue.Value is 1;
                    }
                }
            }

            if (name is "Microsoft.Build.Framework.LoadInSeparateAppDomainAttribute" or "Microsoft.Build.Framework.RunInSTAAttribute")
            {
                throw new NotSupportedException(HostResources.Format("UnsupportedTaskHosting", type.FullName, name));
            }
        }

        if (!declaredIO)
        {
            throw new InvalidDataException(HostResources.Format("MissingContract", type.FullName));
        }

        if (persistent && (!multiThreadable || !typeof(IMultiThreadableTask).IsAssignableFrom(type)))
        {
            throw new NotSupportedException(HostResources.Format("UnsupportedWorkerContract", type.FullName));
        }

        if (!persistent && (!stagedIO || !typeof(IMultiThreadableTask).IsAssignableFrom(type)))
        {
            throw new NotSupportedException(HostResources.Format("UnsupportedSandboxContract", type.FullName));
        }
    }

    internal static IReadOnlyList<string> ValidateFootprint(Type taskType, Dictionary<string, object> parameters, string workingDirectory)
    {
        if (!parameters.TryGetValue("DeclaredInputs", out object? inputValue) || inputValue is not ITaskItem[] inputs ||
            !parameters.TryGetValue("DeclaredOutputs", out object? outputValue) || outputValue is not ITaskItem[] outputs)
        {
            throw new InvalidDataException(HostResources.Format("MissingDeclarations", taskType.FullName));
        }

        if (outputs.Length == 0)
        {
            throw new NotSupportedException(HostResources.Format("PersistentOutputRequired", taskType.FullName));
        }

        List<string> outputPaths = new(outputs.Length);
        foreach (ITaskItem output in outputs)
        {
            string path = ResolveDeclaredPath(output, workingDirectory);
            foreach (string existing in outputPaths)
            {
                if (PathsConflict(path, existing))
                {
                    throw new InvalidDataException(HostResources.Format("ConflictingPath", path));
                }
            }

            if (Directory.Exists(path))
            {
                throw new NotSupportedException(HostResources.Format("RegularFileRequired", path));
            }

            outputPaths.Add(path);
        }

        foreach (ITaskItem input in inputs)
        {
            string path = ResolveDeclaredPath(input, workingDirectory);
            RequireRegularFile(path);
            foreach (string output in outputPaths)
            {
                if (PathsConflict(path, output))
                {
                    throw new NotSupportedException(HostResources.Format("ConflictingPath", path));
                }
            }
        }

        return outputPaths;
    }

    private static bool PathsConflict(string first, string second)
        => FileUtilities.PathsEqual(first, second)
            || first.StartsWith(Path.TrimEndingDirectorySeparator(second) + Path.DirectorySeparatorChar, FileUtilities.PathComparison)
            || second.StartsWith(Path.TrimEndingDirectorySeparator(first) + Path.DirectorySeparatorChar, FileUtilities.PathComparison);

    private static string ResolveDeclaredPath(ITaskItem item, string workingDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(item.ItemSpec);
        if (item.ItemSpec.IndexOfAny(['*', '?']) >= 0)
        {
            throw new InvalidDataException(HostResources.Format("ExactPathRequired", item.ItemSpec));
        }

        return Path.GetFullPath(item.ItemSpec, workingDirectory);
    }

    private static void RequireAbsolutePath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!Path.IsPathFullyQualified(path))
        {
            throw new InvalidDataException(HostResources.Format("AbsolutePathRequired", path));
        }
    }

    private static void RequireRegularFile(string path)
    {
        if (!File.Exists(path) || Directory.Exists(path))
        {
            throw new InvalidDataException(HostResources.Format("RegularFileRequired", path));
        }
    }
}
