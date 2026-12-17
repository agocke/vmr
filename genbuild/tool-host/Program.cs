// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text.Json;
using GenBuild;

try
{
    if (args is not [string response] || !response.StartsWith('@') || response.Length == 1)
    {
        throw new ArgumentException("Usage: dotnet GenBuild.ToolHost.dll @invocation.json");
    }

    using var document = JsonDocument.Parse(File.ReadAllBytes(response[1..]));
    JsonElement request = document.RootElement;
    if (request.GetProperty("version").GetInt32() != 2)
    {
        throw new InvalidDataException("Unsupported tool invocation version.");
    }

    string assemblyPath = request.GetProperty("taskAssembly").GetString()!;
    string typeName = request.GetProperty("taskType").GetString()!;
    var parameters = request.GetProperty("parameters").EnumerateObject()
        .ToDictionary(p => p.Name, p => p.Value, StringComparer.OrdinalIgnoreCase);
    var inputs = new HashSet<string>(Paths(parameters["DeclaredInputs"]), StringComparer.Ordinal);
    string[] outputs = Paths(parameters["DeclaredOutputs"]);

    // Do not probe a tool directory or require a dependency manifest for a future assembly.
    // A dependency is the tool's declared sibling, else the one declared input with its file name.
    AssemblyLoadContext.Default.Resolving += (context, name) =>
    {
        string file = name.Name + ".dll";
        string sibling = Path.Combine(Path.GetDirectoryName(assemblyPath)!, file);
        if (inputs.Contains(sibling))
        {
            return context.LoadFromAssemblyPath(sibling);
        }

        string[] declared = inputs.Where(input => Path.GetFileName(input) == file).Take(2).ToArray();
        return declared.Length switch
        {
            1 => context.LoadFromAssemblyPath(declared[0]),
            0 => null,
            _ => throw new InvalidDataException($"Ambiguous declared inputs for {name.Name}: {string.Join(", ", declared)}."),
        };
    };
    Type type = AssemblyLoadContext.Default.LoadFromAssemblyPath(assemblyPath).GetType(typeName, throwOnError: true)!;
    if (!type.IsPublic || type.IsAbstract || !typeof(ITool).IsAssignableFrom(type))
    {
        throw new InvalidDataException($"Expected a public, concrete GenBuild.ITool: {typeName}.");
    }

    var tool = (ITool)Activator.CreateInstance(type)!;
    var nullability = new NullabilityInfoContext();
    foreach (PropertyInfo property in type.GetProperties(BindingFlags.Instance | BindingFlags.Public))
    {
        bool required = property.IsDefined(typeof(RequiredMemberAttribute));
        if (!parameters.Remove(property.Name, out JsonElement value))
        {
            if (required)
            {
                throw new InvalidDataException($"Missing required parameter '{property.Name}' for {typeName}.");
            }
            continue;
        }

        if (property.SetMethod is not { IsPublic: true } || property.GetIndexParameters().Length != 0)
        {
            throw new InvalidDataException($"Parameter '{property.Name}' is not writable on {typeName}.");
        }

        try
        {
            // Unset switches and empty single-item expressions retain their defaults. As MSBuild
            // leaves an empty task parameter unset, so is an empty optional nullable string or vector.
            // Other empty strings and vectors are values in their own right.
            if (!required &&
                ((property.PropertyType == typeof(bool) && value.GetProperty("scalar").GetString() == "") ||
                 (property.PropertyType == typeof(ToolItem) && value.GetProperty("items").GetArrayLength() == 0) ||
                 (IsEmpty(value, property.PropertyType) && nullability.Create(property).WriteState == NullabilityState.Nullable)))
            {
                continue;
            }
            property.SetValue(tool, Bind(value, property.PropertyType));
        }
        catch (Exception ex)
        {
            throw new InvalidDataException($"Cannot bind '{property.Name}' on {typeName} as {property.PropertyType}.", ex);
        }
    }

    // A tool can opt into binding the declarations to validate its own path parameters.
    parameters.Remove("DeclaredInputs");
    parameters.Remove("DeclaredOutputs");
    if (parameters.Count != 0)
    {
        throw new InvalidDataException($"Unknown parameter '{parameters.Keys.First()}' for {typeName}.");
    }

    int result = tool.Execute();
    if (result == 0 && ToolLog.HasErrors)
    {
        result = 1;
    }
    if (result == 0)
    {
        foreach (string output in outputs)
        {
            if (!File.Exists(output))
            {
                throw new InvalidDataException($"{typeName} did not produce declared output '{output}'.");
            }
        }
    }
    return result;
}
catch (Exception ex)
{
    // Formatting a stack trace can open undeclared PDBs in the tool directory.
    for (Exception? error = ex; error is not null; error = error.InnerException)
    {
        Console.Error.WriteLine($"genbuild tool: {error.Message}");
    }
    return 1;
}

static bool IsEmpty(JsonElement value, Type type) =>
    type == typeof(string) ? value.GetProperty("scalar").GetString() == "" :
    type.IsSZArray && value.GetProperty("items").GetArrayLength() == 0;

static string[] Paths(JsonElement value) => value.GetProperty("items").EnumerateArray()
    .Select(item => Path.GetFullPath(item.GetProperty("itemSpec").GetString()!)).ToArray();

static object Bind(JsonElement value, Type type)
{
    if (type.IsSZArray)
    {
        Type element = type.GetElementType()!;
        JsonElement items = value.GetProperty("items");
        Array array = Array.CreateInstance(element, items.GetArrayLength());
        int index = 0;
        foreach (JsonElement item in items.EnumerateArray())
        {
            array.SetValue(ReadItem(item, element), index++);
        }
        return array;
    }

    return type == typeof(ToolItem)
        ? ReadItem(value.GetProperty("items").EnumerateArray().Single(), type)
        : Parse(value.GetProperty("scalar").GetString()!, type);
}

static object ReadItem(JsonElement item, Type type)
{
    string spec = item.GetProperty("itemSpec").GetString()!;
    return type == typeof(ToolItem)
        ? new ToolItem(spec, item.GetProperty("metadata").EnumerateObject()
            .ToDictionary(p => p.Name, p => p.Value.GetString()!, StringComparer.OrdinalIgnoreCase))
        : Parse(spec, type);
}

static object Parse(string text, Type type)
{
    type = Nullable.GetUnderlyingType(type) ?? type;
    if (type.IsEnum)
    {
        return Enum.Parse(type, text, ignoreCase: true);
    }
    if (type == typeof(bool))
    {
        return text.ToUpperInvariant() switch
        {
            "YES" or "ON" or "!FALSE" or "!NO" or "!OFF" => true,
            "NO" or "OFF" or "!TRUE" or "!YES" or "!ON" => false,
            _ => bool.Parse(text),
        };
    }
    if (type == typeof(string) || type.IsPrimitive || type == typeof(decimal))
    {
        return Convert.ChangeType(text, type, CultureInfo.InvariantCulture);
    }
    throw new NotSupportedException($"Unsupported tool parameter type: {type}.");
}
