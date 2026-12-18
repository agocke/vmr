using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Resources;
using System.Text.Json;

[assembly: AssemblyCompany("Company \"quote\" \\ value")]
[assembly: AssemblyCopyright("Copyright (c) satellite fixture")]
[assembly: AssemblyDescription("Satellite description\nsecond line")]
[assembly: AssemblyFileVersion("1.2.3.456")]
[assembly: AssemblyInformationalVersion("1.2.3+satellites")]
[assembly: AssemblyProduct("Satellite Product")]
[assembly: AssemblyTitle("Satellite Title")]

internal static class Program
{
    private static void Main(string[] args)
    {
        if (args[0] is "direct-graph" or "server-graph")
        {
            CheckGraph(args[1], shared: args[0] == "server-graph");
            return;
        }

        Assembly parent = typeof(Program).Assembly;
        ResourceManager resources = new("SatelliteFixture.Strings", parent);
        foreach (string culture in new[] { "fr", "de" })
        {
            string expected = culture == "fr" ? "Bonjour!" : "Hallo!";
            if (resources.GetString("Hello", new CultureInfo(culture)) != expected)
            {
                throw new Exception("Satellite lookup did not return the localized resource.");
            }

            Assembly satellite = Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, culture, "SatelliteFixture.resources.dll"));
            if (satellite.GetName().Version.ToString() != args[0] || satellite.GetName().CultureName != culture)
            {
                throw new Exception("Satellite identity must come from the parent DLL and resource culture.");
            }

            foreach (CustomAttributeData attribute in parent.GetCustomAttributesData())
            {
                string name = attribute.AttributeType.Name;
                if (name == nameof(AssemblyCompanyAttribute) || name == nameof(AssemblyCopyrightAttribute) ||
                    name == nameof(AssemblyDescriptionAttribute) || name == nameof(AssemblyFileVersionAttribute) ||
                    name == nameof(AssemblyInformationalVersionAttribute) || name == nameof(AssemblyProductAttribute) ||
                    name == nameof(AssemblyTitleAttribute))
                {
                    CustomAttributeData actual = satellite.GetCustomAttributesData().Single(item => item.AttributeType == attribute.AttributeType);
                    if (!Equals(attribute.ConstructorArguments[0].Value, actual.ConstructorArguments[0].Value))
                    {
                        throw new Exception("Satellite attribute differs from its parent: " + name);
                    }
                }
            }

            AssemblyMetadataAttribute metadata = satellite.GetCustomAttributes<AssemblyMetadataAttribute>().Single(item => item.Key == "Fixture");
            if (metadata.Value != "authored \"quote\" \\ value")
            {
                throw new Exception("Authored satellite attribute was lost or incorrectly escaped.");
            }
        }

        Console.WriteLine("Satellite identities, attributes and translated resources verified: " + args[0]);
    }

    private static void CheckGraph(string graph, bool shared)
    {
        int compilers = 0;
        foreach (string command in File.ReadLines(graph).Where(line => line.StartsWith("  command = ")))
        {
            string response;
            if (command.Contains("MSBuild.ActionTaskClient' '--request'"))
            {
                string file = Directory.GetFiles(graph + ".actions", "*.json").Single(path => command.Contains(path));
                using JsonDocument manifest = JsonDocument.Parse(File.ReadAllText(file));
                JsonElement invocation = manifest.RootElement;
                JsonElement parameters = invocation.GetProperty("parameters");
                if (!shared || invocation.GetProperty("taskType").GetString() != "Microsoft.CodeAnalysis.BuildTasks.Csc" ||
                    parameters.TryGetProperty("Persistant", out _) ||
                    parameters.GetProperty("UseSharedCompilation").GetProperty("scalar").GetString() != "true" ||
                    parameters.GetProperty("NoConfig").GetProperty("scalar").GetString() != "true" ||
                    !parameters.GetProperty("DeclaredInputs").GetProperty("items").EnumerateArray().Any(
                        item => item.GetProperty("itemSpec").GetString().EndsWith("/VBCSCompiler.dll")) ||
                    !parameters.GetProperty("DeclaredOutputs").GetProperty("items").EnumerateArray().Any(
                        item => item.GetProperty("itemSpec").GetString().EndsWith(".dll")))
                {
                    throw new Exception("Expected an execution-phase Csc invocation with declared compiler and assembly files.");
                }
                response = parameters.GetProperty("PreparedResponseFileCommands").GetProperty("scalar").GetString();
            }
            else if (command.Contains("/csc.dll"))
            {
                if (shared || !command.Contains("/noconfig") || command.Contains(" '/shared'"))
                {
                    throw new Exception("Only isolated compilation should run csc.dll directly.");
                }
                string file = Directory.GetFiles(graph + ".actions", "*.rsp").Single(path => command.Contains("@" + path));
                response = File.ReadAllText(file);
            }
            else
            {
                continue;
            }

            compilers++;
            if (response.Contains("/__MSBuildSandbox Path/operand ") || !response.Contains("/deterministic+") ||
                !response.Contains("/pathmap:"))
            {
                throw new Exception("Expected deterministic compiler commands with resolved paths.");
            }
        }

        if (compilers != 3)
        {
            throw new Exception("Expected one primary and two satellite compiler actions.");
        }
    }
}
