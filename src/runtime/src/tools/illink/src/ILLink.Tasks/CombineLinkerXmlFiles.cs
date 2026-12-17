// Copyright (c) .NET Foundation and contributors. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

using System.Collections.Generic;
using System.Linq;
using System.Xml;
using System.Xml.Linq;
#if !GENBUILD
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;
#endif

namespace ILLink.Tasks
{
#if !GENBUILD
    /// <summary>
    /// Combines multiple ILLink xml files into a single xml file.
    /// </summary>
    [MSBuildDeclaredIOTask(SandboxVersion = 1)]
    public partial class CombineLinkerXmlFiles : Task, IMultiThreadableTask
    {
        public TaskEnvironment TaskEnvironment { get; set; } = TaskEnvironment.Fallback;

        /// <summary>
        /// The individual ILLink xml files that will be combined into one.
        /// </summary>
        [Required]
        public ITaskItem[] LinkerXmlFiles { get; set; }

        /// <summary>
        /// The path to the file to generate.
        /// </summary>
        [Required]
        public string CombinedLinkerXmlFile { get; set; }

        public ITaskItem[] DeclaredInputs { get; set; }

        public ITaskItem[] DeclaredOutputs { get; set; }

        public override bool Execute()
        {
            Combine(
                LinkerXmlFiles.Select(linkerXmlFile => TaskEnvironment.IsSandboxed
                    ? TaskEnvironment.GetInputPath(linkerXmlFile.ItemSpec).Value
                    : linkerXmlFile.ItemSpec),
                () => TaskEnvironment.IsSandboxed
                    ? TaskEnvironment.GetOutputPath(CombinedLinkerXmlFile).Value
                    : CombinedLinkerXmlFile);
            return true;
        }
    }
#endif

    public partial class CombineLinkerXmlFiles
    {
        /// <param name="outputPath">Resolves the output once every input has been read.</param>
        internal static void Combine(IEnumerable<string> linkerXmlFiles, System.Func<string> outputPath)
        {
            var combined = new XElement("linker");
            foreach (string path in linkerXmlFiles)
            {
                XDocument subFile = XDocument.Load(path);

                foreach (var element in subFile.Root.Elements())
                {
                    combined.Add(element);
                }
            }

            var xdoc = new XDocument(combined);

            XmlWriterSettings xws = new XmlWriterSettings
            {
                Indent = true,
                OmitXmlDeclaration = true
            };

            using (XmlWriter xw = XmlWriter.Create(outputPath(), xws))
            {
                xdoc.Save(xw);
            }
        }
    }
}
