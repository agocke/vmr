// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;

namespace Microsoft.DotNet.GenFacades;

/// <summary>
/// Resolves the paths a facade generator names and reports its diagnostics, independent of
/// whether an MSBuild task or a standalone tool hosts it.
/// </summary>
internal sealed class GeneratorEnvironment(
    Func<string, string> logicalPath,
    Func<string, string> inputPath,
    Func<string, string> outputPath,
    Action<string> logError,
    Action<string> logWarning)
{
    /// <summary>The canonical absolute path that names <paramref name="path"/>.</summary>
    public string LogicalPath(string path) => logicalPath(path);

    /// <summary>The physical path from which to read <paramref name="path"/>.</summary>
    public string InputPath(string path) => inputPath(path);

    /// <summary>The physical path to which to write <paramref name="path"/>.</summary>
    public string OutputPath(string path) => outputPath(path);

    public void LogError(string message) => logError(message);

    public void LogWarning(string message) => logWarning(message);
}
