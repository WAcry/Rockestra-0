using Rockestra.Core;
using Rockestra.Tooling;
using System.Text.Json;

namespace Rockestra.Cli;

public static class Program
{
    public static int Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help")
        {
            Console.WriteLine("Rockestra CLI");
            Console.WriteLine();
            Console.WriteLine("Usage:");
            Console.WriteLine("  rockestra --version");
            Console.WriteLine("  rockestra normalize <bundle.json>");
            Console.WriteLine("  rockestra validate <bundle.json> [--manifest <manifest.json>]");
            return 0;
        }

        if (args[0] is "-v" or "--version")
        {
            Console.WriteLine(ToolingInfo.Version);
            return 0;
        }

        return args[0] switch
        {
            "normalize" => RunNormalize(args),
            "validate" => RunValidate(args),
            _ => FailUnknownCommand(args[0]),
        };
    }

    private static int RunNormalize(string[] args)
    {
        if (args.Length != 2)
        {
            Console.Error.WriteLine("Usage: rockestra normalize <bundle.json>");
            return 2;
        }

        try
        {
            var input = File.ReadAllText(args[1]);
            var normalized = ArtifactBundleJson.Normalize(input);
            Console.WriteLine(normalized);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 2;
        }
    }

    private static int RunValidate(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("Usage: rockestra validate <bundle.json> [--manifest <manifest.json>]");
            return 2;
        }

        try
        {
            string? bundlePath = null;
            string? manifestPath = null;

            for (var i = 1; i < args.Length; i++)
            {
                var arg = args[i];

                if (arg == "--manifest")
                {
                    if (i + 1 >= args.Length)
                    {
                        Console.Error.WriteLine("Missing value for --manifest.");
                        return 2;
                    }

                    manifestPath = args[++i];
                    continue;
                }

                if (arg.Length != 0 && arg[0] == '-')
                {
                    Console.Error.WriteLine($"Unknown option: {arg}");
                    return 2;
                }

                if (bundlePath is null)
                {
                    bundlePath = arg;
                    continue;
                }

                Console.Error.WriteLine("Usage: rockestra validate <bundle.json> [--manifest <manifest.json>]");
                return 2;
            }

            if (bundlePath is null)
            {
                Console.Error.WriteLine("Usage: rockestra validate <bundle.json> [--manifest <manifest.json>]");
                return 2;
            }

            var input = File.ReadAllText(bundlePath);
            var bundle = ArtifactBundleJson.Parse(input);

            FlowRegistry registry;
            ModuleCatalog catalog;

            if (manifestPath is null)
            {
                registry = BuildSchemaOnlyFlowRegistry(bundle);
                catalog = BuildSchemaOnlyModuleCatalog(bundle);
            }
            else
            {
                var manifest = File.ReadAllText(manifestPath);
                BuildManifestRegistryAndCatalog(manifest, out registry, out catalog);
            }

            var result = ArtifactValidator.Validate(bundle, registry, catalog);

            foreach (var d in result.Diagnostics)
            {
                Console.Error.WriteLine($"{d.Severity} {d.Code} {d.Path}: {d.Message}");
            }

            return result.HasErrors ? 1 : 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 2;
        }
    }

    private static int FailUnknownCommand(string command)
    {
        Console.Error.WriteLine($"Unknown command: {command}");
        return 2;
    }

    private static FlowRegistry BuildSchemaOnlyFlowRegistry(ArtifactBundle bundle)
    {
        var flowSlots = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

        if (bundle.Base?.Flows is not null)
        {
            foreach (var (flowId, flow) in bundle.Base.Flows)
            {
                if (!flowSlots.TryGetValue(flowId, out var slots))
                {
                    slots = new HashSet<string>(StringComparer.Ordinal);
                    flowSlots.Add(flowId, slots);
                }

                if (flow.Slots is null)
                {
                    continue;
                }

                foreach (var slotId in flow.Slots.Keys)
                {
                    if (!string.IsNullOrEmpty(slotId))
                    {
                        slots.Add(slotId);
                    }
                }
            }
        }

        if (bundle.Overlays is not null)
        {
            foreach (var overlay in bundle.Overlays)
            {
                if (overlay.Flows is null)
                {
                    continue;
                }

                foreach (var (flowId, flow) in overlay.Flows)
                {
                    if (!flowSlots.TryGetValue(flowId, out var slots))
                    {
                        slots = new HashSet<string>(StringComparer.Ordinal);
                        flowSlots.Add(flowId, slots);
                    }

                    if (flow.Slots is null)
                    {
                        continue;
                    }

                    foreach (var slotId in flow.Slots.Keys)
                    {
                        if (!string.IsNullOrEmpty(slotId))
                        {
                            slots.Add(slotId);
                        }
                    }
                }
            }
        }

        var builder = new FlowRegistryBuilder();
        foreach (var (flowId, slotIds) in flowSlots)
        {
            if (string.IsNullOrEmpty(flowId))
            {
                continue;
            }

            builder.Flow<int>(
                flowId: flowId,
                declaredSlotIds: slotIds.OrderBy(static x => x, StringComparer.Ordinal).ToArray(),
                blueprint: static ctx => new ValueTask<Outcome<int>>(Outcome<int>.Ok(0)));
        }

        return builder.Build();
    }

    private static ModuleCatalog BuildSchemaOnlyModuleCatalog(ArtifactBundle bundle)
    {
        var moduleTypeIds = new HashSet<string>(StringComparer.Ordinal);

        if (bundle.Base?.Flows is not null)
        {
            foreach (var flow in bundle.Base.Flows.Values)
            {
                if (flow.Slots is null)
                {
                    continue;
                }

                foreach (var slot in flow.Slots.Values)
                {
                    if (slot.Calls is not null)
                    {
                        foreach (var call in slot.Calls)
                        {
                            if (!string.IsNullOrEmpty(call.Use))
                            {
                                moduleTypeIds.Add(call.Use);
                            }
                        }
                    }

                    if (slot.Steps is not null)
                    {
                        foreach (var step in slot.Steps)
                        {
                            if (!string.IsNullOrEmpty(step.Use))
                            {
                                moduleTypeIds.Add(step.Use);
                            }
                        }
                    }
                }
            }
        }

        if (bundle.Overlays is not null)
        {
            foreach (var overlay in bundle.Overlays)
            {
                if (overlay.Flows is null)
                {
                    continue;
                }

                foreach (var flow in overlay.Flows.Values)
                {
                    if (flow.Slots is null)
                    {
                        continue;
                    }

                    foreach (var slot in flow.Slots.Values)
                    {
                        if (slot.CallOverrides is not null)
                        {
                            foreach (var call in slot.CallOverrides.Values)
                            {
                                if (!string.IsNullOrEmpty(call.Use))
                                {
                                    moduleTypeIds.Add(call.Use);
                                }
                            }
                        }

                        if (slot.StepOverrides is not null)
                        {
                            foreach (var step in slot.StepOverrides.Values)
                            {
                                if (!string.IsNullOrEmpty(step.Use))
                                {
                                    moduleTypeIds.Add(step.Use);
                                }
                            }
                        }
                    }
                }
            }
        }

        var builder = new ModuleCatalogBuilder();
        var module = new SchemaOnlyModule();

        foreach (var moduleTypeId in moduleTypeIds.OrderBy(static x => x, StringComparer.Ordinal))
        {
            builder.AddSingleton<SchemaOnlyModule, int, int, int>(
                moduleTypeId: moduleTypeId,
                kind: "tooling",
                semantics: ModuleSemantics.Idempotent,
                module);
        }

        return builder.Build();
    }

    private static void BuildManifestRegistryAndCatalog(string json, out FlowRegistry registry, out ModuleCatalog catalog)
    {
        ArgumentException.ThrowIfNullOrEmpty(json);

        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        });

        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("Validation manifest root must be a JSON object.");
        }

        var flowSlots = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

        if (root.TryGetProperty("flows", out var flowsElement) && flowsElement.ValueKind != JsonValueKind.Null)
        {
            if (flowsElement.ValueKind != JsonValueKind.Object)
            {
                throw new JsonException("'flows' must be a JSON object.");
            }

            foreach (var flowProp in flowsElement.EnumerateObject())
            {
                var flowId = flowProp.Name;
                if (string.IsNullOrEmpty(flowId))
                {
                    continue;
                }

                if (!flowSlots.TryGetValue(flowId, out var slots))
                {
                    slots = new HashSet<string>(StringComparer.Ordinal);
                    flowSlots.Add(flowId, slots);
                }

                var flow = flowProp.Value;
                if (flow.ValueKind == JsonValueKind.Null)
                {
                    continue;
                }

                if (flow.ValueKind != JsonValueKind.Object)
                {
                    throw new JsonException("Flow entry must be a JSON object.");
                }

                if (!flow.TryGetProperty("slots", out var slotsElement) || slotsElement.ValueKind == JsonValueKind.Null)
                {
                    continue;
                }

                if (slotsElement.ValueKind != JsonValueKind.Array)
                {
                    throw new JsonException("'slots' must be a JSON array.");
                }

                foreach (var slotItem in slotsElement.EnumerateArray())
                {
                    if (slotItem.ValueKind != JsonValueKind.String)
                    {
                        throw new JsonException("'slots' items must be strings.");
                    }

                    var slotId = slotItem.GetString();
                    if (!string.IsNullOrEmpty(slotId))
                    {
                        slots.Add(slotId);
                    }
                }
            }
        }

        var moduleTypeIds = new HashSet<string>(StringComparer.Ordinal);

        if (root.TryGetProperty("modules", out var modulesElement) && modulesElement.ValueKind != JsonValueKind.Null)
        {
            if (modulesElement.ValueKind != JsonValueKind.Array)
            {
                throw new JsonException("'modules' must be a JSON array.");
            }

            foreach (var moduleItem in modulesElement.EnumerateArray())
            {
                if (moduleItem.ValueKind != JsonValueKind.String)
                {
                    throw new JsonException("'modules' items must be strings.");
                }

                var moduleTypeId = moduleItem.GetString();
                if (!string.IsNullOrEmpty(moduleTypeId))
                {
                    moduleTypeIds.Add(moduleTypeId);
                }
            }
        }

        var registryBuilder = new FlowRegistryBuilder();

        foreach (var (flowId, slots) in flowSlots)
        {
            registryBuilder.Flow<int>(
                flowId: flowId,
                declaredSlotIds: slots.OrderBy(static x => x, StringComparer.Ordinal).ToArray(),
                blueprint: static ctx => new ValueTask<Outcome<int>>(Outcome<int>.Ok(0)));
        }

        registry = registryBuilder.Build();

        var catalogBuilder = new ModuleCatalogBuilder();
        var module = new SchemaOnlyModule();

        foreach (var moduleTypeId in moduleTypeIds.OrderBy(static x => x, StringComparer.Ordinal))
        {
            catalogBuilder.AddSingleton<SchemaOnlyModule, int, int, int>(
                moduleTypeId: moduleTypeId,
                kind: "tooling",
                semantics: ModuleSemantics.Idempotent,
                module);
        }

        catalog = catalogBuilder.Build();
    }

    private sealed class SchemaOnlyModule : IModule<int, int, int>
    {
        public ValueTask<Outcome<int>> ExecuteAsync(ModuleContext<int, int> ctx) => new(Outcome<int>.Ok(ctx.Input));
    }
}
