// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

global using ApiCompatItem = GenBuild.ToolItem;

using GenBuild;
using Microsoft.DotNet.ApiCompatibility.Logging;
using Microsoft.DotNet.ApiSymbolExtensions.Logging;

namespace Microsoft.DotNet.ApiCompat.Task;

/// <summary>
/// ApiCompat's ValidateAssemblies over declared inputs. The semaphore is written only when
/// validation logs no errors.
/// </summary>
public sealed partial class ValidateAssembliesTask : ITool
{
    public ToolItem[]? DeclaredInputs { get; init; }
    public ToolItem[]? DeclaredOutputs { get; init; }
    public ToolItem[] DeclaredReferenceDirectories { get; init; } = [];
    public required string[]? LeftAssemblies { get; init; }
    public required string[]? RightAssemblies { get; init; }
    public required string? RoslynAssembliesPath { get; init; }
    public bool GenerateSuppressionFile { get; init; }
    public bool PreserveUnnecessarySuppressions { get; init; }
    public bool PermitUnnecessarySuppressions { get; init; }
    public string[]? SuppressionFiles { get; init; }
    public string? SuppressionOutputFile { get; init; }
    public string? NoWarn { get; init; }
    public bool RespectInternals { get; init; }
    public bool EnableRuleAttributesMustMatch { get; init; }
    public string[]? ExcludeAttributesFiles { get; init; }
    public bool EnableRuleCannotChangeParameterName { get; init; }
    public bool EnableStrictMode { get; init; }
    public string[]? LeftAssembliesReferences { get; init; }
    public string[]? RightAssembliesReferences { get; init; }
    public string? SemaphoreFile { get; init; }
    public bool CreateWorkItemPerAssembly { get; init; }
    public ToolItem[]? LeftAssembliesTransformationPattern { get; init; }
    public ToolItem[]? RightAssembliesTransformationPattern { get; init; }

    public int Execute()
    {
        ValidateDeclarations(sandboxed: true);
        ValidateAssemblies.Run(suppressionEngine => new Log(suppressionEngine, NoWarn), CreateOptions());
        WriteSemaphore(ToolLog.HasErrors);
        return 0;
    }

    private partial string FullPath(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private partial string InputPath(string path) => Path.GetFullPath(path);

    private partial string OutputPath(string path) => Path.GetFullPath(path);

    private partial string ExecutionDirectory(string path) => Path.GetFullPath(path);

    /// <summary>Reports diagnostics as the MSBuild task's log does at minimal verbosity.</summary>
    private sealed class Log(ISuppressionEngine suppressionEngine, string? noWarn) : ISuppressibleLog
    {
        private readonly HashSet<string> _noWarn = string.IsNullOrEmpty(noWarn) ? [] : new(noWarn.Split(';'), StringComparer.OrdinalIgnoreCase);

        public bool HasLoggedErrors => ToolLog.HasErrors;

        public bool HasLoggedErrorSuppressions { get; private set; }

        public void LogError(string message) => ToolLog.Error(message);

        public void LogError(string code, string message) => ToolLog.Error(message, code: code);

        public void LogWarning(string message) => ToolLog.Warning(message);

        // MSBuild logs warnings named by NoWarn as low-importance messages.
        public void LogWarning(string code, string message)
        {
            if (!_noWarn.Contains(code))
            {
                ToolLog.Warning(message, code: code);
            }
        }

        public void LogMessage(string message) => LogMessage(MessageImportance.Normal, message);

        public void LogMessage(MessageImportance importance, string message)
        {
            if (importance == MessageImportance.High)
            {
                ToolLog.Message(message);
            }
        }

        public bool LogError(Suppression suppression, string code, string message)
        {
            if (suppressionEngine.IsErrorSuppressed(suppression))
                return false;

            HasLoggedErrorSuppressions = true;
            LogError(code, message);
            return true;
        }

        public bool LogWarning(Suppression suppression, string code, string message)
        {
            if (suppressionEngine.IsErrorSuppressed(suppression))
                return false;

            LogWarning(code, message);
            return true;
        }
    }
}
