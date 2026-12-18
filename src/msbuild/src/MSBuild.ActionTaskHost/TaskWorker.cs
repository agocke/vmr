// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Build.Framework;

namespace Microsoft.Build.ActionTaskHost;

internal static class TaskWorker
{
    internal static async Task RunAsync(string pipeName, string taskAssembly)
    {
        NamedPipeServerStream Listen() => new(pipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

        Lazy<Assembly> assembly = new(() => Program.LoadAssembly(taskAssembly));
        List<Task> active = [];
        // Keep the Unix listener alive between successive accepts, even if the last request just completed.
        using NamedPipeServerStream listener = Listen();
        while (true)
        {
            NamedPipeServerStream pipe = Listen();
            using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(2));
            string? manifest;
            try
            {
                await pipe.WaitForConnectionAsync(timeout.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                pipe.WriteByte((byte)WorkerMessage.Ready);
                using StreamReader reader = new(pipe, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
                manifest = await reader.ReadLineAsync(timeout.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException)
            {
                bool idle = !pipe.IsConnected && timeout.IsCancellationRequested && active.TrueForAll(t => t.IsCompleted);
                pipe.Dispose();
                if (idle)
                {
                    return;
                }
                continue;
            }

            active.RemoveAll(t => t.IsCompleted);
            if (manifest is null)
            {
                pipe.Dispose();
            }
            else if (manifest.Length == 0)
            {
                using (pipe)
                {
                    await Task.WhenAll(active);
                    pipe.WriteByte((byte)WorkerMessage.Success);
                }
                return;
            }
            else
            {
                active.Add(Task.Run(() => HandleAsync(pipe, manifest, taskAssembly, assembly)));
            }
        }
    }

    private static async Task HandleAsync(NamedPipeServerStream pipe, string manifest, string taskAssembly, Lazy<Assembly> assembly)
    {
        using BinaryWriter writer = new(pipe);
        using CancellationTokenSource disconnected = new();
        using CancellationTokenSource complete = new();
        Task monitor = MonitorAsync(pipe, disconnected, complete.Token);
        Lock gate = new();

        void Report(string? message, bool error)
        {
            lock (gate)
            {
                writer.Write((byte)(error ? WorkerMessage.Diagnostic : WorkerMessage.Message));
                writer.Write(message ?? "");
            }
        }

        try
        {
            bool success = false;
            try
            {
                TaskInvocation invocation = TaskInvocation.Read(manifest);
                if (invocation.TaskAssembly != taskAssembly)
                {
                    throw new InvalidDataException(HostResources.Format("WorkerAssemblyMismatch", invocation.TaskAssembly, taskAssembly));
                }

                DirectoryInfo scratch = Directory.CreateTempSubdirectory("msbuild-action-");
                try
                {
                    ActionExecution.Prepare(invocation, scratch.FullName);
                    success = Program.Execute(invocation, assembly.Value, Report, disconnected.Token);
                }
                finally
                {
                    scratch.Delete(recursive: true);
                }
            }
            catch (Exception ex) when (!ExceptionHandling.IsCriticalException(ex))
            {
                Report(HostResources.Format("InvocationFailed", manifest, ex), true);
                success = false;
            }

            writer.Write((byte)(success ? WorkerMessage.Success : WorkerMessage.Failure));
        }
        catch (IOException)
        {
            // The client was terminated. Do not fail unrelated requests.
        }
        finally
        {
            complete.Cancel();
            await monitor;
        }
    }

    private static async Task MonitorAsync(Stream pipe, CancellationTokenSource disconnected, CancellationToken complete)
    {
        try
        {
            // No further client data is expected. Closing the connection cancels just this invocation.
            _ = await pipe.ReadAsync(new byte[1], complete);
        }
        catch (OperationCanceledException) when (complete.IsCancellationRequested)
        {
            return;
        }
        catch (IOException)
        {
        }

        try
        {
            disconnected.Cancel();
        }
        catch (AggregateException)
        {
            // A task's Cancel callback failed. Its client is gone; keep serving the other requests.
        }
    }
}
