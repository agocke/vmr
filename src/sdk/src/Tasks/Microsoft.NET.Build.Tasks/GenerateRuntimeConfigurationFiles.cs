// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#nullable disable

global using RuntimeConfigParameters = Microsoft.NET.Build.Tasks.GenerateRuntimeConfigurationFiles;

using System.Text.Json.Nodes;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;
using NuGet.ProjectModel;

namespace Microsoft.NET.Build.Tasks
{
    /// <summary>
    /// Generates the $(project).runtimeconfig.json and optionally $(project).runtimeconfig.dev.json files
    /// for a project.
    /// </summary>
    [MSBuildMultiThreadableTask]
    public class GenerateRuntimeConfigurationFiles : TaskBase, IMultiThreadableTask
    {
        public string AssetsFilePath { get; set; }

        [Required]
        public string TargetFramework { get; set; }

        [Required]
        public string TargetFrameworkMoniker { get; set; }

        [Required]
        public string RuntimeConfigPath { get; set; }

        public string RuntimeConfigDevPath { get; set; }

        public string RuntimeIdentifier { get; set; }

        public string PlatformLibraryName { get; set; }

        public ITaskItem[] RuntimeFrameworks { get; set; }

        public string RollForward { get; set; }

        public string UserRuntimeConfig { get; set; }

        public ITaskItem[] HostConfigurationOptions { get; set; }

        public ITaskItem[] AdditionalProbingPaths { get; set; }

        public bool IsSelfContained { get; set; }

        public bool WriteAdditionalProbingPathsToMainConfig { get; set; }

        public bool WriteIncludedFrameworks { get; set; }

        /// <summary>
        /// True to generate probing paths to runtimeconfig.dev.json file.
        /// </summary>
        public bool GenerateProbingPathsToRuntimeConfigDevFile { get; set; }

        /// <summary>
        /// True to generate switches that enable Hot Reload to runtimeconfig.dev.json file.
        /// </summary>
        public bool GenerateHotReloadRuntimeOptionsToRuntimeConfigDevFile { get; set; }

        public bool AlwaysIncludeCoreFramework { get; set; }

        public TaskEnvironment TaskEnvironment { get; set; } = TaskEnvironment.Fallback;

        List<ITaskItem> _filesWritten = new();

        [Output]
        public ITaskItem[] FilesWritten
        {
            get { return _filesWritten.ToArray(); }
        }

        protected override void ExecuteCore()
        {
            if (!ValidateOptions())
            {
                return;
            }

            LockFile lockFile = AssetsFilePath == null
                ? null
                : new LockFileCache(this).GetLockFile(TaskEnvironment.GetInputPath(AssetsFilePath));
            foreach (var configuration in CreateConfigurations(lockFile))
            {
                WriteConfiguration(configuration.Path, configuration.Content, Environment.NewLine);
            }
        }

        protected bool ValidateOptions() => RuntimeConfiguration.ValidateOptions(
            this, (format, args) => Log.LogWarning(format, args), (format, args) => Log.LogError(format, args));

        protected IEnumerable<(string Path, JsonObject Content)> CreateConfigurations(LockFile lockFile) =>
            new RuntimeConfiguration(this, ReadUserRuntimeOptions).Create(lockFile);

        private JsonObject ReadUserRuntimeOptions()
        {
            if (string.IsNullOrEmpty(UserRuntimeConfig))
            {
                return null;
            }

            AbsolutePath userConfigPath = TaskEnvironment.GetAbsolutePath(UserRuntimeConfig);
            if (!File.Exists(userConfigPath))
            {
                return null;
            }

            return RuntimeConfiguration.ReadUserRuntimeOptionsFile(userConfigPath);
        }

        protected void WriteConfiguration(string path, JsonObject content, string newLine)
        {
            RuntimeConfiguration.Write(TaskEnvironment.GetOutputPath(path), content, newLine);
            _filesWritten.Add(new TaskItem(path));
        }
    }
}
