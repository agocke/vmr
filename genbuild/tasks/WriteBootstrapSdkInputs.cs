// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.IO;
using System.Text;
using System.Xml;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;

namespace GenBuild.Tasks;

public sealed class WriteBootstrapSdkInputs : Task
{
    [Required]
    public string OutputPath { get; set; } = "";

    [Required]
    public string SdkDirectory { get; set; } = "";

    [Required]
    public string TargetingPackVersion { get; set; } = "";

    public ITaskItem[] PruneData { get; set; } = [];

    public override bool Execute()
    {
        try
        {
            StringBuilder contents = new();
            using (XmlWriter writer = XmlWriter.Create(contents, new XmlWriterSettings
            {
                Indent = true,
                NewLineChars = "\n",
                OmitXmlDeclaration = true,
            }))
            {
                writer.WriteStartElement("Project");
                writer.WriteStartElement("PropertyGroup");
                writer.WriteElementString("_RestoredBootstrapSdkDirectory", Escape(SdkDirectory));
                writer.WriteElementString("GenBuildTargetingPackVersion", Escape(TargetingPackVersion));
                writer.WriteEndElement();
                writer.WriteStartElement("ItemGroup");
                foreach (ITaskItem2 file in PruneData)
                {
                    writer.WriteStartElement("_PruneData");
                    writer.WriteAttributeString("Include", file.EvaluatedIncludeEscaped);
                    writer.WriteElementString("RelativePath", file.GetMetadataValueEscaped("RelativePath"));
                    writer.WriteEndElement();
                }

                writer.WriteEndElement();
                writer.WriteEndElement();
            }

            string text = contents.ToString();
            if (!File.Exists(OutputPath) || File.ReadAllText(OutputPath) != text)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(OutputPath)!);
                File.WriteAllText(OutputPath, text);
            }

            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or XmlException)
        {
            Log.LogErrorFromException(e);
            return false;
        }
    }

    private static string Escape(string text)
    {
        ITaskItem2 item = new TaskItem("Value");
        item.SetMetadataValueLiteral("Value", text);
        return item.GetMetadataValueEscaped("Value");
    }
}
