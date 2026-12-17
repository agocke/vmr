// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.IO;
using XliffTasks.Model;
#if !GENBUILD
using Microsoft.Build.Framework;
#endif

namespace XliffTasks.Tasks;

#if !GENBUILD
[MSBuildMultiThreadableTask]
[MSBuildDeclaredIOTask(SandboxVersion = 1)]
public sealed partial class TranslateSource : XlfTask
{
    [Required]
    public ITaskItem XlfFile { get; set; }

    protected override void ExecuteCore()
    {
        (string sourcePath, string translatedFullPath) = ReadMetadata();

        AbsolutePath logicalSourcePath = TaskEnvironment.GetAbsolutePath(sourcePath);
        AbsolutePath logicalTranslatedPath = TaskEnvironment.GetAbsolutePath(translatedFullPath);
        AbsolutePath logicalXlfPath = TaskEnvironment.GetAbsolutePath(XlfFile.ItemSpec);
        if (TaskEnvironment.IsSandboxed
            && (PathComparer.Equals(logicalSourcePath.GetCanonicalForm().Value, logicalTranslatedPath.GetCanonicalForm().Value)
                || PathComparer.Equals(logicalXlfPath.GetCanonicalForm().Value, logicalTranslatedPath.GetCanonicalForm().Value)))
        {
            Log.LogError("Sandboxed source translation requires distinct input and output paths.");
            return;
        }

        TranslatableDocument translated = Translate(sourcePath,
            path => TaskEnvironment.GetAbsolutePath(path),
            path => TaskEnvironment.GetAbsolutePath(path).GetCanonicalForm(),
            path => TaskEnvironment.GetInputPath(path),
            (line, message) => Log.LogErrorInFile(XlfFile.ItemSpec, line, message));

        Directory.CreateDirectory(TaskEnvironment.GetExecutionDirectory(
            Path.GetDirectoryName(TaskEnvironment.GetAbsolutePath(translatedFullPath))));
        translated.Save(new FileInfo(TaskEnvironment.GetOutputPath(translatedFullPath)));
    }
}
#endif

public sealed partial class TranslateSource
{
    private (string SourcePath, string TranslatedFullPath) ReadMetadata()
    {
        string sourcePath = XlfFile.GetMetadataOrThrow(MetadataKey.XlfSource);
        XlfFile.GetMetadataOrThrow(MetadataKey.XlfSourceFormat);
        XlfFile.GetMetadataOrThrow(MetadataKey.XlfLanguage);
        return (sourcePath, XlfFile.GetMetadataOrThrow(MetadataKey.XlfTranslatedFullPath));
    }

    /// <summary>The source document translated by the XLF file, for the caller to save.</summary>
    /// <param name="logicalPath">Maps a path to the absolute path that names it.</param>
    /// <param name="canonicalPath">Maps a path to the canonical absolute path that names it.</param>
    /// <param name="inputPath">Maps a path to the location from which to read it.</param>
    /// <param name="validationError">Reports an XLF validation error at a line.</param>
    private TranslatableDocument Translate(string sourcePath,
        Func<string, string> logicalPath, Func<string, string> canonicalPath, Func<string, string> inputPath,
        Action<int, string> validationError)
    {
        TranslatableDocument sourceDocument = XlfTask.LoadSource(
            logicalPath(sourcePath), inputPath(sourcePath), XlfFile.GetMetadata(MetadataKey.XlfSourceFormat));
        XlfDocument xlfDocument = XlfTask.LoadXlf(
            logicalPath(XlfFile.ItemSpec), canonicalPath(XlfFile.ItemSpec), inputPath(XlfFile.ItemSpec),
            language: null, createIfNonExistent: false);

        bool validationFailed = false;
        xlfDocument.Validate(error =>
        {
            validationFailed = true;
            validationError(error.LineNumber, error.Message);
        });

        IReadOnlyDictionary<string, string> translations = validationFailed
            ? new Dictionary<string, string>()
            : xlfDocument.GetTranslations();

        sourceDocument.Translate(translations);
        sourceDocument.RewriteRelativePathsToAbsolute(canonicalPath(sourcePath));
        return sourceDocument;
    }

    private static StringComparer PathComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
}
