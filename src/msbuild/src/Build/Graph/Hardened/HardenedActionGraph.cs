// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Build.BackEnd;
using Microsoft.Build.BackEnd.Logging;
using Microsoft.Build.Collections;
using Microsoft.Build.Construction;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Exceptions;
using Microsoft.Build.Execution;
using Microsoft.Build.Framework;
using Microsoft.Build.Shared;
using TaskItem = Microsoft.Build.Execution.ProjectItemInstance.TaskItem;
#if NETFRAMEWORK
using Path = Microsoft.IO.Path;
#else
using Path = System.IO.Path;
#endif

namespace Microsoft.Build.Graph.Hardened;

internal sealed class HardenedActionGraph
{
    internal const string HostOSProperty = "MSBuildGraphHostOS";
    internal const string HostArchitectureProperty = "MSBuildGraphHostArchitecture";
    internal const string HostRuntimeIdentifierProperty = "MSBuildGraphHostRuntimeIdentifier";
    internal const string RequiredOutputDirectoryItem = "_MSBuildRequiredOutputDirectory";
    internal const string ProducedFileItem = "_MSBuildActionOutput";

    private static readonly HashSet<string> s_intrinsicFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "Add", "Subtract", "Multiply", "Divide", "Modulo", "BitwiseAnd", "BitwiseOr",
        "BitwiseXor", "BitwiseNot", "LeftShift", "RightShift", "Escape", "Unescape",
        "EnsureTrailingSlash", "ValueOrDefault", "NormalizePath", "NormalizeDirectory",
        "VersionEquals", "VersionNotEquals", "VersionGreaterThan", "VersionGreaterThanOrEquals",
        "VersionLessThan", "VersionLessThanOrEquals",
        "GetTargetFrameworkIdentifier", "GetTargetFrameworkVersion", "IsTargetFrameworkCompatible",
        "GetTargetPlatformIdentifier", "GetTargetPlatformVersion", "FilterTargetFrameworks",
        nameof(IntrinsicFunctions.IsOSPlatform),
    };

    internal static string GetHostOS(string? value, IElementLocation location)
    {
        string hostOS =
            string.Equals(value, "windows", StringComparison.OrdinalIgnoreCase) ? "windows" :
            string.Equals(value, "linux", StringComparison.OrdinalIgnoreCase) ? "linux" :
            string.Equals(value, "osx", StringComparison.OrdinalIgnoreCase) ? "osx" :
            string.Equals(value, "freebsd", StringComparison.OrdinalIgnoreCase) ? "freebsd" :
            string.Empty;
        if (hostOS.Length == 0)
        {
            ProjectErrorUtilities.ThrowInvalidProject(
                location, "HardenedGraphUnsupportedConstruct",
                "missing or unsupported global MSBuildGraphHostOS; supply windows, linux, osx, or freebsd",
                "action graph construction");
        }

        return hostOS;
    }

    internal static Architecture GetHostArchitecture(string? value, IElementLocation location)
    {
        if (!Enum.TryParse(value, ignoreCase: true, out Architecture architecture) ||
            !string.Equals(value, Enum.GetName(typeof(Architecture), architecture), StringComparison.OrdinalIgnoreCase))
        {
            ProjectErrorUtilities.ThrowInvalidProject(
                location, "HardenedGraphUnsupportedConstruct",
                "missing or unsupported global MSBuildGraphHostArchitecture; supply a named System.Runtime.InteropServices.Architecture value",
                "action graph construction");
        }

        return architecture;
    }

    internal static string GetHostRuntimeIdentifier(string? value, IElementLocation location)
    {
        bool valid = !string.IsNullOrEmpty(value);
        foreach (char character in value ?? string.Empty)
        {
            if (character is not (>= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '.' or '-' or '_'))
            {
                valid = false;
                break;
            }
        }

        if (!valid)
        {
            ProjectErrorUtilities.ThrowInvalidProject(
                location, "HardenedGraphUnsupportedConstruct",
                "missing or unsupported global MSBuildGraphHostRuntimeIdentifier; supply a nonempty RID containing only ASCII letters, digits, '.', '-', or '_'",
                "action graph construction");
        }

        return value!;
    }

    internal static bool IsHostContextProperty(string name)
        => MSBuildNameIgnoreCaseComparer.Default.Equals(name, HostOSProperty) ||
           MSBuildNameIgnoreCaseComparer.Default.Equals(name, HostArchitectureProperty) ||
           MSBuildNameIgnoreCaseComparer.Default.Equals(name, HostRuntimeIdentifierProperty);

    internal static bool IsAllowedFunction(Type receiver, string member)
    {
        string name = receiver.FullName ?? "";
        if (HardenedTargetValidator.IsProhibitedFunction(name.AsSpan(), member.AsSpan()))
        {
            return false;
        }

        return receiver.IsPrimitive || receiver.IsEnum ||
            (receiver.IsArray && string.Equals(member, nameof(Array.GetValue), StringComparison.OrdinalIgnoreCase)) ||
            name is "System.String" or "System.Math" or "System.MathF" or "System.Convert" or
                "System.Decimal" or "System.Version" or "System.Guid" or "System.DateTime" or
                "System.DateTimeOffset" or "System.TimeSpan" or "System.IO.Path" ||
            (receiver == typeof(RuntimeInformation) &&
                (string.Equals(member, nameof(RuntimeInformation.ProcessArchitecture), StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(member, "RuntimeIdentifier", StringComparison.OrdinalIgnoreCase))) ||
            (receiver == typeof(IntrinsicFunctions) && s_intrinsicFunctions.Contains(member));
    }

    private readonly string _destination;
    private readonly string _host;
    private readonly string _dotnet;
    private readonly string _nativeHost;
    private readonly NativeTaskHostCatalog? _nativeCatalog;
    private readonly ActionReadSandbox? _readSandbox;
    private readonly string _directory;
    private readonly string _hostOS;
    private readonly Architecture _hostArchitecture;
    private readonly string _hostRuntimeIdentifier;
    private readonly Dictionary<string, string> _environment;
    private readonly List<ActionInvocation> _actions;
    private readonly Dictionary<string, ElementLocation> _requiredOutputDirectories;
    private readonly Dictionary<int, HardenedTargetValidator> _validators;
    private readonly ElementLocation _location;

    internal HardenedActionGraph(ProjectInstance project, TaskEnvironment environment, HardenedActionGraph? parent = null)
    {
        _location = project.ProjectFileLocation;
        _directory = project.Directory;
        Require(project.GlobalProperties.ContainsKey(HostOSProperty),
            $"{HostOSProperty} not supplied as a global construction input");
        _hostOS = GetHostOS(project.GlobalProperties[HostOSProperty], _location);
        Require(project.GlobalProperties.ContainsKey(HostArchitectureProperty),
            $"{HostArchitectureProperty} not supplied as a global construction input");
        _hostArchitecture = GetHostArchitecture(project.GlobalProperties[HostArchitectureProperty], _location);
        Require(project.GlobalProperties.ContainsKey(HostRuntimeIdentifierProperty),
            $"{HostRuntimeIdentifierProperty} not supplied as a global construction input");
        _hostRuntimeIdentifier = GetHostRuntimeIdentifier(project.GlobalProperties[HostRuntimeIdentifierProperty], _location);
        Require(project.GlobalProperties.ContainsKey("MSBuildEmitActionGraph"),
            "MSBuildEmitActionGraph set inside a project instead of as a global property");
        Require(Path.IsPathRooted(project.GetPropertyValue("MSBuildEmitActionGraph")),
            "a nonabsolute MSBuildEmitActionGraph destination");
        _destination = Path.GetFullPath(project.GetPropertyValue("MSBuildEmitActionGraph"));
        _host = project.GetPropertyValue("MSBuildActionTaskHost");
        _dotnet = project.GetPropertyValue("MSBuildActionDotNetHost");
        _nativeHost = project.GetPropertyValue("MSBuildNativeActionTaskHost");
        Dictionary<string, string> actionEnvironment = new(StringComparer.Ordinal);
        foreach (string name in ExpressionShredder.SplitSemiColonSeparatedList(project.GetPropertyValue("MSBuildActionEnvironment")))
        {
            string? value = environment.GetEnvironmentVariable(name);
            Require(value is not null, $"missing explicitly selected environment variable '{name}'");
            actionEnvironment.Add(name, value!);
        }

        _environment = actionEnvironment;
        foreach (string variable in new[] { "MSBUILD_ACTION_STAGING_ROOT",
            "MSBUILD_ACTION_BROKER_LAUNCHER", "MSBUILD_ACTION_BROKER_SOCKET" })
        {
            Require(!_environment.ContainsKey(variable),
                $"the launcher-owned {variable} in the captured task environment");
        }
        _readSandbox = ActionReadSandbox.Create(project, _environment, parent?._readSandbox);
        if (parent is not null)
        {
            Require(FileUtilities.PathsEqual(_destination, parent._destination) &&
                FileUtilities.PathsEqual(_host, parent._host) &&
                FileUtilities.PathsEqual(_dotnet, parent._dotnet) &&
                _nativeHost == parent._nativeHost &&
                _hostOS == parent._hostOS &&
                _hostArchitecture == parent._hostArchitecture &&
                _hostRuntimeIdentifier == parent._hostRuntimeIdentifier,
                "a child project changing action graph destination, hosts, or host context");
            Require(_environment.Count == parent._environment.Count,
                "a child project changing the action environment");
            foreach (KeyValuePair<string, string> variable in _environment)
            {
                Require(parent._environment.TryGetValue(variable.Key, out string? value) && value == variable.Value,
                    "a child project changing the action environment");
            }
            Require(_readSandbox?.Configuration == parent._readSandbox?.Configuration,
                "a child project changing the action read sandbox");
        }

        _actions = parent?._actions ?? [];
        _requiredOutputDirectories = parent?._requiredOutputDirectories ?? new(FileUtilities.PathComparer);
        _validators = parent?._validators ?? [];
        Require(!NativeMethodsShared.IsWindows, "Windows action command quoting");
        if (parent is null)
        {
            Require(Path.IsPathRooted(_host) && File.Exists(_host), "a missing or nonabsolute MSBuildActionTaskHost");
            Require(Path.IsPathRooted(_dotnet) && File.Exists(_dotnet), "a missing or nonabsolute MSBuildActionDotNetHost");
            if (_nativeHost.Length != 0)
            {
                Require(Path.IsPathRooted(_nativeHost) && File.Exists(_nativeHost) && File.Exists(_nativeHost + ".json"),
                    "a missing or nonabsolute MSBuildNativeActionTaskHost or its catalog");
                _nativeCatalog = new NativeTaskHostCatalog(_nativeHost);
            }
        }
        else
        {
            _nativeCatalog = parent._nativeCatalog;
        }
    }

    internal TaskEnvironment CreateConstructionEnvironment()
        => TaskEnvironment.CreateWithProjectDirectoryAndEnvironment(
            _directory, _environment);

    internal HardenedTargetValidator GetValidator(int configurationId)
    {
        if (!_validators.TryGetValue(configurationId, out HardenedTargetValidator? validator))
        {
            validator = new HardenedTargetValidator();
            _validators.Add(configurationId, validator);
        }

        return validator;
    }

    internal void RequireOutputDirectories(IEnumerable<ProjectItemInstance> directories, ElementLocation location)
    {
        foreach (ProjectItemInstance directory in directories)
        {
            string path = Path.TrimEndingDirectorySeparator(CanonicalPath(directory.EvaluatedInclude, location));
            if (!_requiredOutputDirectories.ContainsKey(path))
            {
                _requiredOutputDirectories.Add(path, location);
            }
        }
    }

    internal IEnumerable<string> GetProducedFiles()
    {
        foreach (ActionInvocation action in _actions)
        {
            foreach (string output in action.Outputs)
            {
                yield return output;
            }
            foreach (TreeOutput tree in action.Trees)
            {
                yield return tree.Receipt;
            }
        }
    }

    // Capture both concrete parameter interpretations; only the executor knows the parameter types.
    internal bool Record(ProjectInstance project, ProjectTaskInstance node, ItemBucket bucket, LoggingContext loggingContext, ITaskHost? hostObject)
    {
        Dictionary<string, (string, ElementLocation)> expressions = new(node.ParametersForBuild, MSBuildNameIgnoreCaseComparer.Default);
        Require(expressions.TryGetValue("DeclaredInputs", out var input), "missing DeclaredInputs", node.Location);
        Require(expressions.TryGetValue("DeclaredOutputs", out var output), "missing DeclaredOutputs", node.Location);
        ITaskItem[] inputItems = [.. bucket.Expander.ExpandIntoTaskItemsLeaveEscaped(input.Item1, ExpanderOptions.ExpandAll, input.Item2)];
        string[] inputs = Paths(inputItems);
        HashSet<string> requiredProducers = new(FileUtilities.PathComparer);
        for (int i = 0; i < inputItems.Length; i++)
        {
            string value = inputItems[i].GetMetadata("RequireProducer");
            Require(value.Length == 0 || value.Equals("true", StringComparison.OrdinalIgnoreCase) ||
                value.Equals("false", StringComparison.OrdinalIgnoreCase),
                $"invalid RequireProducer metadata '{value}'", node.Location);
            if (value.Equals("true", StringComparison.OrdinalIgnoreCase))
            {
                requiredProducers.Add(inputs[i]);
            }
        }
        string[] outputs = Paths([.. bucket.Expander.ExpandIntoTaskItemsLeaveEscaped(output.Item1, ExpanderOptions.ExpandAll, output.Item2)]);
        List<TreeOutput> trees = [];
        if (expressions.TryGetValue("DeclaredOutputTrees", out var treeExpression))
        {
            foreach (ITaskItem tree in bucket.Expander.ExpandIntoTaskItemsLeaveEscaped(
                treeExpression.Item1, ExpanderOptions.ExpandAll, treeExpression.Item2))
            {
                Require(Path.IsPathFullyQualified(tree.ItemSpec) &&
                    Path.IsPathFullyQualified(tree.GetMetadata("ArchiveFile")) &&
                    Path.IsPathFullyQualified(tree.GetMetadata("DyndepFile")) &&
                    Path.IsPathFullyQualified(tree.GetMetadata("ReceiptFile")),
                    "nonabsolute compiler output-tree paths", node.Location);
                string root = Path.TrimEndingDirectorySeparator(CanonicalPath(tree.ItemSpec, node.Location));
                string archive = CanonicalPath(tree.GetMetadata("ArchiveFile"), node.Location);
                string dyndep = CanonicalPath(tree.GetMetadata("DyndepFile"), node.Location);
                string receipt = CanonicalPath(tree.GetMetadata("ReceiptFile"), node.Location);
                Require(Path.GetDirectoryName(root) is not null, $"filesystem-root tree '{root}'", node.Location);
                Require(Array.Exists(outputs, path => FileUtilities.PathsEqual(path, archive)) &&
                    Array.Exists(outputs, path => FileUtilities.PathsEqual(path, dyndep)),
                    "tree archive and dyndep absent from DeclaredOutputs", node.Location);
                Require(!Array.Exists(outputs, path => FileUtilities.PathsEqual(path, receipt)),
                    "tree receipt also declared as a compiler output", node.Location);
                trees.Add(new(root, archive, dyndep, receipt));
            }
        }

        if (inputs.Length == 0 && outputs.Length == 0)
        {
            return false;
        }

        Require(outputs.Length != 0, "a file-I/O action without outputs", node.Location);
        Require(node.Outputs.Count == 0, "Output mappings on file-I/O actions", node.Location);
        Require(hostObject is null, "task host objects", node.Location);
        TaskHostParameters identity = TaskBuilder.GatherTaskIdentityParameters(node, bucket.Expander);
        bool registered = project.TaskRegistry.TryGetRegisteredTaskForAction(
            node.Name, identity, true, loggingContext, out AssemblyLoadInfo assembly, out string typeName);
        if (!registered)
        {
            registered = project.TaskRegistry.TryGetRegisteredTaskForAction(
                node.Name, identity, false, loggingContext, out assembly, out typeName);
        }

        if (!registered && TaskClassRegistry.TryGetRegistration(node.Name, out TaskClassRegistration? registration) &&
            registration.TryGetLoadedTypeWithoutConstruction(out LoadedType? loaded))
        {
            assembly = AssemblyLoadInfo.Create(null, loaded.Type.Assembly.Location);
            typeName = loaded.Type.FullName!;
        }

        Require(assembly is not null && !string.IsNullOrEmpty(assembly.AssemblyFile),
            "a task without an explicit assembly registration, a custom task factory, or specialized hosting", node.Location);
        string taskAssembly = CanonicalPath(assembly!.AssemblyFile, node.Location);
        Require(trees.Count == 0 || (trees.Count == 1 &&
            typeName == "Microsoft.CodeAnalysis.BuildTasks.CompileManaged"),
            "output trees outside the single-tree CompileManaged profile", node.Location);
        foreach (string path in outputs)
        {
            Require(!Directory.Exists(path), $"directory output '{path}'", node.Location);
        }

        using MemoryStream stream = new();
        using (Utf8JsonWriter json = new(stream))
        {
            json.WriteStartObject();
            json.WriteNumber("version", 2);
            json.WriteString("taskAssembly", taskAssembly);
            json.WriteString("taskType", typeName);
            json.WriteString("workingDirectory", _directory);
            json.WriteString("projectFile", node.Location.File);
            json.WriteNumber("lineNumber", node.Location.Line);
            json.WriteNumber("columnNumber", node.Location.Column);
            json.WriteStartObject("environment");
            foreach (string name in SortedKeys(_environment))
            {
                json.WriteString(name, _environment[name]);
            }

            json.WriteEndObject();
            json.WriteStartObject("parameters");
            foreach (string name in SortedKeys(expressions))
            {
                json.WritePropertyName(name);
                (string expression, ElementLocation location) = expressions[name];
                json.WriteStartObject();
                json.WriteString("scalar", bucket.Expander.ExpandIntoStringAndUnescape(expression, ExpanderOptions.ExpandAll, location));
                json.WritePropertyName("items");
                IList<TaskItem>? items = null;
                try
                {
                    items = bucket.Expander.ExpandIntoTaskItemsLeaveEscaped(expression, ExpanderOptions.ExpandAll, location);
                }
                catch (InvalidProjectFileException)
                {
                    // A valid scalar expression need not be a valid item-vector expression.
                }

                if (items is null)
                {
                    json.WriteNullValue();
                }
                else
                {
                    json.WriteStartArray();
                    foreach (TaskItem item in items)
                    {
                        WriteItem(json, item);
                    }

                    json.WriteEndArray();
                }

                json.WriteEndObject();
            }

            json.WriteEndObject();
            json.WriteEndObject();
        }

        _actions.Add(new(stream.ToArray(), [.. inputs, taskAssembly], outputs, taskAssembly, typeName, [.. trees], requiredProducers));
        return true;
    }

    internal Publication PreparePublication()
    {
        HashSet<string> treeRoots = new(FileUtilities.PathComparer);
        foreach (ActionInvocation action in _actions)
        {
            foreach (TreeOutput tree in action.Trees)
            {
                treeRoots.Add(tree.Root);
            }
        }

        Dictionary<string, int> producers = new(FileUtilities.PathComparer);
        Dictionary<string, string> ownedByTrimmed = new(FileUtilities.PathComparer);
        Dictionary<string, string> outputAncestors = new(FileUtilities.PathComparer);
        for (int i = 0; i < _actions.Count; i++)
        {
            foreach (string output in _actions[i].OwnedPaths())
            {
                if (TryFindConflict(output, ownedByTrimmed, outputAncestors, out string? existing))
                {
                    Require(false, $"conflicting outputs '{existing}' and '{output}'");
                }

                if (Conflicts(output, _destination) || Conflicts(output, _destination + ".actions") ||
                    (IsBuildXL && Conflicts(output, BuildXLObjectDirectory)))
                {
                    Require(false, $"task output '{output}' overlapping graph metadata");
                }

                producers.Add(output, i);
                string trimmed = Path.TrimEndingDirectorySeparator(output);
                ownedByTrimmed[trimmed] = output;
                for (string? parent = Path.GetDirectoryName(trimmed); parent is not null && parent.Length > 0; parent = Path.GetDirectoryName(parent))
                {
                    if (outputAncestors.ContainsKey(parent))
                    {
                        break;
                    }

                    outputAncestors.Add(parent, output);
                }
            }
        }

        foreach (KeyValuePair<string, ElementLocation> requirement in _requiredOutputDirectories)
        {
            if (!outputAncestors.ContainsKey(requirement.Key) && !treeRoots.Contains(requirement.Key))
            {
                Require(false,
                    $"directory requirement '{requirement.Key}' without a declared file output beneath it; standalone directory effects are unsupported",
                    requirement.Value);
            }
        }

        HashSet<string> verifiedExternalInputs = new(FileUtilities.PathComparer);
        for (int i = 0; i < _actions.Count; i++)
        {
            foreach (string input in _actions[i].ContentInputs(producers))
            {
                if (producers.TryGetValue(input, out int producer))
                {
                    if (treeRoots.Contains(input))
                    {
                        Require(false, $"directory-tree input '{input}'");
                    }

                    if (producer >= i)
                    {
                        Require(false, $"in-place, cyclic, or forward-produced input '{input}'");
                    }
                }
                else
                {
                    if (_actions[i].RequiredProducers.Contains(input))
                    {
                        Require(false, $"input '{input}' requiring a declared producer");
                    }

                    if (verifiedExternalInputs.Add(input))
                    {
                        if (!File.Exists(input) || Directory.Exists(input))
                        {
                            Require(false, $"missing regular-file input '{input}'");
                        }

                        if (TryFindConflict(input, ownedByTrimmed, outputAncestors, out string? conflictingOutput))
                        {
                            Require(false, $"overlapping input/output paths '{input}' and '{conflictingOutput}'");
                        }
                    }
                }
            }
        }

        string manifestDirectory = _destination + ".actions";
        List<(string Path, byte[] Contents)> manifests = [];
        Dictionary<string, string[]> toolDirectories = new(FileUtilities.PathComparer);
        PlannedAction[] planned = new PlannedAction[_actions.Count];
        for (int i = 0; i < _actions.Count; i++)
        {
            ActionInvocation action = _actions[i];
            using SHA256 hash = SHA256.Create();
            string digest = BitConverter.ToString(hash.ComputeHash(action.Contents)).Replace("-", "").ToLowerInvariant();
            string manifest = Path.Combine(manifestDirectory, $"{i}-{digest}.json");
            manifests.Add((manifest, action.Contents));
            bool native = !producers.ContainsKey(action.Assembly) && action.Trees.Length == 0 &&
                _nativeCatalog?.Supports(action.TaskType, action.Assembly, producers) == true;
            List<string> inputs = [.. action.ContentInputs(producers)];
            HashSet<string> tools = new(FileUtilities.PathComparer);
            if (native)
            {
                tools.Add(_nativeHost);
                tools.Add(_nativeHost + ".json");
            }
            else
            {
                tools.Add(_host);
                tools.Add(_dotnet);
                AddToolDirectory(tools, Path.GetDirectoryName(_host)!, toolDirectories);
            }
            if (!producers.ContainsKey(action.Assembly))
            {
                AddToolDirectory(tools, Path.GetDirectoryName(action.Assembly)!, toolDirectories);
            }
            List<string> sortedTools = [.. tools];
            sortedTools.Sort(StringComparer.Ordinal);
            string? policy = null;
            if (_readSandbox is not null)
            {
                policy = manifest + ".landlock";
                manifests.Add((policy, _readSandbox.Policy(inputs, sortedTools, manifest, native ? _nativeHost : _dotnet)));
                tools.Add(_readSandbox.Launcher);
                foreach (string image in _readSandbox.ImageFiles)
                {
                    tools.Add(image);
                }

                tools.Add(policy);
                sortedTools = [.. tools];
                sortedTools.Sort(StringComparer.Ordinal);
            }

            planned[i] = new(action, manifest, native, inputs, sortedTools, policy);
        }

        return IsBuildXL ? PrepareBuildXL(planned, producers, manifests) : PrepareNinja(planned, manifests);
    }

    private bool IsBuildXL => _destination.EndsWith(".dsc", StringComparison.OrdinalIgnoreCase);

    // BuildXL's default object, cache and log layout beside its configuration file.
    private string BuildXLObjectDirectory => Path.Combine(Path.GetDirectoryName(_destination)!, "Out");

    private Publication PrepareNinja(PlannedAction[] planned, List<(string Path, byte[] Contents)> manifests)
    {
        StringBuilder ninja = new("ninja_required_version = 1.10\n");
        ninja.Append("msbuild_construction_host_os = ").Append(_hostOS).Append('\n');
        ninja.Append("msbuild_construction_host_architecture = ").Append(_hostArchitecture.ToString().ToLowerInvariant()).Append('\n');
        ninja.Append("msbuild_construction_host_runtime_identifier = ").Append(_hostRuntimeIdentifier).Append("\n\n");
        List<string> allOutputs = [];
        List<string> treeManifests = [];
        for (int i = 0; i < planned.Length; i++)
        {
            PlannedAction plan = planned[i];
            ActionInvocation action = plan.Action;
            string rule = "action_" + i.ToString(CultureInfo.InvariantCulture);
            ninja.Append("rule ").Append(rule).Append("\n  command = ");
            if (plan.Policy is not null)
            {
                ninja.Append(Command(_readSandbox!.Launcher)).Append(" --policy ")
                    .Append(Command(plan.Policy)).Append(" -- ");
            }
            if (plan.Native)
            {
                ninja.Append(Command(_nativeHost));
            }
            else
            {
                ninja.Append(Command(_dotnet)).Append(' ').Append(Command(_host));
            }
            ninja.Append(" --invocation ").Append(Command(plan.Manifest)).Append('\n');
            ninja.Append("build");
            AppendPaths(ninja, action.Outputs);
            ninja.Append(": ").Append(rule);
            AppendPaths(ninja, plan.Inputs);
            ninja.Append(" | ").Append(EscapePath(plan.Manifest));
            AppendPaths(ninja, plan.Tools);
            ninja.Append("\n\n");
            foreach (TreeOutput tree in action.Trees)
            {
                treeManifests.Add(plan.Manifest);
                string treeRule = rule + "_tree";
                ninja.Append("rule ").Append(treeRule).Append("\n  command = ")
                    .Append(Command(_dotnet)).Append(' ').Append(Command(_host))
                    .Append(" --materialize-tree ").Append(Command(plan.Manifest)).Append(' ')
                    .Append(Command(tree.Root)).Append("\n  restat = 1\nbuild");
                AppendPaths(ninja, [tree.Receipt]);
                ninja.Append(": ").Append(treeRule);
                AppendPaths(ninja, [tree.Archive]);
                ninja.Append(" |");
                AppendPaths(ninja, [tree.Dyndep, plan.Manifest, .. plan.Tools]);
                ninja.Append("\n  dyndep = ").Append(EscapePath(tree.Dyndep)).Append("\n\n");
                allOutputs.Add(tree.Receipt);
            }
            allOutputs.AddRange(action.Outputs);
        }

        if (allOutputs.Count != 0)
        {
            string cleanOutput = Path.Combine(_destination + ".actions", "clean");
            ninja.Append("rule msbuild_clean\n  command = ");
            if (treeManifests.Count != 0)
            {
                ninja.Append(Command(_dotnet)).Append(' ').Append(Command(_host)).Append(" --clean-trees");
                foreach (string manifest in treeManifests)
                {
                    ninja.Append(' ').Append(Command(manifest));
                }
                ninja.Append(" && ");
            }
            ninja.Append("ninja -f ").Append(Command(_destination)).Append(" -t clean")
                .Append("\n  description = Cleaning declared outputs\nbuild ").Append(EscapePath(cleanOutput))
                .Append(": msbuild_clean");
            if (treeManifests.Count != 0)
            {
                ninja.Append(" |");
                AppendPaths(ninja, treeManifests);
            }
            ninja.Append("\nbuild clean: phony ").Append(EscapePath(cleanOutput)).Append("\n\n");
            ninja.Append("default");
            AppendPaths(ninja, allOutputs);
            ninja.Append('\n');
        }

        return new Publication(_destination, [(_destination, ninja.ToString())], manifests);
    }

    // Emits a BuildXL configuration and a DScript spec with one Transformer.execute pip per action.
    // Actions are already topologically ordered, so consumers reference earlier producers' outputs.
    private Publication PrepareBuildXL(PlannedAction[] planned, Dictionary<string, int> producers,
        List<(string Path, byte[] Contents)> manifests)
    {
        // BuildXL monitors every action's file accesses and fails on undeclared reads, so the
        // Landlock launcher, whose staging writes BuildXL would block, is not nested inside it.
        Require(_readSandbox is null, "the Landlock read sandbox with a BuildXL (.dsc) graph; BuildXL monitors action file access itself");
        string specPath = Path.Combine(_destination + ".actions", "graph.dsc");
        StringBuilder spec = new("import {Cmd, Transformer} from \"Sdk.Transformers\";\n\n");
        HashSet<string> outputDirectories = new(FileUtilities.PathComparer);
        Dictionary<string, string> toolSets = new(StringComparer.Ordinal);
        bool managed = false;
        bool native = false;
        foreach (PlannedAction plan in planned)
        {
            managed |= !plan.Native;
            native |= plan.Native;
        }

        if (managed)
        {
            spec.Append("const runtime = Transformer.sealSourceDirectory(").Append(PathLiteral('d', DotNetRoot()))
                .Append(", Transformer.SealSourceDirectoryOption.allDirectories);\n");
            AppendTool(spec, "managedHost", _dotnet);
        }

        if (native)
        {
            AppendTool(spec, "nativeHost", _nativeHost);
        }

        spec.Append('\n');
        for (int i = 0; i < planned.Length; i++)
        {
            PlannedAction plan = planned[i];
            ActionInvocation action = plan.Action;
            string toolSet = ToolSet(spec, plan.Tools, i, producers, toolSets);
            List<string> arguments = plan.Native ? [] : [_host];
            arguments.AddRange(["--invocation", plan.Manifest, "--direct-publication"]);
            List<string> dependencies = [toolSet, PathLiteral('f', plan.Manifest)];
            foreach (string input in plan.Inputs)
            {
                dependencies.Add(Reference(input, i, producers));
            }

            List<string> outputs = [];
            foreach (string output in action.Outputs)
            {
                outputDirectories.Add(Path.GetDirectoryName(output)!);
                outputs.Add(PathLiteral('p', output));
            }

            string name = "a" + i.ToString(CultureInfo.InvariantCulture);
            AppendPip(spec, name, plan.Native ? "nativeHost" : "managedHost",
                $"{TaskName(action.TaskType)} {action.Outputs[0]}", arguments, !plan.Native, dependencies, outputs);
            for (int t = 0; t < action.Trees.Length; t++)
            {
                TreeOutput tree = action.Trees[t];
                outputDirectories.Add(Path.GetDirectoryName(tree.Root)!);
                outputDirectories.Add(Path.GetDirectoryName(tree.Receipt)!);
                AppendPip(spec, name + "_tree" + t.ToString(CultureInfo.InvariantCulture), "managedHost",
                    $"Materialize {tree.Root}",
                    [_host, "--materialize-tree", plan.Manifest, tree.Root, "--direct-publication"], true,
                    [toolSet, PathLiteral('f', plan.Manifest), $"{name}.getOutputFile({PathLiteral('p', tree.Archive)})"],
                    [PathLiteral('p', tree.Receipt), $"{{directory: {PathLiteral('d', tree.Root)}, kind: \"exclusive\"}}"]);
            }
        }

        StringBuilder config = new("// Generated by MSBuild hardened graph construction.\n");
        config.Append("// msbuild_construction_host_os = ").Append(_hostOS).Append('\n');
        config.Append("// msbuild_construction_host_architecture = ").Append(_hostArchitecture.ToString().ToLowerInvariant()).Append('\n');
        config.Append("// msbuild_construction_host_runtime_identifier = ").Append(_hostRuntimeIdentifier).Append('\n');
        config.Append("config({\n    resolvers: [{\n        kind: \"DScript\",\n        modules: [{moduleName: \"GenBuild\", projects: [")
            .Append(PathLiteral('f', specPath)).Append("]}],\n    }],\n    mounts: [\n");
        List<string> mounts = [.. outputDirectories];
        mounts.Sort(StringComparer.Ordinal);
        HashSet<string> mounted = new(FileUtilities.PathComparer);
        foreach (string directory in mounts)
        {
            // An ancestor sorts before its descendants, so it is already mounted if it covers this directory.
            bool covered = false;
            for (string? ancestor = directory; ancestor is not null && !covered; ancestor = Path.GetDirectoryName(ancestor))
            {
                covered = mounted.Contains(ancestor);
            }

            if (covered)
            {
                continue;
            }

            config.Append("        {name: a`GenBuildOutput").Append(mounted.Count.ToString(CultureInfo.InvariantCulture))
                .Append("`, path: ").Append(PathLiteral('p', directory))
                .Append(", isReadable: true, isWritable: true, isScrubbable: false, trackSourceFileChanges: true},\n");
            mounted.Add(directory);
        }

        config.Append("    ],\n});\n");
        return new Publication(_destination, [(specPath, spec.ToString()), (_destination, config.ToString())], manifests);
    }

    private void AppendTool(StringBuilder spec, string name, string executable)
        => spec.Append("const ").Append(name).Append(": Transformer.ToolDefinition = {exe: ")
            .Append(PathLiteral('f', executable)).Append(", dependsOnCurrentHostOSDirectories: true};\n");

    private string ToolSet(StringBuilder spec, List<string> tools, int consumer, Dictionary<string, int> producers,
        Dictionary<string, string> toolSets)
    {
        string key = string.Join("\0", tools);
        if (!toolSets.TryGetValue(key, out string? name))
        {
            name = "tools" + toolSets.Count.ToString(CultureInfo.InvariantCulture);
            toolSets.Add(key, name);
            spec.Append("const ").Append(name).Append(": File[] = [");
            for (int i = 0; i < tools.Count; i++)
            {
                spec.Append(i == 0 ? "\n    " : ",\n    ").Append(Reference(tools[i], consumer, producers));
            }

            spec.Append("\n];\n\n");
        }

        return "..." + name;
    }

    private void AppendPip(StringBuilder spec, string name, string tool, string description, List<string> arguments,
        bool managed, List<string> dependencies, List<string> outputs)
    {
        spec.Append("const ").Append(name).Append(" = Transformer.execute({\n    tool: ").Append(tool)
            .Append(",\n    description: ").Append(StringLiteral(description)).Append(",\n    arguments: [");
        for (int i = 0; i < arguments.Count; i++)
        {
            spec.Append(i == 0 ? "" : ", ").Append("Cmd.argument(").Append(StringLiteral(arguments[i])).Append(')');
        }

        spec.Append("],\n    workingDirectory: ").Append(PathLiteral('d', _directory)).Append(",\n    dependencies: [");
        if (managed)
        {
            spec.Append("runtime, ");
        }

        spec.Append(string.Join(", ", dependencies)).Append("],\n    outputs: [").Append(string.Join(", ", outputs))
            .Append("],\n    tempDirectory: Context.getTempDirectory(").Append(StringLiteral(name)).Append("),\n});\n\n");
    }

    private string Reference(string path, int consumer, Dictionary<string, int> producers)
    {
        if (!producers.TryGetValue(path, out int producer))
        {
            return PathLiteral('f', path);
        }

        Require(producer < consumer, $"BuildXL dependency '{path}' produced by a later action");
        return $"a{producer.ToString(CultureInfo.InvariantCulture)}.getOutputFile({PathLiteral('p', path)})";
    }

    private string DotNetRoot()
    {
        string executable = _dotnet;
#if NET
        if (File.ResolveLinkTarget(_dotnet, returnFinalTarget: true) is FileSystemInfo target)
        {
            executable = target.FullName;
        }
#endif
        return Path.GetDirectoryName(executable)!;
    }

    private static string TaskName(string taskType)
        => taskType.Substring(taskType.LastIndexOf('.') + 1);

    private string PathLiteral(char kind, string path)
    {
        if (path.IndexOfAny(['`', '\\']) < 0 && path.IndexOf("${", StringComparison.Ordinal) < 0)
        {
            Require(path.IndexOfAny(['\r', '\n', '\t']) < 0, $"BuildXL path '{path}'");
            return kind + "`" + path + "`";
        }

        string absolutePath = $"Path.createFromAbsolutePathString({StringLiteral(path)})";
        return kind switch
        {
            'f' => $"File.fromPath({absolutePath})",
            'd' => $"Directory.fromPath({absolutePath})",
            _ => absolutePath,
        };
    }

    private string StringLiteral(string value)
    {
        Require(value.IndexOfAny(['\r', '\n', '\t']) < 0, $"BuildXL string '{value}'");
        return "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
    }

    internal sealed class Publication
    {
        private readonly string _destination;
        private readonly List<(string Path, string Text)> _files;
        private readonly List<(string Path, byte[] Contents)> _manifests;

        // Files are replaced in order; the destination, which references the others, is last.
        internal Publication(string destination, List<(string Path, string Text)> files, List<(string Path, byte[] Contents)> manifests)
        {
            _destination = destination;
            _files = files;
            _manifests = manifests;
        }

        internal string Destination => _destination;

        internal void Publish()
        {
            string manifestDirectory = _destination + ".actions";
            bool newDirectory = !Directory.Exists(manifestDirectory);
            List<string> newFiles = [];
            string? temporary = null;
            bool published = false;
            try
            {
                Directory.CreateDirectory(manifestDirectory);
                foreach ((string path, byte[] contents) in _manifests)
                {
                    if (!File.Exists(path))
                    {
                        using FileStream stream = new(path, FileMode.CreateNew, FileAccess.Write);
                        newFiles.Add(path);
                        stream.Write(contents, 0, contents.Length);
                    }
                }

                foreach ((string path, string text) in _files)
                {
                    if (File.Exists(path) && File.ReadAllText(path) == text)
                    {
                        continue;
                    }

                    temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    File.WriteAllText(temporary, text, new UTF8Encoding(false));
                    if (File.Exists(path))
                    {
                        File.Replace(temporary, path, null);
                    }
                    else
                    {
                        File.Move(temporary, path);
                        newFiles.Add(path);
                    }

                    temporary = null;
                }

                published = true;
            }
            finally
            {
                if (temporary is not null && File.Exists(temporary))
                {
                    File.Delete(temporary);
                }

                if (!published)
                {
                    foreach (string file in newFiles)
                    {
                        File.Delete(file);
                    }

                    if (newDirectory && Directory.Exists(manifestDirectory))
                    {
                        Directory.Delete(manifestDirectory);
                    }
                }
            }
        }
    }

    private static void WriteItem(Utf8JsonWriter json, ITaskItem item)
    {
        json.WriteStartObject();
        json.WriteString("itemSpec", item.ItemSpec);
        json.WriteStartObject("metadata");
        IDictionary metadata = item.CloneCustomMetadata();
        List<string> names = [];
        foreach (string name in metadata.Keys)
        {
            names.Add(name);
        }

        names.Sort(StringComparer.Ordinal);
        foreach (string name in names)
        {
            json.WriteString(name, (string)metadata[name]!);
        }

        json.WriteEndObject();
        json.WriteEndObject();
    }

    private string[] Paths(ITaskItem[] items)
    {
        string[] paths = new string[items.Length];
        for (int i = 0; i < items.Length; i++)
        {
            paths[i] = CanonicalPath(items[i].ItemSpec);
        }

        return paths;
    }

    private string CanonicalPath(string path, ElementLocation? location = null)
    {
        Require(!string.IsNullOrWhiteSpace(path) && path.IndexOfAny(['*', '?']) < 0, $"nonexact declared path '{path}'", location);
        return Path.GetFullPath(Path.Combine(_directory, path));
    }

    private static List<string> SortedKeys<T>(IReadOnlyDictionary<string, T> dictionary)
    {
        List<string> keys = [.. dictionary.Keys];
        keys.Sort(StringComparer.Ordinal);
        return keys;
    }

    private static bool TryFindConflict(
        string path,
        Dictionary<string, string> ownedByTrimmed,
        Dictionary<string, string> outputAncestors,
        out string? existing)
    {
        string trimmed = Path.TrimEndingDirectorySeparator(path);
        if (ownedByTrimmed.TryGetValue(trimmed, out existing) ||
            outputAncestors.TryGetValue(trimmed, out existing))
        {
            return true;
        }

        for (string? parent = Path.GetDirectoryName(trimmed); parent is not null && parent.Length > 0; parent = Path.GetDirectoryName(parent))
        {
            if (ownedByTrimmed.TryGetValue(parent, out existing))
            {
                return true;
            }
        }

        existing = null;
        return false;
    }

    private static bool Conflicts(string first, string second)
        => FileUtilities.PathsEqual(first, second)
            || first.StartsWith(second.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, FileUtilities.PathComparison)
            || second.StartsWith(first.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, FileUtilities.PathComparison);

    private static void AddToolDirectory(HashSet<string> tools, string directory, Dictionary<string, string[]> cache)
    {
        if (!cache.TryGetValue(directory, out string[]? files))
        {
            List<string> discovered = [];
            foreach (string file in Directory.EnumerateFiles(directory))
            {
                if (Path.GetExtension(file) is ".dll" or ".json" or ".so" or ".dylib")
                {
                    discovered.Add(file);
                }
            }

            files = [.. discovered];
            cache.Add(directory, files);
        }

        foreach (string file in files)
        {
            tools.Add(file);
        }
    }

    private static void AppendPaths(StringBuilder ninja, IEnumerable<string> paths)
    {
        foreach (string path in paths)
        {
            ninja.Append(' ').Append(EscapePath(path));
        }
    }

    private string Command(string value)
    {
        Require(value.IndexOfAny(['\r', '\n']) < 0, "newlines in action command paths");
        return "'" + value.Replace("'", "'\"'\"'").Replace("$", "$$") + "'";
    }

    private static string EscapePath(string path)
    {
        ProjectErrorUtilities.VerifyThrowInvalidProject(
            path.IndexOfAny(['\r', '\n', '\t', '|', '#']) < 0,
            ElementLocation.EmptyLocation, "HardenedGraphUnsupportedConstruct", $"Ninja path '{path}'", "action graph construction");
        return path.Replace("$", "$$").Replace(" ", "$ ").Replace(":", "$:");
    }

    private void Require(bool condition, string construct, ElementLocation? location = null)
        => ProjectErrorUtilities.VerifyThrowInvalidProject(condition, location ?? _location,
            "HardenedGraphUnsupportedConstruct", construct, "action graph construction");

    private sealed record TreeOutput(string Root, string Archive, string Dyndep, string Receipt);

    private sealed record PlannedAction(ActionInvocation Action, string Manifest, bool Native, List<string> Inputs,
        List<string> Tools, string? Policy);

    private sealed record ActionInvocation(byte[] Contents, string[] Inputs, string[] Outputs, string Assembly, string TaskType, TreeOutput[] Trees,
        HashSet<string> RequiredProducers)
    {
        internal IEnumerable<string> ContentInputs(IReadOnlyDictionary<string, int> producers)
        {
            foreach (string input in Inputs)
            {
                yield return input;
            }

            string manifest = Path.ChangeExtension(Assembly, ".deps.json");
            if (producers.ContainsKey(manifest) &&
                !Array.Exists(Inputs, input => FileUtilities.PathsEqual(input, manifest)))
            {
                yield return manifest;
            }
        }

        internal IEnumerable<string> OwnedPaths()
        {
            foreach (string output in Outputs)
            {
                yield return output;
            }

            foreach (TreeOutput tree in Trees)
            {
                yield return tree.Root;
                yield return tree.Receipt;
            }
        }
    }
}
