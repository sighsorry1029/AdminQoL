using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;

// Runs managed logic from the built plugin, not a copied implementation or a live Unity player.
public static class StructureRegression
{
    private const BindingFlags Methods = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
    private static int _assertions;

    public static int Run(string pluginDll, string managedDirectory, string bepinexCoreDirectory)
    {
        string[] directories = { Path.GetDirectoryName(pluginDll)!, managedDirectory, bepinexCoreDirectory };
        ResolveEventHandler resolve = (_, args) =>
        {
            string name = new AssemblyName(args.Name).Name + ".dll";
            foreach (string directory in directories)
            {
                string candidate = Path.Combine(directory, name);
                if (File.Exists(candidate))
                {
                    return Assembly.LoadFrom(candidate);
                }
            }
            return null;
        };
        AppDomain.CurrentDomain.AssemblyResolve += resolve;
        try
        {
            _assertions = 0;
            Assembly plugin = Assembly.LoadFrom(pluginDll);
            Type knowledge = plugin.GetType("AdminQoL.KnowledgeCommandService", true)!;
            MethodInfo setKnownNames = knowledge.GetMethod("SetKnownNames", Methods)!;
            KnowledgeRegression.Run((Func<ISet<string>, IEnumerable<string?>, bool, int>)Delegate.CreateDelegate(
                typeof(Func<ISet<string>, IEnumerable<string?>, bool, int>), setKnownNames));
            _assertions += 14;

            Type manager = plugin.GetType("AdminQoL.CustomItemSetManager", true)!;
            Type setsType = Assembly.Load("assembly_valheim").GetType("ItemSets", true)!;
            Type setType = setsType.GetNestedType("ItemSet")!;
            MethodInfo collect = manager.GetMethod("TryCollectKnownStations", Methods)!;

            object Set(string name, params string[] parents)
            {
                object set = Activator.CreateInstance(setType)!;
                setType.GetField("m_name")!.SetValue(set, name);
                ((IList)setType.GetField("m_inheritKnownFromItemSet")!.GetValue(set)!).Clear();
                foreach (string parent in parents)
                {
                    ((IList)setType.GetField("m_inheritKnownFromItemSet")!.GetValue(set)!).Add(parent);
                }
                return set;
            }

            object Sets(params object[] definitions)
            {
                // Do not invoke a MonoBehaviour constructor, Awake, or any Unity native method.
                object sets = RuntimeHelpers.GetUninitializedObject(setsType);
                IList list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(setType))!;
                foreach (object definition in definitions)
                {
                    list.Add(definition);
                }
                setsType.GetField("m_sets")!.SetValue(sets, list);
                return sets;
            }

            bool Acyclic(object sets, object root, out IList stations)
            {
                object?[] args = { sets, root, null };
                bool result = (bool)collect.Invoke(null, args)!;
                stations = (IList)args[2]!;
                return result;
            }

            object self = Set("Self", "Self");
            Assert(!Acyclic(Sets(self), self, out _), "self inheritance rejected");
            object a = Set("A", "B");
            object b = Set("B", "A");
            Assert(!Acyclic(Sets(a, b), a, out _), "mutual inheritance rejected");

            object root = Set("Root", "Left", "Right");
            object left = Set("Left", "Shared");
            object right = Set("Right", "Shared");
            object shared = Set("Shared");
            object diamond = Sets(root, left, right, shared);
            Assert(Acyclic(diamond, root, out _), "shared diamond inheritance allowed");
            object missing = Set("Missing", "not installed");
            Assert(Acyclic(Sets(missing), missing, out _), "missing parent ignored");
            object casing = Set("Case", "cAsE");
            Assert(!Acyclic(Sets(casing), casing, out _), "vanilla case lookup retained");
            object spaces = Set("Spaced", " Spaced ");
            Assert(Acyclic(Sets(spaces), spaces, out _), "parent names are not trimmed");
            object duplicateRoot = Set("Root", "Duplicate");
            object duplicateFirst = Set("Duplicate");
            object duplicateSecond = Set("Duplicate", "Root");
            Assert(Acyclic(Sets(duplicateRoot, duplicateFirst, duplicateSecond), duplicateRoot, out _), "first duplicate wins");
            Assert(!Acyclic(Sets(duplicateRoot, duplicateSecond, duplicateFirst), duplicateRoot, out _), "lookup order remains significant");

            object[] chain = new object[2048];
            for (int i = 0; i < chain.Length; i++)
            {
                chain[i] = i + 1 < chain.Length ? Set("Node" + i, "Node" + (i + 1)) : Set("Node" + i);
            }
            Assert(Acyclic(Sets(chain), chain[0], out _), "deep graph uses iterative validation");

            Type stationType = setsType.Assembly.GetType("CraftingStation", true)!;
            object station = RuntimeHelpers.GetUninitializedObject(stationType);
            object unrelatedStation = RuntimeHelpers.GetUninitializedObject(stationType);
            ((IList)setType.GetField("m_knownStations")!.GetValue(shared)!).Add(station);
            Assert(Acyclic(diamond, root, out IList knownStations), "station graph accepted");
            Assert(knownStations.Count == 1 && ReferenceEquals(knownStations[0], station), "reachable station collected once by reference");

            FieldInfo active = manager.GetField("_activeApplication", Methods)!;
            MethodInfo begin = manager.GetMethod("TryBeginItemSetApplication", Methods)!;
            MethodInfo end = manager.GetMethod("EndItemSetApplication", Methods)!;
            object? savedActive = active.GetValue(null);
            try
            {
                active.SetValue(null, null);
                object? Begin(string name)
                {
                    object?[] args = { diamond, name, null };
                    Assert((bool)begin.Invoke(null, args)!, "begin valid or absent set: " + name);
                    return args[2];
                }

                object outer = Begin("Root")!;
                Assert(outer != null && ReferenceEquals(active.GetValue(null), outer), "station-only set owns a scope");
                MethodInfo contains = outer!.GetType().GetMethod("ContainsKnownStation", Methods)!;
                Assert((bool)contains.Invoke(outer, new[] { station })!, "inherited station belongs to scope");
                Assert(!(bool)contains.Invoke(outer, new[] { unrelatedStation })!, "unrelated station excluded");
                Assert(Begin("Absent") == null && ReferenceEquals(active.GetValue(null), outer), "absent nested set does not replace scope");
                object?[] cycleArgs = { Sets(self), "Self", null };
                Assert(!(bool)begin.Invoke(null, cycleArgs)!, "cycle rejected by application entry point");
                Assert(cycleArgs[2] == null && ReferenceEquals(active.GetValue(null), outer), "rejected set cannot replace active scope");
                object inner = Begin("Left")!;
                Assert(!ReferenceEquals(inner, outer) && ReferenceEquals(active.GetValue(null), inner), "nested set owns a separate scope");
                end.Invoke(null, new[] { outer });
                Assert(ReferenceEquals(active.GetValue(null), inner), "unmatched cleanup cannot erase inner scope");

                Exception original = new InvalidOperationException("regression sentinel");
                MethodInfo finalizer = plugin.GetType("AdminQoL.ItemSetsTryGetSetPatch", true)!.GetMethod("Finalizer", Methods)!;
                Assert(ReferenceEquals(finalizer.Invoke(null, new object?[] { original, inner }), original), "finalizer preserves original exception");
                Assert(ReferenceEquals(active.GetValue(null), outer), "exception cleanup restores outer scope");
                end.Invoke(null, new[] { outer });
                Assert(active.GetValue(null) == null, "outer cleanup clears scope");
                end.Invoke(null, new[] { outer });
                Assert(active.GetValue(null) == null, "cleanup is idempotent");
            }
            finally
            {
                active.SetValue(null, savedActive);
            }

            return _assertions;
        }
        finally
        {
            AppDomain.CurrentDomain.AssemblyResolve -= resolve;
        }
    }

    private static void Assert(bool condition, string scenario)
    {
        if (!condition)
        {
            throw new InvalidOperationException("Structure regression: " + scenario);
        }
        _assertions++;
    }
}
