// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.IO;
using System.Linq;
using GenBuild;

namespace Fixture;

public sealed class FormatText : ITool
{
    public required ToolItem[] Sources { get; init; }
    public required string Prefix { get; init; }
    public required string Destination { get; init; }
    public bool Uppercase { get; init; }
    public int Copies { get; init; }

    public int Execute()
    {
        if (AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name.StartsWith("Microsoft.Build", StringComparison.Ordinal)))
        {
            throw new InvalidOperationException("Hosted tools must not load MSBuild.");
        }

        ToolItem source = Sources.Single();
        string text = File.ReadAllText(source.ItemSpec).Trim();
        File.WriteAllText(Destination, $"{Prefix}:{source.Metadata["caption"]}:" +
            string.Concat(Enumerable.Repeat(Uppercase ? text.ToUpperInvariant() : text, Copies)));
        return 0;
    }
}
