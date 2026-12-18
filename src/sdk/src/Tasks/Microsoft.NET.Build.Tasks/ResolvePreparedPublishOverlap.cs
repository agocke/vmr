// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Microsoft.Build.Framework;
using Microsoft.NET.Build.Tasks.ConflictResolution;

namespace Microsoft.NET.Build.Tasks;

[MSBuildDeclaredIOTask]
public sealed class ResolvePreparedPublishOverlap : ResolveOverlappingItemGroupConflicts
{
    [Required]
    public string PackageFactsVersion { get; set; } = "";
    [Required]
    public string ProjectDirectory { get; set; } = "";
    public ITaskItem[] FileFacts { get; set; } = [];
    public ITaskItem[] DeclaredInputs { get; set; } = [];
    public ITaskItem[] DeclaredOutputs { get; set; } = [];

    protected override void ExecuteCore()
    {
        try
        {
            if (PackageFactsVersion != "1" || !Path.IsPathRooted(ProjectDirectory))
            {
                throw new FormatException("Missing or unsupported package conflict facts or absolute project directory.");
            }

            PreparedConflictFacts facts = new(ProjectDirectory, FileFacts);
            ResolveConflicts(item =>
            {
                PreparedConflictFacts.ValidateVersions(item);
                return facts.CreateItem(item, ConflictItemType.CopyLocal);
            }, PreparedConflictFacts.RejectUnresolvedConflict);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException)
        {
            Log.LogError(Strings.InvalidReferenceConflictFacts, ex.Message);
        }
    }
}
