// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;

namespace GenBuild.Tasks;

/// <summary>
/// Runs one program as a build action whose complete file footprint is declared.
/// </summary>
/// <remarks>
/// Unlike <c>Exec</c>, there is no shell or command string: <see cref="Executable"/> starts directly
/// with each <see cref="Arguments"/> element as one argument, in the project directory, with only the
/// declared environment, and the task returns no values to the build. Graph executors such as genbuild
/// lower an invocation to a native action without loading this type, so both follow the same contract.
/// </remarks>
public sealed class DeclaredExec : Task
{
    private static readonly StringComparer s_names =
        Path.DirectorySeparatorChar == '\\' ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    // Executors supply these; Windows processes also need their installation root.
    private static readonly string[] s_executorEnvironment = ["TMPDIR", "TMP", "TEMP", "SystemRoot"];

    /// <summary>The absolute path of the program, which must also be a declared input.</summary>
    [Required]
    public string Executable { get; set; } = "";

    /// <summary>Exact arguments, each passed as a single argument without shell interpretation.</summary>
    public string[] Arguments { get; set; } = [];

    /// <summary>UTF-8 response file text, appended as a final <c>@file</c> argument when nonempty.</summary>
    public string ResponseFileCommands { get; set; } = "";

    /// <summary><c>NAME=value</c> pairs added to the otherwise empty process environment.</summary>
    public string[] EnvironmentVariables { get; set; } = [];

    /// <summary>Every file the program reads, including <see cref="Executable"/>.</summary>
    [Required]
    public ITaskItem[] DeclaredInputs { get; set; } = [];

    /// <summary>Every file the program writes. Each must exist after a successful run.</summary>
    [Required]
    public ITaskItem[] DeclaredOutputs { get; set; } = [];

    /// <summary>Archived directory outputs, which only graph executors materialize.</summary>
    public ITaskItem[] DeclaredOutputTrees { get; set; } = [];

    /// <summary>
    /// Leave empty for the graph executor's normal sandbox, or use <c>none</c> to trust the declared
    /// footprint without sandboxing this process. Ordinary MSBuild has no sandbox.
    /// </summary>
    public string Sandbox { get; set; } = "";

    public override bool Execute()
    {
        // Ordinary MSBuild runs tasks without IMultiThreadableTask in the project directory.
        string directory = Directory.GetCurrentDirectory();
        if (Sandbox.Length != 0 && !Sandbox.Equals("none", StringComparison.OrdinalIgnoreCase))
        {
            Log.LogError("DeclaredExec Sandbox value '{0}' must be 'none' or empty.", Sandbox);
            return false;
        }

        if (DeclaredOutputTrees.Length != 0)
        {
            Log.LogError("DeclaredExec output trees require a graph executor; ordinary MSBuild does not materialize them.");
            return false;
        }

        HashSet<string> inputs = new(s_names);
        foreach (ITaskItem item in DeclaredInputs)
        {
            if (TryGetPath(directory, item.ItemSpec, "input", out string path))
            {
                inputs.Add(path);
                if (!File.Exists(path))
                {
                    Log.LogError("DeclaredExec input '{0}' is not an existing file.", path);
                }
            }
        }

        HashSet<string> outputs = new(s_names);
        foreach (ITaskItem item in DeclaredOutputs)
        {
            if (!TryGetPath(directory, item.ItemSpec, "output", out string path))
            {
                continue;
            }

            if (!outputs.Add(path))
            {
                Log.LogError("DeclaredExec output '{0}' is declared more than once.", path);
            }
            else if (inputs.Contains(path))
            {
                Log.LogError("DeclaredExec path '{0}' is both an input and an output; write transformed files to a distinct path.", path);
            }
            else if (Directory.Exists(path))
            {
                Log.LogError("DeclaredExec output '{0}' is a directory; declare individual files.", path);
            }
        }

        if (outputs.Count == 0)
        {
            Log.LogError("DeclaredExec requires at least one declared output.");
        }

        if (!Path.IsPathRooted(Executable))
        {
            Log.LogError("DeclaredExec executable '{0}' must be an absolute path; it does not search PATH.", Executable);
        }
        else if (!inputs.Contains(Path.GetFullPath(Executable)))
        {
            Log.LogError("DeclaredExec executable '{0}' must also be a declared input.", Executable);
        }

        Dictionary<string, string> environment = new(s_names);
        foreach (string name in s_executorEnvironment)
        {
            if (Environment.GetEnvironmentVariable(name) is string value)
            {
                environment[name] = value;
            }
        }

        HashSet<string> declared = new(s_names);
        foreach (string variable in EnvironmentVariables)
        {
            int separator = variable.IndexOf('=');
            string name = separator > 0 ? variable.Substring(0, separator) : "";
            if (name.Length == 0)
            {
                Log.LogError("DeclaredExec environment variable '{0}' must have the form NAME=value.", variable);
            }
            else if (Array.Exists(s_executorEnvironment, owned => s_names.Equals(owned, name)))
            {
                Log.LogError("DeclaredExec environment variable '{0}' is supplied by the executor.", name);
            }
            else if (!declared.Add(name))
            {
                Log.LogError("DeclaredExec environment variable '{0}' is declared more than once.", name);
            }
            else
            {
                environment[name] = variable.Substring(separator + 1);
            }
        }

        if (Log.HasLoggedErrors)
        {
            return false;
        }

        string? responseFile = null;
        try
        {
            List<string> arguments = [.. Arguments];
            if (ResponseFileCommands.Length != 0)
            {
                responseFile = Path.Combine(Path.GetTempPath(), "DeclaredExec-" + Guid.NewGuid().ToString("N") + ".rsp");
                File.WriteAllText(responseFile, ResponseFileCommands, new UTF8Encoding(false));
                arguments.Add("@" + responseFile);
            }

            // A stale output must not satisfy the post-run check.
            foreach (string output in outputs)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(output)!);
                File.Delete(output);
            }

            int exitCode = Run(Path.GetFullPath(Executable), arguments, directory, environment);
            if (exitCode != 0)
            {
                Log.LogError("DeclaredExec '{0}' exited with code {1}.", Executable, exitCode);
                return false;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            Log.LogError("DeclaredExec '{0}' failed: {1}", Executable, ex.Message);
            return false;
        }
        finally
        {
            if (responseFile is not null)
            {
                File.Delete(responseFile);
            }
        }

        foreach (string output in outputs)
        {
            if (!File.Exists(output))
            {
                Log.LogError("DeclaredExec '{0}' did not produce declared output '{1}'.", Executable, output);
            }
        }

        return !Log.HasLoggedErrors;
    }

    private bool TryGetPath(string directory, string itemSpec, string role, out string path)
    {
        path = "";
        if (itemSpec.Length == 0 || itemSpec.IndexOfAny(['*', '?']) >= 0)
        {
            Log.LogError("DeclaredExec {0} '{1}' must be an exact file path.", role, itemSpec);
            return false;
        }

        path = Path.GetFullPath(Path.Combine(directory, itemSpec));
        return true;
    }

    private int Run(string executable, List<string> arguments, string directory, Dictionary<string, string> environment)
    {
        ProcessStartInfo start = new(executable, CommandLine(arguments))
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        start.Environment.Clear();
        foreach (KeyValuePair<string, string> variable in environment)
        {
            start.Environment[variable.Key] = variable.Value;
        }

        // Log on this thread, in arrival order, until both streams close.
        using BlockingCollection<(string Text, bool Error)> lines = new();
        int openStreams = 2;
        void Receive(string? text, bool error)
        {
            if (text is not null)
            {
                lines.Add((text, error));
            }
            else if (Interlocked.Decrement(ref openStreams) == 0)
            {
                lines.CompleteAdding();
            }
        }

        using Process process = new() { StartInfo = start };
        process.OutputDataReceived += (_, e) => Receive(e.Data, error: false);
        process.ErrorDataReceived += (_, e) => Receive(e.Data, error: true);
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        foreach ((string text, bool error) in lines.GetConsumingEnumerable())
        {
            // Canonical "file(line,col): error CODE: text" lines become MSBuild errors and warnings.
            Log.LogMessageFromText(text, error ? MessageImportance.High : MessageImportance.Normal);
        }

        process.WaitForExit();
        return process.ExitCode;
    }

    // Inverse of the argument parsing that .NET applies on every platform and C runtimes apply on Windows.
    private static string CommandLine(List<string> arguments)
    {
        StringBuilder builder = new();
        foreach (string argument in arguments)
        {
            if (builder.Length != 0)
            {
                builder.Append(' ');
            }

            if (argument.Length != 0 && argument.IndexOf('"') < 0 && !HasWhiteSpace(argument))
            {
                builder.Append(argument);
                continue;
            }

            builder.Append('"');
            for (int i = 0; i < argument.Length;)
            {
                int backslashes = 0;
                while (i < argument.Length && argument[i] == '\\')
                {
                    backslashes++;
                    i++;
                }

                if (i == argument.Length)
                {
                    builder.Append('\\', backslashes * 2);
                }
                else if (argument[i] == '"')
                {
                    builder.Append('\\', backslashes * 2 + 1).Append('"');
                    i++;
                }
                else
                {
                    builder.Append('\\', backslashes).Append(argument[i]);
                    i++;
                }
            }

            builder.Append('"');
        }

        return builder.ToString();
    }

    private static bool HasWhiteSpace(string value)
    {
        foreach (char character in value)
        {
            if (char.IsWhiteSpace(character))
            {
                return true;
            }
        }

        return false;
    }
}
