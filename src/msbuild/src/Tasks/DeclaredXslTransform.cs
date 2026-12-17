// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#nullable enable

using System;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Xml;
using System.Xml.XPath;
using System.Xml.Xsl;

namespace Microsoft.Build.Tasks;

// XslTransformation's declared mode, shared by the MSBuild task and the standalone tool. Paths are
// resolved by the caller. Declared transformations read only the named files: DTDs are prohibited
// and stylesheets resolve no imports, includes, or documents.
internal static class DeclaredXslTransform
{
    /// <summary>
    /// Reads the parameters of <paramref name="parametersXml"/>, each <c>&lt;Parameter Name="" Value="" Namespace="" /&gt;</c>.
    /// </summary>
    /// <exception cref="ArgumentException">The parameters are malformed; the message is from <paramref name="notWellFormed"/> or <paramref name="missingAttribute"/>.</exception>
    internal static XsltArgumentList ParseArguments(string? parametersXml, bool prohibitDtd,
        Func<string> notWellFormed, Func<string, string> missingAttribute)
    {
        XsltArgumentList arguments = new XsltArgumentList();
        if (parametersXml == null)
        {
            return arguments;
        }

        XmlDocument doc = new XmlDocument();
        try
        {
            var settings = new XmlReaderSettings { DtdProcessing = prohibitDtd ? DtdProcessing.Prohibit : DtdProcessing.Ignore };
            using (XmlReader reader = XmlReader.Create(new StringReader("<XsltParameters>" + parametersXml + "</XsltParameters>"), settings))
            {
                doc.Load(reader);
            }
        }
        catch (XmlException xe)
        {
            throw new ArgumentException(notWellFormed(), xe);
        }

        XmlNodeList xnl = doc.SelectNodes("/XsltParameters/*[local-name() = 'Parameter']")!;

        for (int i = 0; i < xnl.Count; i++)
        {
            XmlAttributeCollection attributes = xnl[i]!.Attributes!;
            XmlAttribute name = attributes["Name"] ?? throw new ArgumentException(missingAttribute("Name"));
            XmlAttribute value = attributes["Value"] ?? throw new ArgumentException(missingAttribute("Value"));
            arguments.AddParam(name.Value, attributes["Namespace"]?.Value ?? string.Empty, value.Value);
        }

        return arguments;
    }

    /// <summary>Compiles the stylesheet file at <paramref name="path"/> with default (untrusted) settings.</summary>
    [RequiresDynamicCode("XslCompiledTransform generates IL at runtime, which is not supported with Native AOT.")]
    internal static XslCompiledTransform LoadStylesheet(string path, bool preserveWhitespace)
    {
        XslCompiledTransform transform = new XslCompiledTransform();
        using (XmlReader reader = XmlReader.Create(new StreamReader(path), ReaderSettings, path))
        {
            XPathDocument stylesheet = new XPathDocument(reader, preserveWhitespace ? XmlSpace.Preserve : XmlSpace.Default);
            transform.Load(stylesheet, XsltSettings.Default, stylesheetResolver: null);
        }
        return transform;
    }

    /// <summary>Transforms the XML file at <paramref name="inputPath"/> into <paramref name="outputPath"/>, creating its directory.</summary>
    internal static void Transform(XslCompiledTransform transform, XsltArgumentList arguments, string inputPath, string outputPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        using (XmlWriter writer = XmlWriter.Create(outputPath, transform.OutputSettings))
        {
            using (XmlReader reader = XmlReader.Create(new StreamReader(inputPath), ReaderSettings, inputPath))
            {
                transform.Transform(reader, arguments, writer, documentResolver: null);
            }

            writer.Close();
        }
    }

    private static XmlReaderSettings ReaderSettings => new() { DtdProcessing = DtdProcessing.Prohibit, CloseInput = true };
}
