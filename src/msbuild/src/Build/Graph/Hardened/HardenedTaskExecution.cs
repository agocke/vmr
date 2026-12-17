// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Microsoft.Build.BackEnd;
using Microsoft.Build.BackEnd.Logging;
using Microsoft.Build.Execution;
using Microsoft.Build.Framework;
using Microsoft.Build.Shared;

#nullable disable

namespace Microsoft.Build.Graph.Hardened;

internal delegate void HardenedConstructionTaskExecutor(
    ProjectTargetInstance target,
    ProjectTaskInstance task,
    Lookup lookup);

internal delegate HardenedTaskDescriptor HardenedTaskClassifier(
    ProjectTaskInstance task,
    TaskHostParameters taskIdentityParameters);

internal sealed class HardenedTaskDescriptor
{
    internal static readonly HardenedTaskDescriptor DeclaredIO =
        new(HardenedTaskClassification.DeclaredIO,
            inputPathParameters: ["DeclaredInputs"],
            outputPathParameters: ["DeclaredOutputs"]);

    internal static readonly HardenedTaskDescriptor Unaudited =
        new(HardenedTaskClassification.Unaudited);

    // DeclaredExec is lowered by registration; it is never loaded or run during construction.
    internal static readonly HardenedTaskDescriptor DeclaredExec =
        new(HardenedTaskClassification.DeclaredIO,
            inputPathParameters: ["DeclaredInputs"],
            outputPathParameters: ["DeclaredOutputs"]);

    internal HardenedTaskDescriptor(
        HardenedTaskClassification classification,
        IReadOnlyList<string> inputPathParameters = null,
        IReadOnlyList<string> outputPathParameters = null)
    {
        Classification = classification;
        InputPathParameters = inputPathParameters ?? [];
        OutputPathParameters = outputPathParameters ?? [];
    }

    internal HardenedTaskClassification Classification { get; }

    internal IReadOnlyList<string> InputPathParameters { get; }

    internal IReadOnlyList<string> OutputPathParameters { get; }

    internal static HardenedTaskDescriptor FromClassification(HardenedTaskClassification classification)
        => classification switch
        {
            HardenedTaskClassification.DeclaredIO => DeclaredIO,
            HardenedTaskClassification.Unaudited => Unaudited,
            _ => new HardenedTaskDescriptor(classification),
        };
}

internal static class HardenedTaskClassificationResolver
{
    internal const string DeclaredExecType = "GenBuild.Tasks.DeclaredExec";

    private static readonly IReadOnlyList<string> s_declaredIOInputPathParameters = ["DeclaredInputs"];
    private static readonly IReadOnlyList<string> s_declaredIOOutputPathParameters = ["DeclaredOutputs"];
    private static readonly ConditionalWeakTable<LoadedType, HardenedTaskDescriptor> s_descriptors = new();

    internal static HardenedTaskDescriptor Classify(
        ProjectInstance project,
        LoggingContext loggingContext,
        ProjectTaskInstance task,
        TaskHostParameters taskIdentityParameters)
    {
        if (IsDeclaredExecName(task.Name) &&
            RegistersDeclaredExec(project, loggingContext, task.Name, taskIdentityParameters))
        {
            return HardenedTaskDescriptor.DeclaredExec;
        }

        LoadedType loadedType;
        if (TaskClassRegistry.TryGetRegistration(task.Name, out TaskClassRegistration registration))
        {
            return registration.TryGetLoadedTypeWithoutConstruction(out loadedType)
                ? Describe(loadedType)
                : HardenedTaskDescriptor.Unaudited;
        }

        if (!FeatureSwitches.EnableReflectiveTaskExecution)
        {
            return HardenedTaskDescriptor.Unaudited;
        }

        bool resolved = project.TaskRegistry.TryGetRegisteredTaskTypeForMetadata(
            task.Name,
            taskIdentityParameters,
            exactMatchRequired: true,
            loggingContext,
            out loadedType);
        if (!resolved)
        {
            resolved = project.TaskRegistry.TryGetRegisteredTaskTypeForMetadata(
                task.Name,
                taskIdentityParameters,
                exactMatchRequired: false,
                loggingContext,
                out loadedType);
        }

        return resolved && loadedType is not null
            ? Describe(loadedType)
            : HardenedTaskDescriptor.Unaudited;
    }

    internal static bool IsDeclaredExecName(string name)
        => name.Equals("DeclaredExec", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".DeclaredExec", StringComparison.OrdinalIgnoreCase);

    private static bool RegistersDeclaredExec(
        ProjectInstance project,
        LoggingContext loggingContext,
        string taskName,
        TaskHostParameters taskIdentityParameters)
    {
        bool registered = project.TaskRegistry.TryGetRegisteredTaskForAction(
                taskName, taskIdentityParameters, true, loggingContext, out _, out string typeName, out _) ||
            project.TaskRegistry.TryGetRegisteredTaskForAction(
                taskName, taskIdentityParameters, false, loggingContext, out _, out typeName, out _);
        return registered && string.Equals(typeName, DeclaredExecType, StringComparison.OrdinalIgnoreCase);
    }

    private static HardenedTaskDescriptor Describe(LoadedType loadedType)
        => s_descriptors.GetValue(loadedType, CreateDescriptor);

    private static HardenedTaskDescriptor CreateDescriptor(LoadedType loadedType)
    {
        if (!loadedType.HasMSBuildDeclaredIOTaskAttribute)
        {
            return HardenedTaskDescriptor.Unaudited;
        }

        return new HardenedTaskDescriptor(
            HardenedTaskClassification.DeclaredIO,
            s_declaredIOInputPathParameters,
            s_declaredIOOutputPathParameters);
    }
}
