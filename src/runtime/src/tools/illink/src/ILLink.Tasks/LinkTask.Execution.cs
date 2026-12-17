// Copyright (c) .NET Foundation and contributors. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;

namespace ILLink.Tasks
{
    [MSBuildDeclaredIOTask(SandboxVersion = 1)]
    public partial class ILLink : ToolTask
    {
        private static readonly string[] _runtimeEnvironmentVariables = new[] { "DOTNET_EnableDiagnostics", "SystemRoot" };
        private static readonly string[] _temporaryEnvironmentVariables = new[] { "TMPDIR", "TMP", "TEMP" };
        private const string DotNetHostPathEnvironmentName = "DOTNET_HOST_PATH";

        private string _dotnetPath;

        private string DotNetPath
        {
            get
            {
                if (!string.IsNullOrEmpty(DotNetHostPath))
                    return DotNetHostPath;

                if (TaskEnvironment.IsSandboxed)
                    throw new InvalidOperationException($"{nameof(DotNetHostPath)} is required for sandboxed declared-I/O ILLink.");

                if (!string.IsNullOrEmpty(_dotnetPath))
                    return _dotnetPath;

                _dotnetPath = Environment.GetEnvironmentVariable(DotNetHostPathEnvironmentName);
                if (string.IsNullOrEmpty(_dotnetPath))
                    throw new InvalidOperationException($"{DotNetHostPathEnvironmentName} is not set");

                return _dotnetPath;
            }
        }

        protected override MessageImportance StandardErrorLoggingImportance => MessageImportance.High;

        protected override string ToolName => Path.GetFileName(DotNetPath);

        protected override string GenerateFullPathToTool() => GetInputPath(DotNetPath);

        private string _sandboxResponseFilePath;
        private string _sandboxWorkingDirectory;
        private string _sandboxTemporaryDirectory;

        public string ILLinkPath
        {
            get
            {
                if (!string.IsNullOrEmpty(_illinkPath))
                    return _illinkPath;

#pragma warning disable IL3000 // Avoid accessing Assembly file path when publishing as a single file
                var taskDirectory = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
#pragma warning restore IL3000 // Avoid accessing Assembly file path when publishing as a single file

                // IL Linker always runs on .NET Core, even when using desktop MSBuild to host ILLink.Tasks.
                _illinkPath = Path.Combine(Path.GetDirectoryName(taskDirectory), "net", "illink.dll");

                return _illinkPath;
            }
            set => _illinkPath = value;
        }

        protected override string GenerateCommandLineCommands()
        {
            var args = new StringBuilder();
            var path = GetInputPath(ILLinkPath);
            args.Append(Quote(path));
            if (TaskEnvironment.IsSandboxed)
            {
                PrepareSandboxDirectories();
                _sandboxResponseFilePath = Path.Combine(_sandboxWorkingDirectory, Path.GetRandomFileName() + ".rsp");
                args.Append(" @").Append(Quote(_sandboxResponseFilePath));
            }
            Log.LogMessage(MessageImportance.Normal, $"ILLink.Tasks path: {path}");

            return args.ToString();
        }

        protected override string GenerateResponseFileCommands()
        {
            string response = FormatResponseFileCommands();
            if (TaskEnvironment.IsSandboxed)
            {
                File.WriteAllText(_sandboxResponseFilePath, response, ResponseFileEncoding);
                return string.Empty;
            }

            return response;
        }

        public override bool Execute()
        {
            try
            {
                return base.Execute();
            }
            finally
            {
                if (_sandboxResponseFilePath is not null)
                    File.Delete(_sandboxResponseFilePath);
            }
        }

        protected override bool ValidateParameters()
        {
            if (TaskEnvironment.IsSandboxed &&
                (DeclaredInputs is null || DeclaredOutputs is null ||
                 string.IsNullOrEmpty(DotNetHostPath) || string.IsNullOrEmpty(_illinkPath) ||
                 OutputDirectory is null || UseCommandProcessor ||
                 EnvironmentVariables is { Length: > 0 } ||
                 !string.IsNullOrEmpty(ToolPath) || ToolExe != ToolName ||
                 HostObject is not null || CustomSteps is { Length: > 0 } ||
                 DumpDependencies || DependenciesFileFormat is not null ||
                 TaskEnvironment.GetEnvironmentVariable("MSBUILDPRESERVETOOLTEMPFILES") == "1"))
            {
                Log.LogError("Sandboxed declared-I/O ILLink requires explicit file paths and outputs, and does not support custom steps, dependency dumps, command processors, task environment overrides, or preserved temporary files.");
                return false;
            }

            return base.ValidateParameters();
        }

        protected override ProcessStartInfo GetProcessStartInfo(
            string pathToTool,
            string commandLineCommands,
            string responseFileSwitch)
        {
            ProcessStartInfo info = base.GetProcessStartInfo(pathToTool, commandLineCommands, responseFileSwitch);
            if (!TaskEnvironment.IsSandboxed)
                return info;

            info.WorkingDirectory = _sandboxWorkingDirectory;
#if NETFRAMEWORK
            var environment = info.EnvironmentVariables;
#else
            var environment = info.Environment;
#endif
            environment.Clear();
            foreach (string name in _runtimeEnvironmentVariables)
            {
                string value = TaskEnvironment.GetEnvironmentVariable(name);
                if (value is not null)
                    environment[name] = value;
            }
            foreach (string name in _temporaryEnvironmentVariables)
                environment[name] = _sandboxTemporaryDirectory;

            return info;
        }

        private void PrepareSandboxDirectories()
        {
            _sandboxWorkingDirectory = TaskEnvironment.GetExecutionDirectory("illink-work").Value;
            _sandboxTemporaryDirectory = TaskEnvironment.GetExecutionDirectory("illink-temp").Value;
            Directory.CreateDirectory(_sandboxWorkingDirectory);
            Directory.CreateDirectory(_sandboxTemporaryDirectory);
        }
    }
}
