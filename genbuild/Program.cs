using System.ComponentModel;
using System.Diagnostics;

if (args is ["--help"] or ["-h"] or [])
{
    Console.WriteLine("Usage: genbuild <restore|build> <project> [MSBuild arguments]");
    Console.WriteLine("restore: prepare dependencies and capture graph inputs.");
    Console.WriteLine("build: emit a BuildXL graph, obj/genbuild/config.dsc, without executing its actions.");
    Console.WriteLine("build <project> --backend ninja: emit obj/genbuild/build.ninja instead.");
    Console.WriteLine("build <project> --backend ninja --enforce-reads: require the packaged Linux read sandbox and explicit execution-image properties; C# compilations do not use the compiler server.");
    return args.Length == 0 ? 1 : 0;
}

if (args.Length < 2 || args[0] is not ("restore" or "build"))
{
    Console.Error.WriteLine("genbuild: expected 'restore' or 'build', followed by a project path. See --help.");
    return 1;
}

try
{
    bool enforceReads = false;
    string? backend = null;
    List<string> forwarded = [];
    for (int i = 2; i < args.Length; i++)
    {
        if (args[i] == "--enforce-reads")
        {
            enforceReads = true;
        }
        else if (args[i] == "--backend")
        {
            if (backend is not null || i + 1 == args.Length || args[i + 1] is not ("buildxl" or "ninja"))
            {
                throw new ArgumentException("--backend requires 'buildxl' or 'ninja' and may be given once.");
            }

            backend = args[++i];
        }
        else
        {
            forwarded.Add(args[i]);
        }
    }

    if ((enforceReads || backend is not null) && args[0] != "build")
    {
        throw new ArgumentException("--enforce-reads and --backend are only valid for build.");
    }

    if (enforceReads && backend != "ninja")
    {
        throw new ArgumentException("--enforce-reads requires --backend ninja; BuildXL monitors action file access itself.");
    }

    string toolset = Path.Combine(AppContext.BaseDirectory, "toolset");
    string engine = Path.Combine(toolset, "MSBuild.dll");
    string host = GetDotNetHost();
    string project = Path.GetFullPath(args[1]);

    if (!File.Exists(engine))
    {
        Console.Error.WriteLine($"genbuild: the app toolset is missing: '{engine}'. Build genbuild.proj first.");
        return 1;
    }

    ProcessStartInfo start = new(host) { UseShellExecute = false };
    // NuGet's runtime closure normally comes from the SDK driver's dependency manifest.
    start.ArgumentList.Add("exec");
    start.ArgumentList.Add("--additional-deps");
    start.ArgumentList.Add(Path.Combine(toolset, "Toolset.deps.json"));
    start.ArgumentList.Add(engine);
    start.ArgumentList.Add(project);
    start.ArgumentList.Add("-nologo");
    start.ArgumentList.Add("-m:1");
    start.ArgumentList.Add("-nr:false");
    start.ArgumentList.Add("-p:MSBuildRestoreGraphInputs=true");
    start.ArgumentList.Add($"-p:MSBuildGraphNuGetInputsTaskAssembly={Path.Combine(toolset, "Sdks", "Microsoft.NET.Sdk", "tools", "net11.0", "Microsoft.NET.Build.Tasks.dll")}");
    start.ArgumentList.Add($"-p:MSBuildGraphSdkBindingsDirectory={Path.Combine(Path.GetDirectoryName(project)!, "obj", "genbuild", "sdk-bindings")}");

    if (args[0] == "restore")
    {
        start.ArgumentList.Add("-t:Restore");
    }
    else
    {
        // Package SDK discovery belongs to Restore, not hardened construction.
        start.Environment["MSBUILDDISABLENUGETSDKRESOLVER"] = "1";
        string graph = Path.Combine(Path.GetDirectoryName(project)!, "obj", "genbuild",
            backend == "ninja" ? "build.ninja" : "config.dsc");
        start.ArgumentList.Add("-t:Build");
        start.ArgumentList.Add("--hardened-graph");
        start.ArgumentList.Add($"-p:MSBuildEmitActionGraph={graph}");
        start.ArgumentList.Add($"-p:MSBuildActionTaskHost={Path.Combine(toolset, "action-host", "MSBuild.ActionTaskHost.dll")}");
        start.ArgumentList.Add($"-p:MSBuildActionTaskClient={Path.Combine(toolset, "action-host", "MSBuild.ActionTaskClient")}");
        start.ArgumentList.Add($"-p:MSBuildActionToolHost={Path.Combine(toolset, "tool-host", "GenBuild.ToolHost.dll")}");
        start.ArgumentList.Add($"-p:MSBuildActionDotNetHost={host}");
    }

    foreach (string argument in forwarded)
    {
        start.ArgumentList.Add(argument);
    }

    if (enforceReads)
    {
        string launcher = Path.Combine(toolset, "read-sandbox", "genbuild-landlock");
        if (!OperatingSystem.IsLinux() || !File.Exists(launcher))
        {
            throw new InvalidOperationException("Read enforcement requires the packaged Linux Landlock launcher.");
        }

        start.ArgumentList.Add($"-p:MSBuildActionSandboxLauncher={launcher}");
        // A compiler server started inside one action's Landlock domain would confine later compilations to its reads.
        start.ArgumentList.Add("-p:UseSharedCompilation=false");
    }

    start.Environment["DOTNET_HOST_PATH"] = host;
    start.Environment["MSBUILD_EXE_PATH"] = engine;
    start.Environment["MSBuildSDKsPath"] = Path.Combine(toolset, "Sdks");
    start.Environment["MSBuildExtensionsPath"] = toolset;
    start.Environment["MSBuildExtensionsPath32"] = toolset;
    start.Environment["NetCoreRoot"] = toolset + Path.DirectorySeparatorChar;
    start.Environment["MSBuildEnableWorkloadResolver"] = "false";
    start.Environment["MSBUILDUSESERVER"] = "0";
    start.Environment["MSBUILDDISABLENODEREUSE"] = "1";

    using Process process = Process.Start(start)
        ?? throw new InvalidOperationException("MSBuild could not be started.");
    process.WaitForExit();
    return process.ExitCode;
}
catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or ArgumentException or InvalidOperationException)
{
    Console.Error.WriteLine($"genbuild: {ex.Message}");
    return 1;
}

static string GetDotNetHost()
{
    string? configuredHost = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
    if (!string.IsNullOrEmpty(configuredHost))
    {
        return configuredHost;
    }

    string? processPath = Environment.ProcessPath;
    if (!string.IsNullOrEmpty(processPath) &&
        string.Equals(Path.GetFileNameWithoutExtension(processPath), "dotnet", StringComparison.OrdinalIgnoreCase))
    {
        return processPath;
    }

    string? dotnetRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT");
    if (!string.IsNullOrEmpty(dotnetRoot))
    {
        string rootHost = Path.Combine(dotnetRoot, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
        if (File.Exists(rootHost))
        {
            return rootHost;
        }
    }

    return OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
}
