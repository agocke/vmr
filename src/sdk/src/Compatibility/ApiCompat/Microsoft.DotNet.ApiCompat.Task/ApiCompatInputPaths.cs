// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#if !GENBUILD
using Microsoft.Build.Framework;
#endif

namespace Microsoft.DotNet.ApiCompat.Task;

internal static class ApiCompatInputPaths
{
    internal static StringComparer Comparer => Path.DirectorySeparatorChar == '\\'
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

#if !GENBUILD
    internal static string Canonical(string path, TaskEnvironment environment)
    {
        if (string.IsNullOrWhiteSpace(path) || path.IndexOfAny(['*', '?']) >= 0)
        {
            throw Invalid(path);
        }
        return Path.TrimEndingDirectorySeparator(environment.GetAbsolutePath(path).Value);
    }
#endif

    internal static ArgumentException Invalid(string value)
        => new(string.Format(Resources.InvalidDeclaredInputs, value));
}
