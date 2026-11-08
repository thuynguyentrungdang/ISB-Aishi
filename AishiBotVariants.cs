using System.Reflection;
using System.Reflection.Emit;
using System.Text.Json;
using System.Text.Json.Nodes;
using HarmonyLib;
using Microsoft.Extensions.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.DI;
using SPTarkov.Server.Core.Generators.Bot;
using SPTarkov.Server.Core.Generators.Loot;
using SPTarkov.Server.Core.Helpers.Bot;
using SPTarkov.Server.Core.Helpers.Server;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Spt.Bots;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Utils.Json;
using Path = System.IO.Path;

namespace Aishi;

[Injectable(TypePriority = int.MaxValue - 2)]
public sealed class AishiBotVariants(TemplateTable templates, ModHelper mods, BotGeneratorHelper generator, ILogger<AishiBotVariants> logger) : IOnLoad
{
    private const string HarmonyId = "com.samc137.aishi.bot-variants";
    private static readonly HashSet<string> EquipmentClasses = new(StringComparer.Ordinal)
    {
        "5448e54d4bdc2dcc718b4568", "5448e5284bdc2dcb718b4567", "57bef4c42459772e8d35a53b", "5a341c4086f77401f2541505", "5645bcb74bdc2ded0b8b4578"
    };
    private static readonly HashSet<string> ExcludedItems = new(StringComparer.Ordinal)
    {
        "9b9a352c2f205a6eb7dcc69c", "544dac9ec61f5b779d460600"
    };
    private static readonly HashSet<string> VisualProperties = new(StringComparer.OrdinalIgnoreCase)
    {
        "Prefab", "Name", "ShortName", "Description", "BackgroundColor", "CanSellOnRagfair", "CanRequireOnRagfair",
        "InsuranceDisabled", "IsAlwaysAvailableForInsurance", "ExaminedByDefault", "FleaBlacklist", "PushToFleaBlacklist", "addtoItemBlacklist"
    };
    private static readonly JsonSerializerOptions PropertyJson = CreatePropertyJson();
    private static AishiBotVariants? active;
    private static ApbsAdapter? apbsAdapter;
    [ThreadStatic] private static EquipmentScope? equipmentScope;
    [ThreadStatic] private static LootScope? lootScope;
    [ThreadStatic] private static ApbsScope? apbsScope;
    private readonly Dictionary<MongoId, MongoId> mothers = [];
    private readonly Dictionary<MongoId, TemplateItem> variants = [];
    private readonly BotGeneratorHelper compatibility = generator;

    private static JsonSerializerOptions CreatePropertyJson()
    {
        var options = new JsonSerializerOptions();
        foreach (var converter in new SptJsonConverterRegistrator().GetJsonConverters()) options.Converters.Add(converter);
        return options;
    }

    private sealed class PoolSelection(Dictionary<MongoId, double> pool, Dictionary<MongoId, MongoId[]> candidates)
    {
        internal readonly Dictionary<MongoId, double> Pool = pool;
        internal readonly Dictionary<MongoId, MongoId[]> Candidates = candidates;
    }

    private sealed class EquipmentScope(GenerateEquipmentProperties settings, PoolSelection selection, EquipmentScope? previous)
    {
        internal readonly GenerateEquipmentProperties Settings = settings;
        internal readonly PoolSelection Selection = selection;
        internal readonly EquipmentScope? Previous = previous;
        internal readonly Dictionary<MongoId, double>? OriginalPool = settings.RootEquipmentPool;
        internal readonly Dictionary<MongoId, Dictionary<string, HashSet<MongoId>>>? OriginalMods = settings.ModPool;
        internal Dictionary<MongoId, Dictionary<string, HashSet<MongoId>>>? LocalMods;
    }

    private sealed class LootScope(PoolSelection selection, LootScope? previous)
    {
        internal readonly PoolSelection Selection = selection;
        internal readonly LootScope? Previous = previous;
    }

    private sealed class ApbsAdapter(Type settings)
    {
        internal readonly PropertyInfo Pool = Require(settings, "RootEquipmentPool", typeof(Dictionary<MongoId, double>));
        internal readonly PropertyInfo Mods = Require(settings, "ModPool", typeof(Dictionary<MongoId, Dictionary<string, HashSet<MongoId>>>));
        internal readonly PropertyInfo Inventory = Require(settings, "Inventory", typeof(BotBaseInventory));
        internal readonly PropertyInfo Slot = settings.GetProperty("RootEquipmentSlot") ?? throw new MissingMemberException(settings.FullName, "RootEquipmentSlot");

        private static PropertyInfo Require(Type settings, string name, Type expected)
        {
            var property = settings.GetProperty(name);
            return property?.PropertyType == expected && property.CanRead && property.CanWrite ? property : throw new MissingMemberException(settings.FullName, name);
        }
    }

    private sealed class ApbsScope(object settings, ApbsScope? previous)
    {
        internal readonly object Settings = settings;
        internal EquipmentScope? Bridge;
        internal readonly ApbsScope? Previous = previous;
    }

    public Task OnLoadAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        LoadFamilies(Path.Combine(mods.GetAbsolutePathToModFolder(Assembly.GetExecutingAssembly()), "db", "CustomItems"));
        var harmony = new Harmony(HarmonyId);
        active = this;
        try
        {
            var equipment = AccessTools.Method(typeof(BotInventoryGenerator), "GenerateEquipment", [typeof(GenerateEquipmentProperties)])
                ?? throw new MissingMethodException("BotInventoryGenerator.GenerateEquipment");
            var loot = AccessTools.Method(typeof(BotLootGenerator), "AddLootFromPool")
                ?? throw new MissingMethodException("BotLootGenerator.AddLootFromPool");
            harmony.Patch(equipment,
                prefix: new HarmonyMethod(typeof(AishiBotVariants), nameof(BeginEquipment)) { priority = Priority.Last },
                transpiler: new HarmonyMethod(typeof(AishiBotVariants), nameof(TranspileEquipment)),
                finalizer: new HarmonyMethod(typeof(AishiBotVariants), nameof(EndEquipment)));
            harmony.Patch(loot,
                prefix: new HarmonyMethod(typeof(AishiBotVariants), nameof(BeginLoot)) { priority = Priority.Last },
                transpiler: new HarmonyMethod(typeof(AishiBotVariants), nameof(TranspileLoot)),
                finalizer: new HarmonyMethod(typeof(AishiBotVariants), nameof(EndLoot)));
            InstallApbs(harmony);
        }
        catch
        {
            harmony.UnpatchSelf();
            active = null;
            throw;
        }
        logger.LogInformation("[Aishi] Cosmetic bot equipment grouped into {Families} native families ({Variants} variants).", mothers.Values.Distinct().Count(), mothers.Count);
        return Task.CompletedTask;
    }

    private void InstallApbs(Harmony harmony)
    {
        var inventory = AppDomain.CurrentDomain.GetAssemblies().Select(assembly => assembly.GetType("ProgressiveBotSystem.Generators.CustomBotInventoryGenerator", false)).FirstOrDefault(type => type != null);
        if (inventory == null) return;
        var equipment = inventory.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Single(method => method.Name == "GenerateEquipment" && method.ReturnType == typeof(bool) && method.GetParameters().Length == 2);
        apbsAdapter = new(equipment.GetParameters()[0].ParameterType);
        var lootType = inventory.Assembly.GetType("ProgressiveBotSystem.Generators.CustomBotLootGenerator", true)!;
        var loot = AccessTools.Method(lootType, "AddLootFromPool") ?? throw new MissingMethodException(lootType.FullName, "AddLootFromPool");
        if (loot.GetParameters().Length != 9 || loot.GetParameters()[1].ParameterType != typeof(Dictionary<MongoId, double>))
            throw new InvalidOperationException("Aishi APBS native loot pool boundary changed.");
        harmony.Patch(equipment,
            prefix: new HarmonyMethod(typeof(AishiBotVariants), nameof(BeginApbsEquipment)) { priority = Priority.Last },
            transpiler: new HarmonyMethod(typeof(AishiBotVariants), nameof(TranspileEquipment)),
            finalizer: new HarmonyMethod(typeof(AishiBotVariants), nameof(EndApbsEquipment)));
        harmony.Patch(loot,
            prefix: new HarmonyMethod(typeof(AishiBotVariants), nameof(BeginLoot)) { priority = Priority.Last },
            transpiler: new HarmonyMethod(typeof(AishiBotVariants), nameof(TranspileLoot)),
            finalizer: new HarmonyMethod(typeof(AishiBotVariants), nameof(EndLoot)));
        logger.LogInformation("[Aishi] Cosmetic family generation integrated with APBS equipment and loot pools.");
    }

    internal void LoadFamilies(string root)
    {
        var direct = new Dictionary<MongoId, MongoId>();
        var fingerprints = new Dictionary<MongoId, JsonNode?>();
        JsonNode? Fingerprint(TemplateItem item)
        {
            if (fingerprints.TryGetValue(item.Id, out var found)) return found;
            var node = JsonSerializer.SerializeToNode(item.Properties, PropertyJson) as JsonObject;
            if (node != null)
            {
                foreach (var key in node.Select(row => row.Key).Where(VisualProperties.Contains).ToArray()) node.Remove(key);
                foreach (var key in new[] { "Slots", "Grids" })
                {
                    var actual = node.FirstOrDefault(row => row.Key.Equals(key, StringComparison.OrdinalIgnoreCase)).Value;
                    if (actual is not JsonArray collection) continue;
                    foreach (var slot in collection.OfType<JsonObject>())
                        foreach (var name in slot.Select(row => row.Key).Where(name => name is "_id" or "_parent" || name.Equals("Id", StringComparison.OrdinalIgnoreCase) || name.Equals("Parent", StringComparison.OrdinalIgnoreCase)).ToArray())
                            slot.Remove(name);
                }
            }
            fingerprints[item.Id] = node;
            return node;
        }
        var options = new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };
        if (!Directory.Exists(root)) return;
        foreach (var file in Directory.EnumerateFiles(root, "*.json", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            using var document = JsonDocument.Parse(File.ReadAllText(file), options);
            if (document.RootElement.ValueKind != JsonValueKind.Object) continue;
            foreach (var entry in document.RootElement.EnumerateObject())
            {
                var data = entry.Value;
                if (!MongoId.IsValidMongoId(entry.Name) || ExcludedItems.Contains(entry.Name) || AishiAnomalyPolicy.Ids.Contains(entry.Name) ||
                    data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("itemTplToClone", out var source) || source.ValueKind != JsonValueKind.String ||
                    !MongoId.IsValidMongoId(source.GetString() ?? "") || !templates.Items.TryGetValue(entry.Name, out var variant) ||
                    !templates.Items.TryGetValue(source.GetString()!, out var mother) || variant.Properties == null || mother.Properties == null ||
                    variant.Parent != mother.Parent || !EquipmentClasses.Contains(variant.Parent.ToString())) continue;
                if (data.TryGetProperty("syncOriginalPrices", out var sync) && sync.ValueKind == JsonValueKind.False) continue;
                if (data.TryGetProperty("locales", out var locales) && locales.TryGetProperty("en", out var english) && english.TryGetProperty("name", out var name) &&
                    (name.GetString()?.Contains("Blue Force Gear", StringComparison.OrdinalIgnoreCase) == true || name.GetString()?.StartsWith("KTE ", StringComparison.Ordinal) == true)) continue;
                bool visualDefinition = data.TryGetProperty("overrideProperties", out var overrides) && overrides.ValueKind == JsonValueKind.Object &&
                    overrides.EnumerateObject().All(property => VisualProperties.Contains(property.Name));
                if (!visualDefinition && !JsonNode.DeepEquals(Fingerprint(variant), Fingerprint(mother))) continue;
                direct[variant.Id] = mother.Id;
                variants[variant.Id] = variant;
            }
        }
        foreach (var (id, source) in direct)
        {
            var mother = source;
            var visited = new HashSet<MongoId> { id };
            while (direct.TryGetValue(mother, out var parent) && visited.Add(mother)) mother = parent;
            if (!visited.Contains(mother)) mothers[id] = mother;
        }
    }

    private PoolSelection Collapse(Dictionary<MongoId, double> source)
    {
        Dictionary<MongoId, double>? collapsed = null;
        var choices = new Dictionary<MongoId, List<MongoId>>();
        bool nativeFallback = source.Any(row => row.Value > 0 && double.IsFinite(row.Value) && !mothers.ContainsKey(row.Key));
        foreach (var (id, weight) in source)
        {
            if (!mothers.TryGetValue(id, out var mother)) continue;
            if (AishiItemBlacklistPatch.Policy.Contains(id.ToString())) continue;
            if (!(weight > 0) || !double.IsFinite(weight) || AishiItemBlacklistPatch.Policy.Contains(mother.ToString())) continue;
            if (!source.TryGetValue(mother, out var motherWeight) || !(motherWeight > 0) || !double.IsFinite(motherWeight))
            {
                if (nativeFallback)
                {
                    collapsed ??= new(source);
                    collapsed.Remove(id);
                }
                continue;
            }
            collapsed ??= new(source);
            collapsed.Remove(id);
            if (!choices.TryGetValue(mother, out var list)) choices[mother] = list = [];
            list.Add(id);
        }
        return new(collapsed ?? source, choices.ToDictionary(row => row.Key, row => row.Value.OrderBy(id => id.ToString(), StringComparer.Ordinal).ToArray()));
    }

    private static void BeginEquipment(GenerateEquipmentProperties __0, out EquipmentScope? __state)
    {
        __state = null;
        if (active == null || __0.RootEquipmentPool == null) return;
        var selection = active.Collapse(__0.RootEquipmentPool);
        __state = new(__0, selection, equipmentScope);
        equipmentScope = __state;
        __0.RootEquipmentPool = selection.Pool;
    }

    private static Exception? EndEquipment(Exception? __exception, EquipmentScope? __state)
    {
        if (__state == null) return __exception;
        if (ReferenceEquals(__state.Settings.RootEquipmentPool, __state.Selection.Pool)) __state.Settings.RootEquipmentPool = __state.OriginalPool;
        if (__state.LocalMods != null && ReferenceEquals(__state.Settings.ModPool, __state.LocalMods)) __state.Settings.ModPool = __state.OriginalMods;
        if (ReferenceEquals(equipmentScope, __state)) equipmentScope = __state.Previous;
        return __exception;
    }

    private static TemplateItem ChooseEquipment(TemplateItem mother, GenerateEquipmentProperties settings)
    {
        var scope = equipmentScope;
        var owner = active;
        if (scope == null || owner == null || !ReferenceEquals(scope.Settings, settings) ||
            !scope.Selection.Candidates.TryGetValue(mother.Id, out var ids) || Random.Shared.Next(2) == 0) return mother;
        var equipped = settings.Inventory?.Items;
        if (equipped == null) return mother;
        var eligible = new List<TemplateItem>(ids.Length);
        foreach (var id in ids)
        {
            if (!owner.variants.TryGetValue(id, out var candidate) || AishiItemBlacklistPatch.Policy.Contains(id.ToString()) ||
                owner.compatibility.IsItemIncompatibleWithCurrentItems(equipped, id, settings.RootEquipmentSlot.ToString()).Incompatible == true) continue;
            if (settings.ModPool?.TryGetValue(mother.Id, out var parentMods) == true && settings.ModPool.TryGetValue(id, out var ownMods) &&
                (candidate.Properties?.Slots ?? []).Any(slot => slot.Required == true && slot.Name != null && parentMods.TryGetValue(slot.Name, out var parentPool) &&
                    ownMods.TryGetValue(slot.Name, out var ownPool) && !parentPool.Overlaps(ownPool))) continue;
            eligible.Add(candidate);
        }
        if (eligible.Count == 0) return mother;
        var selected = eligible[Random.Shared.Next(eligible.Count)];
        if (settings.ModPool?.TryGetValue(mother.Id, out var mods) == true)
        {
            settings.ModPool.TryGetValue(selected.Id, out var existing);
            var inherited = mods.ToDictionary(row => row.Key, row => new HashSet<MongoId>(row.Value), StringComparer.Ordinal);
            if (existing != null)
                foreach (var (slot, values) in inherited)
                    if (existing.TryGetValue(slot, out var allowed)) values.IntersectWith(allowed);
            scope.LocalMods = new(settings.ModPool) { [selected.Id] = inherited };
            settings.ModPool = scope.LocalMods;
        }
        return selected;
    }

    private static void BeginApbsEquipment(object __0, out ApbsScope? __state)
    {
        __state = null;
        if (apbsAdapter == null || active == null) return;
        __state = new(__0, apbsScope);
        apbsScope = __state;
    }

    private static void PrepareApbsEquipment(object settings)
    {
        var adapter = apbsAdapter;
        var frame = apbsScope;
        if (adapter == null || frame == null || frame.Bridge != null || !ReferenceEquals(frame.Settings, settings) ||
            !Enum.TryParse<SPTarkov.Server.Core.Models.Enums.EquipmentSlots>(adapter.Slot.GetValue(settings)?.ToString(), out var slot) ||
            adapter.Pool.GetValue(settings) is not Dictionary<MongoId, double> pool || adapter.Inventory.GetValue(settings) is not BotBaseInventory inventory) return;
        var bridge = new GenerateEquipmentProperties
        {
            RootEquipmentPool = pool,
            ModPool = adapter.Mods.GetValue(settings) as Dictionary<MongoId, Dictionary<string, HashSet<MongoId>>>,
            RootEquipmentSlot = slot,
            Inventory = inventory
        };
        BeginEquipment(bridge, out var scope);
        if (scope == null) return;
        frame.Bridge = scope;
        adapter.Pool.SetValue(settings, bridge.RootEquipmentPool);
    }

    private static TemplateItem ChooseApbsEquipment(TemplateItem mother, object settings)
    {
        var scope = apbsScope;
        if (scope?.Bridge == null || apbsAdapter == null || !ReferenceEquals(scope.Settings, settings)) return mother;
        var selected = ChooseEquipment(mother, scope.Bridge.Settings);
        if (scope.Bridge.LocalMods != null) apbsAdapter.Mods.SetValue(settings, scope.Bridge.LocalMods);
        return selected;
    }

    private static Exception? EndApbsEquipment(Exception? __exception, ApbsScope? __state)
    {
        var adapter = apbsAdapter;
        if (__state == null || adapter == null) return __exception;
        var scope = __state.Bridge;
        if (scope != null)
        {
            if (ReferenceEquals(adapter.Pool.GetValue(__state.Settings), scope.Selection.Pool)) adapter.Pool.SetValue(__state.Settings, scope.OriginalPool);
            if (scope.LocalMods != null && ReferenceEquals(adapter.Mods.GetValue(__state.Settings), scope.LocalMods)) adapter.Mods.SetValue(__state.Settings, scope.OriginalMods);
            EndEquipment(__exception, scope);
        }
        if (ReferenceEquals(apbsScope, __state)) apbsScope = __state.Previous;
        return __exception;
    }

    private static void BeginLoot(ref Dictionary<MongoId, double> __1, out LootScope? __state)
    {
        __state = null;
        if (active == null || __1 == null) return;
        var selection = active.Collapse(__1);
        __state = new(selection, lootScope);
        lootScope = __state;
        __1 = selection.Pool;
    }

    private static Exception? EndLoot(Exception? __exception, LootScope? __state)
    {
        if (__state != null && ReferenceEquals(lootScope, __state)) lootScope = __state.Previous;
        return __exception;
    }

    private static TemplateItem ChooseLoot(TemplateItem mother)
    {
        var scope = lootScope;
        var owner = active;
        if (scope == null || owner == null || !scope.Selection.Candidates.TryGetValue(mother.Id, out var ids) || Random.Shared.Next(2) == 0) return mother;
        var eligible = ids.Where(id => !AishiItemBlacklistPatch.Policy.Contains(id.ToString()) && owner.variants.ContainsKey(id)).ToArray();
        return eligible.Length == 0 ? mother : owner.variants[eligible[Random.Shared.Next(eligible.Length)]];
    }

    private static IEnumerable<CodeInstruction> TranspileEquipment(IEnumerable<CodeInstruction> source, MethodBase original)
    {
        var codes = source.Select(code => new CodeInstruction(code)).ToList();
        var local = TemplateLocal(original);
        var positions = Enumerable.Range(1, codes.Count - 1).Where(index => LocalIndex(codes[index], true) == local &&
            codes[index - 1].operand is MethodInfo method && method.Name == "get_Value" && method.ReturnType == typeof(TemplateItem)).ToArray();
        if (positions.Length != 1) throw new InvalidOperationException("Aishi cosmetic equipment generation boundary changed.");
        var chooser = original.GetParameters()[0].ParameterType == typeof(GenerateEquipmentProperties) ? nameof(ChooseEquipment) : nameof(ChooseApbsEquipment);
        codes.InsertRange(positions[0] + 1, [LoadLocal(local), new(OpCodes.Ldarg_1), new(OpCodes.Call, AccessTools.Method(typeof(AishiBotVariants), chooser)), StoreLocal(local)]);
        if (chooser == nameof(ChooseApbsEquipment))
        {
            var getter = codes.FindIndex(code => code.operand is MethodInfo method && method.Name == "get_RootEquipmentPool" && method.DeclaringType == original.GetParameters()[0].ParameterType);
            if (getter < 1 || codes[getter - 1].opcode != OpCodes.Ldarg_1)
                throw new InvalidOperationException("Aishi APBS final equipment pool boundary changed.");
            var at = getter - 1;
            var start = new CodeInstruction(OpCodes.Ldarg_1);
            start.labels.AddRange(codes[at].labels);
            codes[at].labels.Clear();
            start.blocks.AddRange(codes[at].blocks);
            codes[at].blocks.Clear();
            codes.InsertRange(at, [start, new(OpCodes.Call, AccessTools.Method(typeof(AishiBotVariants), nameof(PrepareApbsEquipment)))]);
        }
        return codes;
    }

    private static IEnumerable<CodeInstruction> TranspileLoot(IEnumerable<CodeInstruction> source, MethodBase original)
    {
        var codes = source.Select(code => new CodeInstruction(code)).ToList();
        var limit = codes.FindIndex(code => code.operand is MethodInfo method && method.Name == "ItemHasReachedSpawnLimit" && method.GetParameters().FirstOrDefault()?.ParameterType == typeof(TemplateItem));
        var argumentCount = limit >= 0 ? ((MethodInfo)codes[limit].operand).GetParameters().Length : 0;
        var local = argumentCount > 0 && limit >= argumentCount ? LocalIndex(codes[limit - argumentCount], false) : -1;
        if (local < 0 || original.GetMethodBody()?.LocalVariables[local].LocalType != typeof(TemplateItem))
            throw new InvalidOperationException("Aishi native loot template local changed.");
        var constructor = codes.FindIndex(limit + 1, code => code.operand is ConstructorInfo method && method.DeclaringType == typeof(MongoId));
        if (limit < 0 || constructor < 1 || codes[constructor - 1].opcode != OpCodes.Ldloca_S && codes[constructor - 1].opcode != OpCodes.Ldloca)
            throw new InvalidOperationException("Aishi cosmetic loot generation boundary changed.");
        var at = constructor - 1;
        var start = LoadLocal(local);
        start.labels.AddRange(codes[at].labels);
        codes[at].labels.Clear();
        start.blocks.AddRange(codes[at].blocks);
        codes[at].blocks.Clear();
        codes.InsertRange(at, [start, new(OpCodes.Call, AccessTools.Method(typeof(AishiBotVariants), nameof(ChooseLoot))), StoreLocal(local)]);
        return codes;
    }

    private static int TemplateLocal(MethodBase original)
    {
        var locals = original.GetMethodBody()?.LocalVariables.Where(local => local.LocalType == typeof(TemplateItem)).ToArray();
        if (locals?.Length != 1) throw new InvalidOperationException("Aishi native equipment template local changed.");
        return locals[0].LocalIndex;
    }

    private static int LocalIndex(CodeInstruction code, bool store)
    {
        if (code.opcode == (store ? OpCodes.Stloc_0 : OpCodes.Ldloc_0)) return 0;
        if (code.opcode == (store ? OpCodes.Stloc_1 : OpCodes.Ldloc_1)) return 1;
        if (code.opcode == (store ? OpCodes.Stloc_2 : OpCodes.Ldloc_2)) return 2;
        if (code.opcode == (store ? OpCodes.Stloc_3 : OpCodes.Ldloc_3)) return 3;
        if (code.opcode != (store ? OpCodes.Stloc : OpCodes.Ldloc) && code.opcode != (store ? OpCodes.Stloc_S : OpCodes.Ldloc_S)) return -1;
        return code.operand is LocalBuilder local ? local.LocalIndex : Convert.ToInt32(code.operand);
    }

    private static CodeInstruction LoadLocal(int local) => local switch
    {
        0 => new(OpCodes.Ldloc_0), 1 => new(OpCodes.Ldloc_1), 2 => new(OpCodes.Ldloc_2), 3 => new(OpCodes.Ldloc_3), _ => new(OpCodes.Ldloc_S, (byte)local)
    };

    private static CodeInstruction StoreLocal(int local) => local switch
    {
        0 => new(OpCodes.Stloc_0), 1 => new(OpCodes.Stloc_1), 2 => new(OpCodes.Stloc_2), 3 => new(OpCodes.Stloc_3), _ => new(OpCodes.Stloc_S, (byte)local)
    };
}
