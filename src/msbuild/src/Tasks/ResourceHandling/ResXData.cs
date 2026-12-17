// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Xml;
using System.Xml.Linq;

namespace Microsoft.Build.Tasks.ResourceHandling;

// Decode the XML and aliases without interpreting file references or serialized values.
internal readonly record struct ResXData(string Name, string Value, string TypeName, string? MimeType, IXmlLineInfo Location)
{
    private const string StringTypeName40 = "System.String, mscorlib, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089";

    internal bool IsInlineString => MimeType is null && IsString(TypeName);

    internal static bool IsString(string typeName) =>
        typeName.StartsWith("System.String, mscorlib,", StringComparison.Ordinal);

    internal static IEnumerable<ResXData> Read(Stream stream)
    {
        using var reader = new XmlTextReader(stream)
        {
            DtdProcessing = DtdProcessing.Ignore,
            XmlResolver = null,
            WhitespaceHandling = WhitespaceHandling.All
        };
        XDocument doc = XDocument.Load(reader, LoadOptions.PreserveWhitespace);
        Dictionary<string, string> aliases = new();
        foreach (XElement element in doc.Element("root")!.Elements())
        {
            switch (element.Name.LocalName)
            {
                case "assembly":
                    string? alias = element.Attribute("alias")?.Value;
                    string assembly = element.Attribute("name")!.Value;
                    // ResXResourceReader uses the last definition of each alias.
                    aliases[alias is null or "" ? new AssemblyName(assembly).Name! : alias] = assembly;
                    break;
                case "data":
                    string name = element.Attribute("name")!.Value;
                    XElement? child = element.Element("value");
                    if (child is null && element.HasElements)
                    {
                        throw new NotImplementedException("User-facing error for bad resx that has child elements but not `value`");
                    }

                    string value = child?.Value ?? element.Value;
                    if (child is not null && element.Attribute(XNamespace.Xml + "space")?.Value != "preserve" && string.IsNullOrWhiteSpace(value))
                    {
                        value = string.Empty;
                    }

                    yield return new ResXData(name, value, ResolveType(element.Attribute("type")?.Value, aliases),
                        element.Attribute("mimetype")?.Value, element);
                    break;
            }
        }
    }

    private static string ResolveType(string? typeName, Dictionary<string, string> aliases)
    {
        if (typeName is null)
        {
            return StringTypeName40;
        }

        int start = typeName.IndexOf(',') + 2;
        if (aliases.TryGetValue(typeName.Substring(start), out string? assembly))
        {
#if NET
            return string.Concat(typeName.AsSpan(0, start), assembly);
#else
            return typeName.Substring(0, start) + assembly;
#endif
        }

        return typeName == "System.String" ? StringTypeName40 : typeName;
    }
}
