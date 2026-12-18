// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections;
using Microsoft.Build.Framework;

namespace Microsoft.Build.ActionTaskHost;

internal sealed class ActionBuildEngine(TaskInvocation invocation, Action<string?, bool>? report = null) : IBuildEngine
{
    internal bool HasLoggedErrors { get; private set; }

    internal void Write(string? message, bool error)
    {
        if (report is not null)
        {
            report(message, error);
        }
        else
        {
            (error ? Console.Error : Console.Out).WriteLine(message);
        }
    }

    public bool ContinueOnError => false;

    public int LineNumberOfTaskNode => invocation.LineNumber;

    public int ColumnNumberOfTaskNode => invocation.ColumnNumber;

    public string ProjectFileOfTaskNode => invocation.ProjectFile;

    public void LogErrorEvent(BuildErrorEventArgs e)
    {
        HasLoggedErrors = true;
        Write(HostResources.Format("ErrorEvent", e.File, e.LineNumber, e.ColumnNumber, e.Code, e.Message), error: true);
    }

    public void LogWarningEvent(BuildWarningEventArgs e)
        => Write(HostResources.Format("WarningEvent", e.File, e.LineNumber, e.ColumnNumber, e.Code, e.Message), error: true);

    public void LogMessageEvent(BuildMessageEventArgs e)
    {
        // Don't send expanded command lines or verbose environment dumps over the worker pipe.
        if (report is null || (e is not TaskCommandLineEventArgs && e.Importance != MessageImportance.Low))
        {
            Write(e.Message, error: false);
        }
    }

    public void LogCustomEvent(CustomBuildEventArgs e) => Write(e.Message, error: false);

    public bool BuildProjectFile(string projectFileName, string[] targetNames, IDictionary globalProperties, IDictionary targetOutputs)
        => throw new NotSupportedException(HostResources.Format("NestedBuildNotSupported"));
}
