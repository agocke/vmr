// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Resources;
using GenBuild;
using Microsoft.Build.Tasks.ResourceHandling;

namespace Microsoft.Build.Tasks;

internal static class FileOutput
{
    internal static string Resolve(string file, string[] declaredOutputs, string parameter)
    {
        string path = Path.GetFullPath(file);
        if (declaredOutputs.Length != 1 || path != Path.GetFullPath(declaredOutputs[0]))
        {
            throw new InvalidDataException($"{parameter} must match the sole declared output.");
        }
        return path;
    }

    internal static void Write(string path, string text, string? encoding = null)
    {
        var charset = DeclaredFileOperations.GetEncoding(string.IsNullOrEmpty(encoding) ? null : encoding);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text, charset);
    }
}

public sealed class CompileResources : ITool
{
    public required ToolItem SourceFile { get; init; }
    public required ToolItem OutputFile { get; init; }
    public required string[] DeclaredInputs { get; init; }
    public required string[] DeclaredOutputs { get; init; }

    public int Execute()
    {
        string source = Path.GetFullPath(SourceFile.ItemSpec);
        string output = FileOutput.Resolve(OutputFile.ItemSpec, DeclaredOutputs, nameof(OutputFile));
        if (DeclaredInputs.Length != 1 || source != Path.GetFullPath(DeclaredInputs[0]))
        {
            throw new InvalidDataException("SourceFile must match the sole declared input.");
        }
        if (!Path.GetExtension(source).Equals(".resx", StringComparison.OrdinalIgnoreCase) ||
            !Path.GetExtension(output).Equals(".resources", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("CompileResources requires a .resx input and a .resources output.");
        }

        List<(string Name, string Value)> strings = [];
        using (var stream = File.OpenRead(source))
        {
            foreach (ResXData entry in ResXData.Read(stream))
            {
                if (!entry.IsInlineString)
                {
                    throw new InvalidDataException($"Expected an inline string in '{source}': {entry.Name}.");
                }
                strings.Add((entry.Name, entry.Value));
            }
        }

        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        using var writer = new ResourceWriter(output);
        foreach (var entry in strings)
        {
            writer.AddResource(entry.Name, entry.Value);
        }
        return 0;
    }
}

public sealed class CopyFiles : ITool
{
    public required string[] SourceFiles { get; init; }
    public required string[] DestinationFiles { get; init; }
    public required string[] DeclaredInputs { get; init; }
    public required string[] DeclaredOutputs { get; init; }

    public int Execute()
    {
        if (SourceFiles.Length != DestinationFiles.Length)
        {
            throw new InvalidDataException("CopyFiles requires one destination per source.");
        }

        string[] sources = Array.ConvertAll(SourceFiles, Path.GetFullPath);
        string[] destinations = Array.ConvertAll(DestinationFiles, Path.GetFullPath);
        string? invalid = DeclaredFileOperations.InvalidCopyParameter(sources, destinations,
            DeclaredInputs.Select(Path.GetFullPath), DeclaredOutputs.Select(Path.GetFullPath), StringComparer.Ordinal);
        if (invalid is not null)
        {
            throw new InvalidDataException($"Invalid CopyFiles {invalid}: expected exact, disjoint inputs and unique outputs.");
        }

        for (int i = 0; i < sources.Length; i++)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(destinations[i])!);
            DeclaredFileOperations.Copy(sources[i], destinations[i]);
        }
        return 0;
    }
}

public sealed class WriteCodeFragment : ITool
{
    public required string Language { get; init; }
    public ToolItem[] AssemblyAttributes { get; init; } = [];
    public ToolItem? OutputDirectory { get; init; }
    public required ToolItem OutputFile { get; init; }
    public required string[] DeclaredOutputs { get; init; }

    public int Execute()
    {
        string file = OutputDirectory is null ? OutputFile.ItemSpec : Path.Combine(OutputDirectory.ItemSpec, OutputFile.ItemSpec);
        string output = FileOutput.Resolve(file, DeclaredOutputs, nameof(OutputFile));
        var generator = new CodeFragmentGenerator(
            static (name, args) => throw new InvalidDataException($"{name}: {string.Join(", ", args)}"),
            static (_, _) => { },
            static ex => ex is OutOfMemoryException or StackOverflowException or AccessViolationException or ThreadInterruptedException);
        string? text = generator.GenerateCode(Language, AssemblyAttributes.Select(static item =>
            (item.ItemSpec, (System.Collections.IDictionary)new Dictionary<string, string>(item.Metadata, StringComparer.OrdinalIgnoreCase))),
            "Generated by the MSBuild WriteCodeFragment class.", out _);
        FileOutput.Write(output, text ?? throw new InvalidDataException("Could not generate assembly attributes."));
        return 0;
    }
}

public sealed class WriteText : ITool
{
    public required ToolItem File { get; init; }
    public required string Text { get; init; }
    public required string[] DeclaredOutputs { get; init; }

    public int Execute()
    {
        string path = FileOutput.Resolve(File.ItemSpec, DeclaredOutputs, nameof(File));
        FileOutput.Write(path, Text);
        return 0;
    }
}

public sealed class WriteLinesToFile : ITool
{
    public required ToolItem File { get; init; }
    public required string[] DeclaredOutputs { get; init; }
    public string[] Lines { get; init; } = [];
    public string? Encoding { get; init; }
    public bool Overwrite { get; init; }
    public bool WriteOnlyWhenDifferent { get; init; }
    public bool FailIfNotIncremental { get; init; }

    public int Execute()
    {
        string file = FileOutput.Resolve(File.ItemSpec, DeclaredOutputs, nameof(File));
        if (!Overwrite || FailIfNotIncremental)
        {
            throw new InvalidDataException("WriteLinesToFile requires Overwrite=true and FailIfNotIncremental=false.");
        }

        // Never inspect the previous output; the executor owns incrementality.
        string text = DeclaredFileOperations.FormatLines(Lines, static line => line);
        FileOutput.Write(file, text, Encoding);
        return 0;
    }
}

public sealed class XslTransformation : ITool
{
    public required ToolItem[] XmlInputPaths { get; init; }
    public required ToolItem XslInputPath { get; init; }
    public required ToolItem[] OutputPaths { get; init; }
    public string? Parameters { get; init; }
    public bool PreserveWhitespace { get; init; }
    public bool ProhibitDtd { get; init; } = true;
    public required string[] DeclaredInputs { get; init; }
    public required string[] DeclaredOutputs { get; init; }

    public int Execute()
    {
        string[] inputs = XmlInputPaths.Select(static item => item.ItemSpec).ToArray();
        string[] outputs = OutputPaths.Select(static item => item.ItemSpec).ToArray();
        var files = new DeclaredFiles(DeclaredInputs, DeclaredOutputs);
        if (!ProhibitDtd || inputs.Length == 0 || inputs.Length != outputs.Length ||
            outputs.Select(Path.GetFullPath).Distinct(DeclaredFiles.Comparer).Count() != outputs.Length ||
            !files.AreExactly([.. inputs, XslInputPath.ItemSpec], outputs))
        {
            throw new InvalidDataException("XslTransformation requires prohibited DTDs, exactly the declared XML and stylesheet files, and one distinct declared output per XML input.");
        }

        var arguments = DeclaredXslTransform.ParseArguments(Parameters, prohibitDtd: true,
            static () => "The specified Xslt Parameter attribute is not a well-formed XML fragment.",
            static name => $"The specified Xslt Parameter doesn't have attribute \"{name}\".");
        var transform = DeclaredXslTransform.LoadStylesheet(files.Input(XslInputPath.ItemSpec), PreserveWhitespace);
        for (int i = 0; i < inputs.Length; i++)
        {
            DeclaredXslTransform.Transform(transform, arguments, files.Input(inputs[i]), files.Output(outputs[i]));
        }
        return 0;
    }
}
