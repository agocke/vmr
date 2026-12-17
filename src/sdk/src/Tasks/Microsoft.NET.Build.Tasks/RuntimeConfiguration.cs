// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#nullable disable

using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using NuGet.Frameworks;
using NuGet.ProjectModel;

namespace Microsoft.NET.Build.Tasks
{
    /// <summary>
    /// Creates runtime configuration documents from the parameters of a runtime configuration
    /// task, independent of whether an MSBuild task or a standalone tool hosts it.
    /// </summary>
    /// <param name="readUserRuntimeOptions">Reads the project's runtime options, or returns null.</param>
    internal sealed class RuntimeConfiguration(RuntimeConfigParameters inputs, Func<JsonObject> readUserRuntimeOptions)
    {
        private static readonly string[] RollForwardValues = new string[]
        {
            "Disable",
            "LatestPatch",
            "Minor",
            "LatestMinor",
            "Major",
            "LatestMajor"
        };

        /// <param name="logWarning">Logs a warning from a resource format and its arguments.</param>
        /// <param name="logError">Logs an error from a resource format and its arguments.</param>
        public static bool ValidateOptions(
            RuntimeConfigParameters inputs, Action<string, string[]> logWarning, Action<string, string[]> logError)
        {
            if (!inputs.WriteAdditionalProbingPathsToMainConfig)
            {
                // If we want to generate the runtimeconfig.dev.json file
                // and we have additional probing paths to add to it
                // BUT the runtimeconfigdevpath is empty, log a warning.
                if (inputs.GenerateProbingPathsToRuntimeConfigDevFile && inputs.AdditionalProbingPaths?.Any() == true && string.IsNullOrEmpty(inputs.RuntimeConfigDevPath))
                {
                    logWarning(Strings.SkippingAdditionalProbingPaths, []);
                }
            }

            if (!string.IsNullOrEmpty(inputs.RollForward))
            {
                if (!RollForwardValues.Contains(inputs.RollForward, StringComparer.OrdinalIgnoreCase))
                {
                    logError(Strings.InvalidRollForwardValue, [inputs.RollForward, string.Join(", ", RollForwardValues)]);
                    return false;
                }
            }

            return true;
        }

        public IEnumerable<(string Path, JsonObject Content)> Create(LockFile lockFile)
        {
            if (lockFile == null)
            {
                var isFrameworkDependent = LockFileExtensions.IsFrameworkDependent(
                    inputs.RuntimeFrameworks,
                    inputs.IsSelfContained,
                    inputs.RuntimeIdentifier,
                    string.IsNullOrWhiteSpace(inputs.PlatformLibraryName));

                if (isFrameworkDependent != true)
                {
                    throw new ArgumentException(
                        $"{nameof(DependencyContextBuilder)} Does not support non FrameworkDependent without asset file. " +
                        $"runtimeFrameworks: {string.Join(",", inputs.RuntimeFrameworks.Select(r => r.ItemSpec))} " +
                        $"isSelfContained: {inputs.IsSelfContained} " +
                        $"runtimeIdentifier: {inputs.RuntimeIdentifier} " +
                        $"platformLibraryName: {inputs.PlatformLibraryName}");
                }

                if (inputs.PlatformLibraryName != null)
                {
                    throw new ArgumentException(
                        "Does not support non null PlatformLibraryName(TFM < 3) without asset file.");
                }

                yield return (inputs.RuntimeConfigPath, CreateRuntimeConfig(
                    inputs.RuntimeFrameworks.Select(r => new ProjectContext.RuntimeFramework(r)).ToArray(),
                    null,
                    isFrameworkDependent: true, new List<LockFileItem>()));
            }
            else
            {
                ProjectContext projectContext = lockFile.CreateProjectContext(
                    inputs.TargetFramework,
                    inputs.RuntimeIdentifier,
                    inputs.PlatformLibraryName,
                    inputs.RuntimeFrameworks,
                    inputs.IsSelfContained);

                yield return (inputs.RuntimeConfigPath, CreateRuntimeConfig(projectContext.RuntimeFrameworks,
                    projectContext.PlatformLibrary,
                    projectContext.IsFrameworkDependent,
                    projectContext.LockFile.PackageFolders));

                bool generateRuntimeConfigDevFile =
                    inputs.GenerateProbingPathsToRuntimeConfigDevFile || inputs.GenerateHotReloadRuntimeOptionsToRuntimeConfigDevFile;
                if (generateRuntimeConfigDevFile && !string.IsNullOrEmpty(inputs.RuntimeConfigDevPath))
                {
                    yield return (inputs.RuntimeConfigDevPath, CreateDevRuntimeConfig(projectContext.LockFile.PackageFolders));
                }
            }
        }

        public static JsonObject ReadUserRuntimeOptionsFile(string path)
        {
            return (JsonObject)JsonNode.Parse(
                File.ReadAllText(path),
                documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) ?? throw new JsonException();
        }

        /// <summary>Writes a configuration document to the physical <paramref name="path"/>.</summary>
        public static void Write(string path, JsonObject content, string newLine)
        {
            JsonWriterOptions options = new()
            {
                Indented = true,
                NewLine = newLine,
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            };

            using (FileStream stream = File.Create(path))
            using (Utf8JsonWriter writer = new(stream, options))
            {
                content.WriteTo(writer);
            }
        }

        /// <summary>Requires relative probing paths and writes them with forward slashes.</summary>
        public static void NormalizeProbingPaths(JsonObject content)
        {
            JsonNode value = content["runtimeOptions"]?["additionalProbingPaths"];
            if (value is null)
            {
                return;
            }

            if (value is not JsonArray paths)
            {
                throw new BuildErrorException(Strings.UnsupportedRuntimeConfigParameter, "additionalProbingPaths", value.ToJsonString());
            }

            for (int i = 0; i < paths.Count; i++)
            {
                if (paths[i] is not JsonValue item || !item.TryGetValue<string>(out string path) || string.IsNullOrEmpty(path) ||
                    path[0] is '/' or '\\' || (path.Length > 1 && path[1] == ':'))
                {
                    throw new BuildErrorException(Strings.UnsupportedRuntimeConfigParameter, "additionalProbingPaths", paths[i]?.ToJsonString() ?? "null");
                }

                paths[i] = JsonValue.Create(path.Replace('\\', '/').TrimEnd('/'));
            }
        }

        private JsonObject CreateRuntimeConfig(
            ProjectContext.RuntimeFramework[] runtimeFrameworks,
            LockFileTargetLibrary platformLibrary,
            bool isFrameworkDependent,
            IList<LockFileItem> packageFolders)
        {
            RuntimeConfig config = new()
            {
                RuntimeOptions = new RuntimeOptions()
            };

            AddFrameworks(
                config.RuntimeOptions,
                runtimeFrameworks,
                platformLibrary,
                isFrameworkDependent);
            AddUserRuntimeOptions(config.RuntimeOptions);

            // HostConfigurationOptions are added after AddUserRuntimeOptions so if there are
            // conflicts the HostConfigurationOptions win. The reasoning is that HostConfigurationOptions
            // can be changed using MSBuild properties, which can be specified at build time.
            AddHostConfigurationOptions(config.RuntimeOptions);

            if (inputs.WriteAdditionalProbingPathsToMainConfig)
            {
                AddAdditionalProbingPaths(config.RuntimeOptions, packageFolders);
            }

            return SerializeConfiguration(config);
        }

        private void AddFrameworks(RuntimeOptions runtimeOptions,
                                   ProjectContext.RuntimeFramework[] runtimeFrameworks,
                                   LockFileTargetLibrary lockFilePlatformLibrary,
                                   bool isFrameworkDependent)
        {
            runtimeOptions.Tfm = NuGetFramework.Parse(inputs.TargetFrameworkMoniker).GetShortFolderName();

            var frameworks = new List<RuntimeConfigFramework>();
            if (runtimeFrameworks == null || runtimeFrameworks.Length == 0)
            {
                // If the project is not targetting .NET Core, it will not have any platform library (and is marked as non-FrameworkDependent).
                if (lockFilePlatformLibrary != null)
                {
                    //  If there are no RuntimeFrameworks (which would be set in the ProcessFrameworkReferences task based
                    //  on FrameworkReference items), then use package resolved from MicrosoftNETPlatformLibrary for
                    //  the runtimeconfig
                    RuntimeConfigFramework framework = new()
                    {
                        Name = lockFilePlatformLibrary.Name,
                        Version = lockFilePlatformLibrary.Version.ToNormalizedString()
                    };

                    frameworks.Add(framework);
                }
            }
            else
            {
                HashSet<string> usedFrameworkNames = new(StringComparer.OrdinalIgnoreCase);
                foreach (var platformLibrary in runtimeFrameworks)
                {
                    //  In earlier versions of the SDK, we would exclude Microsoft.NETCore.App from the frameworks listed in the runtimeconfig file.
                    //  This was originally a workaround for a bug: https://github.com/dotnet/core-setup/issues/4947
                    //  We would only do this for framework-dependent apps, as the full list was required for self-contained apps.
                    //  As the bug is fixed, we now always include the Microsoft.NETCore.App framework by default for .NET Core 6 and higher
                    if (!inputs.AlwaysIncludeCoreFramework &&
                        runtimeFrameworks.Length > 1 &&
                        platformLibrary.Name.Equals("Microsoft.NETCore.App", StringComparison.OrdinalIgnoreCase) &&
                        isFrameworkDependent)
                    {
                        continue;
                    }

                    //  Don't add multiple entries for the same shared framework.
                    //  This is necessary if there are FrameworkReferences to different profiles
                    //  that map to the same shared framework.
                    if (!usedFrameworkNames.Add(platformLibrary.Name))
                    {
                        continue;
                    }

                    RuntimeConfigFramework framework = new()
                    {
                        Name = platformLibrary.Name,
                        Version = platformLibrary.Version
                    };

                    frameworks.Add(framework);
                }
            }

            if (isFrameworkDependent)
            {
                runtimeOptions.RollForward = inputs.RollForward;

                //  If there is only one runtime framework, then it goes in the framework property of the json
                //  If there are multiples, then we leave the framework property unset and put the list in
                //  the frameworks property.
                if (frameworks.Count == 1)
                {
                    runtimeOptions.Framework = frameworks[0];
                }
                else
                {
                    runtimeOptions.Frameworks = frameworks;
                }
            }
            else if (inputs.WriteIncludedFrameworks)
            {
                //  Self-contained apps don't have framework references, instead write the frameworks
                //  into the includedFrameworks property.
                runtimeOptions.IncludedFrameworks = frameworks;
            }
        }

        private void AddUserRuntimeOptions(RuntimeOptions runtimeOptions)
        {
            JsonObject runtimeOptionsFromProject = readUserRuntimeOptions();
            if (runtimeOptionsFromProject == null)
            {
                return;
            }

            foreach (KeyValuePair<string, JsonNode> runtimeOption in runtimeOptionsFromProject)
            {
                runtimeOptions.RawOptions.Add(runtimeOption.Key, runtimeOption.Value);
            }
        }

        private void AddHostConfigurationOptions(RuntimeOptions runtimeOptions)
        {
            if (inputs.HostConfigurationOptions == null || !inputs.HostConfigurationOptions.Any())
            {
                return;
            }

            JsonObject configProperties = GetConfigProperties(runtimeOptions);

            foreach (var hostConfigurationOption in inputs.HostConfigurationOptions)
            {
                configProperties[hostConfigurationOption.ItemSpec] = GetConfigPropertyValue(hostConfigurationOption);
            }
        }

        private static JsonObject GetConfigProperties(RuntimeOptions runtimeOptions)
        {
            if (!runtimeOptions.RawOptions.TryGetValue("configProperties", out JsonNode configProperties)
                || configProperties is not JsonObject)
            {
                configProperties = new JsonObject();
                runtimeOptions.RawOptions["configProperties"] = configProperties;
            }

            return (JsonObject)configProperties;
        }

        private static JsonNode GetConfigPropertyValue(DepsItem hostConfigurationOption)
        {
            string valueString = hostConfigurationOption.GetMetadata("Value");

            if (bool.TryParse(valueString, out bool boolValue))
            {
                return JsonValue.Create(boolValue);
            }

            if (int.TryParse(valueString, out int intValue))
            {
                return JsonValue.Create(intValue);
            }

            return JsonValue.Create(valueString);
        }

        private JsonObject CreateDevRuntimeConfig(IList<LockFileItem> packageFolders)
        {
            RuntimeConfig devConfig = new()
            {
                RuntimeOptions = new RuntimeOptions()
            };

            if (inputs.GenerateProbingPathsToRuntimeConfigDevFile)
            {
                AddAdditionalProbingPaths(devConfig.RuntimeOptions, packageFolders);
            }

            if (inputs.GenerateHotReloadRuntimeOptionsToRuntimeConfigDevFile)
            {
                JsonObject configProperties = GetConfigProperties(devConfig.RuntimeOptions);
                configProperties["System.Reflection.Metadata.MetadataUpdater.IsSupported"] = true;
                configProperties["System.StartupHookProvider.IsSupported"] = true;
            }

            return SerializeConfiguration(devConfig);
        }

        private void AddAdditionalProbingPaths(RuntimeOptions runtimeOptions, IList<LockFileItem> packageFolders)
        {
            if (runtimeOptions.AdditionalProbingPaths == null)
            {
                runtimeOptions.AdditionalProbingPaths = new List<string>();
            }

            // Add the specified probing paths first so they are probed first
            if (inputs.AdditionalProbingPaths?.Any() == true)
            {
                foreach (var additionalProbingPath in inputs.AdditionalProbingPaths)
                {
                    runtimeOptions.AdditionalProbingPaths.Add(additionalProbingPath.ItemSpec);
                }
            }

            foreach (var packageFolder in packageFolders)
            {
                // DotNetHost doesn't handle additional probing paths with a trailing slash
                runtimeOptions.AdditionalProbingPaths.Add(EnsureNoTrailingDirectorySeparator(packageFolder.Path));
            }
        }

        private static string EnsureNoTrailingDirectorySeparator(string path)
        {
            if (!string.IsNullOrEmpty(path))
            {
                char lastChar = path[path.Length - 1];
                if (lastChar == Path.DirectorySeparatorChar)
                {
                    path = path.Substring(0, path.Length - 1);
                }
            }

            return path;
        }

        private static JsonObject SerializeConfiguration(RuntimeConfig value)
        {
            // Explicit nodes keep the existing property order without trim/AOT-unsafe reflection.
            return new JsonObject
            {
                ["runtimeOptions"] = SerializeRuntimeOptions(value.RuntimeOptions)
            };
        }

        private static JsonObject SerializeRuntimeOptions(RuntimeOptions runtimeOptions)
        {
            // Declared properties are emitted in declaration order. Null values are omitted.
            JsonObject json = new();

            if (runtimeOptions.Tfm != null)
            {
                json["tfm"] = runtimeOptions.Tfm;
            }

            if (runtimeOptions.RollForward != null)
            {
                json["rollForward"] = runtimeOptions.RollForward;
            }

            if (runtimeOptions.Framework != null)
            {
                json["framework"] = SerializeFramework(runtimeOptions.Framework);
            }

            if (runtimeOptions.Frameworks != null)
            {
                json["frameworks"] = SerializeFrameworks(runtimeOptions.Frameworks);
            }

            if (runtimeOptions.IncludedFrameworks != null)
            {
                json["includedFrameworks"] = SerializeFrameworks(runtimeOptions.IncludedFrameworks);
            }

            if (runtimeOptions.AdditionalProbingPaths != null)
            {
                JsonArray probingPaths = new();
                foreach (string probingPath in runtimeOptions.AdditionalProbingPaths)
                {
                    // Cast to JsonNode so the non-generic Add overload is used; the generic
                    // JsonArray.Add<T> is annotated as trim/AOT unsafe (IL2026/IL3050).
                    probingPaths.Add((JsonNode)probingPath);
                }

                json["additionalProbingPaths"] = probingPaths;
            }

            // RawOptions is the extension-data bag; its entries are written as direct children of
            // runtimeOptions, after the declared properties. Clone each value so it can be
            // re-parented into this document regardless of where it originated.
            foreach (KeyValuePair<string, JsonNode> rawOption in runtimeOptions.RawOptions)
            {
                json[rawOption.Key] = rawOption.Value?.DeepClone();
            }

            return json;
        }

        private static JsonArray SerializeFrameworks(List<RuntimeConfigFramework> frameworks)
        {
            JsonArray array = new();

            foreach (RuntimeConfigFramework framework in frameworks)
            {
                // Cast to JsonNode to use the non-generic Add overload (the generic
                // JsonArray.Add<T> is annotated as trim/AOT unsafe).
                array.Add((JsonNode)SerializeFramework(framework));
            }

            return array;
        }

        private static JsonObject SerializeFramework(RuntimeConfigFramework framework)
        {
            JsonObject json = new();

            if (framework.Name != null)
            {
                json["name"] = framework.Name;
            }

            if (framework.Version != null)
            {
                json["version"] = framework.Version;
            }

            return json;
        }
    }
}
