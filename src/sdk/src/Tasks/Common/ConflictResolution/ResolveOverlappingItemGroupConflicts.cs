// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Microsoft.Build.Framework;

namespace Microsoft.NET.Build.Tasks.ConflictResolution
{
    [MSBuildMultiThreadableTask]
    public class ResolveOverlappingItemGroupConflicts : TaskBase, IMultiThreadableTask
    {
        /// <inheritdoc/>
        public TaskEnvironment TaskEnvironment { get; set; } = TaskEnvironment.Fallback;

        [Required]
        public ITaskItem[]? ItemGroup1 { get; set; }

        [Required]
        public ITaskItem[]? ItemGroup2 { get; set; }

        public string[]? PreferredPackages { get; set; }

        public ITaskItem[]? PackageOverrides { get; set; }

        [Output]
        public ITaskItem?[]? RemovedItemGroup1 { get; set; }

        [Output]
        public ITaskItem?[]? RemovedItemGroup2 { get; set; }

        protected override void ExecuteCore()
            => ResolveConflicts(item => new ConflictItem(item, ConflictItemType.CopyLocal, TaskEnvironment));

        private protected void ResolveConflicts(Func<ITaskItem, ConflictItem> createItem,
            Action<ConflictItem, ConflictItem>? unresolvedConflict = null)
        {
            var packageRanks = new PackageRank(PreferredPackages);
            var packageOverrides = new PackageOverrideResolver<ConflictItem>(PackageOverrides);
            var conflicts = new HashSet<ConflictItem>();

            var conflictItemGroup1 = ItemGroup1?.Select(createItem) ?? Enumerable.Empty<ConflictItem>();
            var conflictItemGroup2 = ItemGroup2?.Select(createItem) ?? Enumerable.Empty<ConflictItem>();

            using (var conflictResolver = new ConflictResolver<ConflictItem>(packageRanks, packageOverrides, Log)
            {
                UnresolvedConflictPairHandler = unresolvedConflict
            })
            {
                var allConflicts = conflictItemGroup1.Concat(conflictItemGroup2);
                conflictResolver.ResolveConflicts(allConflicts,
                    ci => ItemUtilities.GetReferenceTargetPath(ci.OriginalItem),
                    (ConflictItem winner, ConflictItem loser) => { conflicts.Add(loser); });

                var conflictItems = conflicts.Select(i => i.OriginalItem);
                RemovedItemGroup1 = ItemGroup1?.Intersect(conflictItems).ToArray();
                RemovedItemGroup2 = ItemGroup2?.Intersect(conflictItems).ToArray();
            }
        }
    }
}
