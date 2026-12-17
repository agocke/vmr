// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using NuGet.Common;
using NuGet.ProjectModel;

namespace Microsoft.NET.Build.Tasks;

internal static class LockFileReader
{
    // NuGet returns null for missing files, throws on open errors, and logs parse failures
    // before returning an empty model. Never use that model (https://github.com/NuGet/Home/issues/6732).
    internal static LockFile Read(string path, Action<ILogMessage> log)
    {
        try
        {
            return LockFileUtilities.GetLockFile(path, new ThrowOnLockFileLoadError(log))
                ?? throw new BuildErrorException(Strings.AssetsFileNotFound, path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new BuildErrorException(string.Format(Strings.ErrorReadingAssetsFile, ex.Message), ex);
        }
    }

    private sealed class ThrowOnLockFileLoadError(Action<ILogMessage> log) : LoggerBase
    {
        public override void Log(ILogMessage message)
        {
            if (message.Level == LogLevel.Error)
            {
                throw new BuildErrorException(string.Format(Strings.ErrorReadingAssetsFile, message.Message));
            }
            log(message);
        }

        public override Task LogAsync(ILogMessage message)
        {
            Log(message);
            return Task.CompletedTask;
        }
    }
}
