using HarmonyLib;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using WTTServerCommonLib.Helpers;
using WTTServerCommonLib.Models;
using WTTServerCommonLib.Services;

namespace Aishi;

internal static class AishiItemLoadOrder
{
    private const string HarmonyId = "com.samc137.aishi.item-load-order";
    private static readonly object Sync = new();
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private static string? activeDirectory;
    private static Harmony? activeHarmony;
    private static Harmony? assemblyIdentityHarmony;

    internal static IDisposable Install(string directoryPath)
    {
        lock (Sync)
        {
            if (activeHarmony is not null)
                throw new InvalidOperationException("Aishi item loading is already in progress.");

            var loader = typeof(WTTCustomItemServiceExtended).GetMethod(nameof(WTTCustomItemServiceExtended.CreateCustomItems), [typeof(Assembly), typeof(string)])
                ?? throw new MissingMethodException(typeof(WTTCustomItemServiceExtended).FullName, nameof(WTTCustomItemServiceExtended.CreateCustomItems));
            var stateMachine = loader.GetCustomAttribute<AsyncStateMachineAttribute>()?.StateMachineType
                ?? throw new InvalidOperationException("The WTT custom item loader has no async state machine.");
            var method = stateMachine.GetMethod(nameof(IAsyncStateMachine.MoveNext), BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance)
                ?? throw new MissingMethodException(stateMachine.FullName, nameof(IAsyncStateMachine.MoveNext));
            if (assemblyIdentityHarmony is null)
            {
                var identity = new Harmony(HarmonyId + ".assembly-identity");
                identity.Patch(method, transpiler: new HarmonyMethod(typeof(AishiItemLoadOrder), nameof(PreserveAssemblyIdentity)));
                assemblyIdentityHarmony = identity;
            }
            var harmony = new Harmony(HarmonyId);
            activeDirectory = NormalizePath(directoryPath);
            try
            {
                harmony.Patch(method, transpiler: new HarmonyMethod(typeof(AishiItemLoadOrder), nameof(ReplaceLoadCall)));
                activeHarmony = harmony;
                return new Scope(harmony);
            }
            catch
            {
                harmony.UnpatchSelf();
                activeDirectory = null;
                throw;
            }
        }
    }

    private static string NormalizePath(string path) => Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private static IEnumerable<CodeInstruction> PreserveAssemblyIdentity(IEnumerable<CodeInstruction> instructions)
    {
        var code = instructions.ToList();
        var executingAssembly = AccessTools.Method(typeof(Assembly), nameof(Assembly.GetExecutingAssembly));
        var calls = code.Where(instruction => instruction.Calls(executingAssembly)).ToArray();
        if (calls.Length != 1)
            throw new InvalidOperationException("The WTT custom item loader must contain exactly one executing assembly lookup.");
        calls[0].operand = AccessTools.Method(typeof(AishiItemLoadOrder), nameof(WttAssembly));
        return code;
    }

    private static Assembly WttAssembly() => typeof(WTTCustomItemServiceExtended).Assembly;

    private static IEnumerable<CodeInstruction> ReplaceLoadCall(IEnumerable<CodeInstruction> instructions)
    {
        var code = instructions.ToList();
        var calls = code.Where(instruction => instruction.operand is MethodInfo method
            && method.DeclaringType == typeof(ConfigHelper)
            && method.Name == nameof(ConfigHelper.LoadAllJsonFiles)
            && method.IsGenericMethod
            && method.GetGenericArguments().SequenceEqual([typeof(Dictionary<string, CustomItemConfig>)])).ToArray();
        if (calls.Length != 1)
            throw new InvalidOperationException("The WTT custom item loader must contain exactly one item configuration load call.");
        calls[0].opcode = OpCodes.Call;
        calls[0].operand = AccessTools.Method(typeof(AishiItemLoadOrder), nameof(Load));
        return code;
    }

    private static Task<List<Dictionary<string, CustomItemConfig>>> Load(ConfigHelper helper, string directoryPath)
    {
        var original = helper.LoadAllJsonFiles<Dictionary<string, CustomItemConfig>>(directoryPath);
        var expected = Volatile.Read(ref activeDirectory);
        return expected is not null && string.Equals(NormalizePath(directoryPath), expected, PathComparison)
            ? OrderAfterLoad(original)
            : original;
    }

    private static Task<List<Dictionary<string, CustomItemConfig>>> OrderAfterLoad(Task<List<Dictionary<string, CustomItemConfig>>> task) => Transform(task, Order);

    private static async Task<T> Transform<T>(Task<T> task, Func<T, T> transform) => transform(await task.ConfigureAwait(false));

    internal static List<Dictionary<string, CustomItemConfig>> Order(List<Dictionary<string, CustomItemConfig>> definitions)
    {
        var entries = definitions.SelectMany(group => group).ToArray();
        if (entries.Length < 2)
            return definitions;

        var first = new Dictionary<string, int>(StringComparer.Ordinal);
        var previous = new Dictionary<string, int>(StringComparer.Ordinal);
        var dependents = new HashSet<int>[entries.Length];
        var indegree = new int[entries.Length];
        var duplicates = false;
        for (var index = 0; index < entries.Length; index++)
        {
            dependents[index] = new HashSet<int>();
            if (!first.TryAdd(entries[index].Key, index))
                duplicates = true;
        }

        void DependsOn(int child, int parent)
        {
            if (child != parent && dependents[parent].Add(child))
                indegree[child]++;
        }

        for (var index = 0; index < entries.Length; index++)
        {
            var entry = entries[index];
            if (previous.TryGetValue(entry.Key, out var preceding))
                DependsOn(index, preceding);
            previous[entry.Key] = index;
            var parent = entry.Value?.ItemTplToClone;
            if (parent is not null && first.TryGetValue(parent, out var parentIndex))
                DependsOn(index, parentIndex);
        }

        var ready = new PriorityQueue<int, int>();
        for (var index = 0; index < entries.Length; index++)
            if (indegree[index] == 0)
                ready.Enqueue(index, index);

        var ordered = new List<int>(entries.Length);
        while (ready.TryDequeue(out var index, out _))
        {
            ordered.Add(index);
            foreach (var child in dependents[index])
                if (--indegree[child] == 0)
                    ready.Enqueue(child, child);
        }

        if (ordered.Count != entries.Length)
            throw new InvalidDataException("Aishi item clone dependency cycle: " + string.Join(", ", Enumerable.Range(0, entries.Length).Where(index => indegree[index] > 0).Select(index => entries[index].Key)));
        if (ordered.Select((index, position) => index == position).All(value => value))
            return definitions;

        if (duplicates)
            return ordered.Select(index => new Dictionary<string, CustomItemConfig>(StringComparer.Ordinal) { [entries[index].Key] = entries[index].Value }).ToList();

        var result = new List<Dictionary<string, CustomItemConfig>>(definitions.Count);
        var position = 0;
        foreach (var group in definitions)
        {
            var sorted = new Dictionary<string, CustomItemConfig>(group.Count, group.Comparer);
            for (var index = 0; index < group.Count; index++)
            {
                var entry = entries[ordered[position++]];
                sorted.Add(entry.Key, entry.Value);
            }
            result.Add(sorted);
        }
        return result;
    }

    private sealed class Scope(Harmony harmony) : IDisposable
    {
        private Harmony? ownedHarmony = harmony;

        public void Dispose()
        {
            lock (Sync)
            {
                var owned = Interlocked.Exchange(ref ownedHarmony, null);
                if (owned is null)
                    return;
                try
                {
                    owned.UnpatchSelf();
                }
                finally
                {
                    if (ReferenceEquals(activeHarmony, owned))
                    {
                        activeHarmony = null;
                        activeDirectory = null;
                    }
                }
            }
        }
    }
}
