// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace Microsoft.Build.ActionTaskHost;

internal enum WorkerMessage : byte
{
    Ready,
    Message,
    Diagnostic,
    Success,
    Failure,
}

// Also compiled as the standalone Native AOT client. It needs neither MSBuild nor the task assembly loaded.
internal static class TaskClient
{
    private const int StartupTimeout = 15_000;

    internal static int Run(string[] args)
    {
        try
        {
            // Use the same endpoint from either executor, independent of its per-action temporary directory.
            byte[] scope = SHA256.HashData(Encoding.UTF8.GetBytes(Environment.UserName + "\0" + AppContext.BaseDirectory));
            string prefix = "msbuild-task-" + Convert.ToHexString(scope.AsSpan(0, 12)) + "-";
            if (args is ["--shutdown"])
            {
                foreach (string path in Directory.EnumerateFiles("/tmp", prefix + "*"))
                {
                    if (!Shutdown(path))
                    {
                        return 1;
                    }
                }

                return 0;
            }

            if (args is not ["--request", string manifest, string dotnet, string host, string assembly, ..] ||
                !Path.IsPathFullyQualified(manifest) || manifest.IndexOfAny(['\r', '\n']) >= 0)
            {
                Console.Error.WriteLine("Usage: MSBuild.ActionTaskClient --request <invocation.json> <dotnet> <host> <task> [dependencies...] | --shutdown");
                return 1;
            }

            return Submit(prefix + ToolKey(args.AsSpan(2)), manifest, dotnet, host, assembly) ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"MSBuild.ActionTaskClient: {ex.Message}");
            return 1;
        }
    }

    private static bool Shutdown(string path)
    {
        using NamedPipeClientStream pipe = CreatePipe(path);
        return !TryConnect(pipe) || !IsReady(pipe) || Request(pipe, "");
    }

    private static bool Submit(string name, string manifest, string dotnet, string host, string assembly)
    {
        for (int attempt = 0; attempt < 2; ++attempt)
        {
            using NamedPipeClientStream pipe = CreatePipe("/tmp/" + name);
            if (!TryConnect(pipe))
            {
                Start(pipe, name, dotnet, host, assembly);
            }

            if (IsReady(pipe))
            {
                return Request(pipe, manifest);
            }
        }

        throw new EndOfStreamException(host);
    }

    // Compute this at execution, not construction: a saved graph can outlive an in-place toolset update.
    private static string ToolKey(ReadOnlySpan<string> tools)
    {
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        foreach (string path in tools)
        {
            hash.AppendData(Encoding.UTF8.GetBytes(path));
            hash.AppendData([0]);
            using FileStream stream = File.OpenRead(path);
            SHA256.HashData(stream, digest);
            hash.AppendData(digest);
        }

        return Convert.ToHexString(hash.GetHashAndReset().AsSpan(0, 16));
    }

    private static void Start(NamedPipeClientStream pipe, string name, string dotnet, string host, string assembly)
    {
        using Mutex startup = new(false, name, new NamedWaitHandleOptions { CurrentUserOnly = true, CurrentSessionOnly = false });
        try
        {
            if (!startup.WaitOne(StartupTimeout))
            {
                throw new TimeoutException(name);
            }
        }
        catch (AbandonedMutexException)
        {
            // The previous client exited during startup. Check whether it started the worker.
        }

        try
        {
            if (TryConnect(pipe))
            {
                return;
            }

            ProcessStartInfo start = new(dotnet, [host, "--worker", "/tmp/" + name, assembly])
            {
                StartDetached = true,
                WorkingDirectory = "/",
            };
            start.Environment.Clear();
            Process.StartAndForget(start);
            pipe.Connect(StartupTimeout);
        }
        finally
        {
            startup.ReleaseMutex();
        }
    }

    private static NamedPipeClientStream CreatePipe(string path)
        => new(".", path, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    private static bool TryConnect(NamedPipeClientStream pipe)
    {
        try
        {
            pipe.Connect(0);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    // An idle worker can exit between connect and accept. It hasn't received any work yet.
    private static bool IsReady(NamedPipeClientStream pipe)
    {
        using CancellationTokenSource ready = new(StartupTimeout);
        byte[] header = new byte[1];
        try
        {
            return pipe.ReadAsync(header, ready.Token).AsTask().GetAwaiter().GetResult() == 1 && header[0] == (byte)WorkerMessage.Ready;
        }
        catch (IOException)
        {
            return false;
        }
    }

    // Each connection identifies one request. Never retry after sending: outputs may already have been written.
    private static bool Request(NamedPipeClientStream pipe, string manifest)
    {
        pipe.Write(Encoding.UTF8.GetBytes(manifest + "\n"));
        using BinaryReader reader = new(pipe);
        while (true)
        {
            switch ((WorkerMessage)reader.ReadByte())
            {
                case WorkerMessage.Message:
                    Console.Out.WriteLine(reader.ReadString());
                    break;
                case WorkerMessage.Diagnostic:
                    Console.Error.WriteLine(reader.ReadString());
                    break;
                case WorkerMessage.Success:
                    return true;
                case WorkerMessage.Failure:
                    return false;
                default:
                    throw new InvalidDataException();
            }
        }
    }
}
