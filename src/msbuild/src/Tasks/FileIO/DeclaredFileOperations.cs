// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Microsoft.Build.Tasks;

// Shared by the MSBuild adapters and the standalone tools. Paths are resolved by the caller.
internal static class DeclaredFileOperations
{
    private static readonly Encoding s_defaultEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    internal static string? InvalidCopyParameter(string[] sources, string[] destinations,
        IEnumerable<string> declaredInputs, IEnumerable<string> declaredOutputs, StringComparer comparer)
    {
        HashSet<string> inputs = new(sources, comparer);
        HashSet<string> outputs = new(destinations, comparer);
        if (!inputs.SetEquals(declaredInputs))
        {
            return "DeclaredInputs";
        }
        if (!outputs.SetEquals(declaredOutputs))
        {
            return "DeclaredOutputs";
        }
        return outputs.Count != destinations.Length || outputs.Overlaps(inputs) ? "DestinationFiles" : null;
    }

    internal static void Copy(string sourcePath, string destinationPath)
    {
        using FileStream source = File.OpenRead(sourcePath);
        using FileStream destination = File.Create(destinationPath);
        source.CopyTo(destination);
    }

    internal static string FormatLines<T>(T[]? lines, Func<T, string> getText)
    {
        if (lines is not { Length: > 0 })
        {
            return string.Empty;
        }

        StringBuilder buffer = new(lines.Length * 64);
        foreach (T line in lines)
        {
            buffer.AppendLine(getText(line));
        }
        return buffer.ToString();
    }

    internal static Encoding GetEncoding(string? name) => name is null ? s_defaultEncoding : Encoding.GetEncoding(name);
}
