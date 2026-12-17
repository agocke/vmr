// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#if !GENBUILD
global using XlfItem = Microsoft.Build.Framework.ITaskItem;
#endif

using System;
using System.Collections.Generic;
using System.IO;
using XliffTasks.Model;
#if !GENBUILD
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;
#endif

namespace XliffTasks.Tasks;

#if !GENBUILD
public abstract partial class XlfTask : Task, IMultiThreadableTask
{
    internal XlfTask()
    {
    }

    /// <summary>Injected by MSBuild so paths resolve against the project directory in multithreaded builds.</summary>
    public TaskEnvironment TaskEnvironment { get; set; } = TaskEnvironment.Fallback;

    public ITaskItem[] DeclaredInputs { get; set; }

    public ITaskItem[] DeclaredOutputs { get; set; }

    public sealed override bool Execute()
    {
        try
        {
            ExecuteCore();
        }
        catch (BuildErrorException ex)
        {
            Log.LogErrorFromException(ex, showStackTrace: false, showDetail: false, file: ex.RelatedFile);
        }

        return !Log.HasLoggedErrors;
    }

    protected abstract void ExecuteCore();

    internal static TranslatableDocument LoadSourceDocument(AbsolutePath path, string format)
        => LoadSource(path, path, format);

    internal static TranslatableDocument LoadSourceDocument(
        AbsolutePath logicalPath, AbsolutePath inputPath, string format)
        => LoadSource(logicalPath, inputPath, format);

    internal static XlfDocument LoadXlfDocument(AbsolutePath path, string language = null, bool createIfNonExistent = false)
        => LoadXlfDocument(path, path, language, createIfNonExistent);

    internal static XlfDocument LoadXlfDocument(
        AbsolutePath logicalPath, AbsolutePath inputPath, string language = null, bool createIfNonExistent = false)
        => LoadXlf(logicalPath, logicalPath.GetCanonicalForm(), inputPath, language, createIfNonExistent);
}
#endif

public abstract partial class XlfTask
{
    /// <summary>
    /// The language of the neutral (language-agnostic) .xlf file, which is handed to the
    /// localization system as the source of truth for the strings to translate.
    ///
    /// English is the source language and therefore never a translation target, so it is not a
    /// legal <c>XlfLanguages</c> entry (the targets validate this) and unambiguously identifies
    /// the neutral file.
    /// </summary>
    internal const string NeutralLanguage = "en";

    private const string HowToUpdate =
        "Run `msbuild /t:UpdateXlf` to update .xlf files or set UpdateXlfOnBuild=true"
        + " to update them on every build, but note that it is strongly discouraged to set"
        + " UpdateXlfOnBuild=true in official/CI build environments as they should not"
        + " modify source code during the build.";

    internal static TranslatableDocument LoadSource(string logicalPath, string inputPath, string format)
    {
        TranslatableDocument document;

        if (format.Equals("Resx", StringComparison.OrdinalIgnoreCase))
        {
            document = new ResxDocument();
        }
        else if (format.Equals("Unstructured", StringComparison.OrdinalIgnoreCase))
        {
            document = new UnstructuredDocument();
        }
        else if (format.Equals("Vsct", StringComparison.OrdinalIgnoreCase))
        {
            document = new VsctDocument();
        }
        else if (format.Equals("XamlRule", StringComparison.OrdinalIgnoreCase))
        {
            document = new XamlRuleDocument();
        }
        else if (format.Equals("Json", StringComparison.OrdinalIgnoreCase))
        {
            document = new JsonDocument();
        }
        else
        {
            throw new BuildErrorException($"Unknown source file format '{format}'.")
            {
                RelatedFile = logicalPath
            };
        }

        document.Load(new FileInfo(inputPath));
        return document;
    }

    /// <param name="logicalPath">The path that names the file in diagnostics.</param>
    /// <param name="canonicalPath">The canonical path recorded as a missing file's name.</param>
    /// <param name="inputPath">The path from which to read the file.</param>
    internal static XlfDocument LoadXlf(
        string logicalPath, string canonicalPath, string inputPath, string language, bool createIfNonExistent)
    {
        XlfDocument document = new();

        if (File.Exists(inputPath))
        {
            document.Load(new FileInfo(inputPath));
        }
        else if (createIfNonExistent)
        {
            Release.Assert(!string.IsNullOrEmpty(language));
            document.LoadNew(language);
        }
        else
        {
            throw new FileNotFoundException(
                $"File not found: {logicalPath}", canonicalPath);
        }

        return document;
    }

    /// <param name="logicalPath">Maps a path to the absolute path that names it.</param>
    /// <param name="inputPath">Maps a path to the location from which to read it.</param>
    /// <param name="save">Writes an updated XLF document to its item path.</param>
    internal static void UpdateSources(
        IEnumerable<XlfItem> sources, string[] languages, bool allowModification,
        Func<string, string> logicalPath, Func<string, string> inputPath, Action<string, XlfDocument> save)
    {
        foreach (XlfItem item in sources)
        {
            string sourcePath = item.ItemSpec;
            string sourceDocumentPath = item.GetMetadataOrDefault(MetadataKey.SourceDocumentPath, item.ItemSpec);
            string sourceFormat = item.GetMetadataOrThrow(MetadataKey.XlfSourceFormat);
            TranslatableDocument sourceDocument = LoadSource(
                logicalPath(sourcePath), inputPath(sourcePath), sourceFormat);
            string sourceDocumentId = GetSourceDocumentId(sourcePath);

            foreach (string language in languages)
            {
                string xlfPath = GetXlfPath(sourceDocumentPath, language);
                string logicalXlfPath = logicalPath(xlfPath);
                string inputXlfPath = inputPath(xlfPath);
                if (!allowModification && !File.Exists(inputXlfPath))
                {
                    throw new BuildErrorException($"'{xlfPath}' for '{sourcePath}' does not exist. {HowToUpdate}");
                }

                XlfDocument xlfDocument;
                try
                {
                    xlfDocument = LoadXlf(
                        logicalXlfPath, logicalXlfPath, inputXlfPath, language, createIfNonExistent: allowModification);
                }
                catch (System.Xml.XmlException xmlEx)
                {
                    throw new BuildErrorException($"Unable to load file: {xmlEx.Message}")
                    {
                        RelatedFile = xlfPath
                    };
                }

                bool updated = xlfDocument.Update(sourceDocument, sourceDocumentId);

                if (!updated)
                {
                    continue; // no changes
                }

                if (!allowModification)
                {
                    throw new BuildErrorException($"'{xlfPath}' is out-of-date with '{sourcePath}'. {HowToUpdate}");
                }

                save(xlfPath, xlfDocument);
            }
        }
    }

    internal static bool IsNeutralLanguage(string language)
    {
        return string.Equals(language, NeutralLanguage, StringComparison.OrdinalIgnoreCase);
    }

    internal static string GetXlfPath(string sourcePath, string language)
    {
        string directory = Path.GetDirectoryName(sourcePath);
        string filename = Path.GetFileNameWithoutExtension(sourcePath);
        string extension = Path.GetExtension(sourcePath);

        string languageSuffix = IsNeutralLanguage(language) ? string.Empty : $".{language}";

        string xlfExtension;
        if (extension.Equals(".resx", StringComparison.OrdinalIgnoreCase))
        {
            xlfExtension = $"{languageSuffix}.xlf";
        }
        else
        {
            xlfExtension = $"{extension}{languageSuffix}.xlf";
        }

        return Path.Combine(directory, "xlf", filename + xlfExtension);
    }

    internal static string GetSourceDocumentId(string sourcePath)
    {
        return $"../{Path.GetFileName(sourcePath)}";
    }
}
