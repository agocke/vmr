// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace GenBuild;

/// <summary>A single external action. Public properties receive the invocation's parameters.</summary>
public interface ITool
{
    /// <summary>Perform the declared I/O and return the process exit code (zero for success).</summary>
    int Execute();
}

/// <summary>An expanded item and its explicit, case-insensitive metadata.</summary>
public sealed record ToolItem(string ItemSpec, IReadOnlyDictionary<string, string> Metadata)
{
    /// <summary>The metadata value, or empty when absent (as for an MSBuild item).</summary>
    public string GetMetadata(string name) => Metadata.GetValueOrDefault(name, "");

    public override string ToString() => ItemSpec;
}

/// <summary>Diagnostics in MSBuild's canonical format. Any error fails the invocation.</summary>
public static class ToolLog
{
    public static bool HasErrors { get; private set; }

    public static void Error(string message, string? file = null, int line = 0, string? code = null)
    {
        HasErrors = true;
        Console.Error.WriteLine(Format("error", message, file, line, code));
    }

    public static void Warning(string message, string? file = null, int line = 0, string? code = null) =>
        Console.Error.WriteLine(Format("warning", message, file, line, code));

    public static void Message(string message) => Console.Out.WriteLine(message);

    private static string Format(string kind, string message, string? file, int line, string? code)
    {
        string origin = string.IsNullOrEmpty(file) ? "" : line > 0 ? $"{file}({line}): " : $"{file}: ";
        return $"{origin}{kind}{(string.IsNullOrEmpty(code) ? "" : " " + code)}: {message}";
    }
}

/// <summary>Resolves the files an invocation reads and writes against its declarations.</summary>
public sealed class DeclaredFiles
{
    private readonly HashSet<string> _inputs;
    private readonly HashSet<string> _outputs;

    public DeclaredFiles(IEnumerable<string> inputs, IEnumerable<string> outputs)
    {
        _inputs = new HashSet<string>(inputs.Select(Path.GetFullPath), Comparer);
        _outputs = new HashSet<string>(outputs.Select(Path.GetFullPath), Comparer);
    }

    public static StringComparer Comparer { get; } =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>Whether the declarations name exactly these files.</summary>
    public bool AreExactly(IEnumerable<string> inputs, IEnumerable<string> outputs) =>
        _inputs.SetEquals(inputs.Select(Path.GetFullPath)) && _outputs.SetEquals(outputs.Select(Path.GetFullPath));

    /// <summary>The full path of a file to read, which must be a declared input and not an output.</summary>
    public string Input(string path)
    {
        string fullPath = Path.GetFullPath(path);
        if (!_inputs.Contains(fullPath))
        {
            throw new InvalidDataException($"'{path}' is not a declared input.");
        }
        if (_outputs.Contains(fullPath))
        {
            throw new InvalidDataException($"'{path}' cannot be rewritten in place.");
        }
        return fullPath;
    }

    /// <summary>The full path of a file to write, which must be a declared output. Creates its directory.</summary>
    public string Output(string path)
    {
        string fullPath = Path.GetFullPath(path);
        if (!_outputs.Contains(fullPath))
        {
            throw new InvalidDataException($"'{path}' is not a declared output.");
        }
        if (_inputs.Contains(fullPath))
        {
            throw new InvalidDataException($"'{path}' cannot be rewritten in place.");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        return fullPath;
    }
}
