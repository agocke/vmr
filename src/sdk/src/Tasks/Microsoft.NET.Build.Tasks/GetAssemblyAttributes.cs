// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#nullable disable

using System.Diagnostics;
#if !GENBUILD
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;
#endif

namespace Microsoft.NET.Build.Tasks
{
#if !GENBUILD
    [MSBuildMultiThreadableTask]
    public partial class GetAssemblyAttributes : TaskBase, IMultiThreadableTask
    {
        public TaskEnvironment TaskEnvironment { get; set; } = TaskEnvironment.Fallback;

        [Required]
        public string PathToTemplateFile { get; set; }

        [Output]
        public ITaskItem[] AssemblyAttributes { get; private set; }

        protected override void ExecuteCore()
        {
            AssemblyAttributes = ReadTemplate(TaskEnvironment.GetInputPath(PathToTemplateFile))
                .Select(kv =>
                {
                    var item = new TaskItem(kv.Key);
                    item.SetMetadata("_Parameter1", kv.Value);
                    return item;
                })
                .ToArray();
        }
    }
#endif

    public partial class GetAssemblyAttributes
    {
        /// <summary>
        /// The assembly attributes, in a fixed order, that carry the nonempty version information of
        /// <paramref name="templatePath"/>, each with its value.
        /// </summary>
        internal static IEnumerable<KeyValuePair<string, string>> ReadTemplate(string templatePath)
        {
            var fileVersionInfo = FileVersionInfo.GetVersionInfo(templatePath);
            Version assemblyVersion = FileUtilities.TryGetAssemblyVersion(templatePath);

            return new Dictionary<string, string>
            {
                ["System.Reflection.AssemblyCompanyAttribute"] = fileVersionInfo.CompanyName,
                ["System.Reflection.AssemblyCopyrightAttribute"] = fileVersionInfo.LegalCopyright,
                ["System.Reflection.AssemblyDescriptionAttribute"] = fileVersionInfo.Comments,
                ["System.Reflection.AssemblyFileVersionAttribute"] = fileVersionInfo.FileVersion,
                ["System.Reflection.AssemblyInformationalVersionAttribute"] = fileVersionInfo.ProductVersion,
                ["System.Reflection.AssemblyProductAttribute"] = fileVersionInfo.ProductName,
                ["System.Reflection.AssemblyTitleAttribute"] = fileVersionInfo.FileDescription,
                ["System.Reflection.AssemblyVersionAttribute"] = assemblyVersion != null ? assemblyVersion.ToString() : string.Empty
            }
            .Where(kv => !string.IsNullOrEmpty(kv.Value));
        }
    }
}
