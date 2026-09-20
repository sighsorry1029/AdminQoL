using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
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
            // Preload the selected original references, rather than silently using copies beside the plugin.
            foreach (AssemblyName reference in plugin.GetReferencedAssemblies())
            {
                if (reference.Name == "mscorlib" || reference.Name == "netstandard" ||
                    reference.Name == "System" || reference.Name!.StartsWith("System.", StringComparison.Ordinal))
                {
                    continue;
                }
                string candidate = Path.Combine(managedDirectory, reference.Name + ".dll");
                if (File.Exists(candidate))
                {
                    Assembly.LoadFrom(candidate);
                }
            }
            Type knowledge = plugin.GetType("AdminQoL.KnowledgeCommandService", true)!;
            MethodInfo setKnownNames = knowledge.GetMethod("SetKnownNames", Methods)!;
            KnowledgeRegression.Run((Func<ISet<string>, IEnumerable<string?>, bool, int>)Delegate.CreateDelegate(
                typeof(Func<ISet<string>, IEnumerable<string?>, bool, int>), setKnownNames));
            _assertions += 14;
            ValidateHarmonyTargets(plugin);
            ValidateCarryWeightTranspiler(plugin);

            Type manager = plugin.GetType("AdminQoL.CustomItemSetManager", true)!;
            Type setsType = Assembly.Load("assembly_valheim").GetType("ItemSets", true)!;
            Assert(string.Equals(Path.GetFullPath(setsType.Assembly.Location),
                Path.GetFullPath(Path.Combine(managedDirectory, "assembly_valheim.dll")), StringComparison.OrdinalIgnoreCase),
                "selected original game assembly is used");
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

    private static void ValidateCarryWeightTranspiler(Assembly plugin)
    {
        Type patch = plugin.GetType("AdminQoL.IgnoreCarryWeightAutoPickupPatch", true)!;
        MethodInfo transpiler = patch.GetMethod("Transpiler", Methods)!;
        MethodInfo replacement = patch.GetMethod("GetAutoPickupCarryLimit", Methods)!;
        MethodInfo original = Assembly.Load("assembly_valheim").GetType("Player", true)!
            .GetMethod("GetMaxCarryWeight", Type.EmptyTypes)!;
        Type instructionType = transpiler.GetParameters()[0].ParameterType.GetGenericArguments()[0];
        FieldInfo opcode = instructionType.GetField("opcode")!;
        FieldInfo operand = instructionType.GetField("operand")!;
        FieldInfo labels = instructionType.GetField("labels")!;
        FieldInfo blocks = instructionType.GetField("blocks")!;

        object Instruction(OpCode op, object? value = null) => Activator.CreateInstance(instructionType, op, value)!;
        IList Input(params object[] instructions)
        {
            IList list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(instructionType))!;
            foreach (object instruction in instructions) list.Add(instruction);
            return list;
        }
        object[] Rewrite(IList input) => ((IEnumerable)transpiler.Invoke(null, new object[] { input })!).Cast<object>().ToArray();

        foreach (OpCode call in new[] { OpCodes.Call, OpCodes.Callvirt })
        {
            object before = Instruction(OpCodes.Ldarg_0);
            object target = Instruction(call, original);
            object after = Instruction(OpCodes.Ret);
            IList targetLabels = (IList)labels.GetValue(target)!;
            Label label = new DynamicMethod("CarryLimitLabel", typeof(void), Type.EmptyTypes).GetILGenerator().DefineLabel();
            targetLabels.Add(label);
            IList targetBlocks = (IList)blocks.GetValue(target)!;
            Type block = blocks.FieldType.GetGenericArguments()[0];
            Type kind = block.GetConstructors()[0].GetParameters()[0].ParameterType;
            object marker = Activator.CreateInstance(block, Enum.Parse(kind, "BeginExceptionBlock"), null)!;
            targetBlocks.Add(marker);

            object[] result = Rewrite(Input(before, target, after));
            Assert(result.Length == 3 && ReferenceEquals(result[0], before) && ReferenceEquals(result[2], after),
                "carry patch leaves surrounding instructions untouched: " + call);
            Assert(Equals(opcode.GetValue(result[1]), OpCodes.Call) && Equals(operand.GetValue(result[1]), replacement),
                "carry patch replaces the instance call with its Player-accepting helper: " + call);
            Assert(ReferenceEquals(result[1], target) && targetLabels.Count == 1 && Equals(targetLabels[0], label)
                && targetBlocks.Count == 1 && ReferenceEquals(targetBlocks[0], marker),
                "carry patch preserves branch labels and exception markers: " + call);
        }

        object unrelated = Instruction(OpCodes.Call, typeof(Math).GetMethod("Abs", new[] { typeof(float) })!);
        object[] absent = Rewrite(Input(unrelated));
        Assert(absent.Length == 1 && ReferenceEquals(absent[0], unrelated) &&
            Equals(((MethodInfo)operand.GetValue(unrelated)!).DeclaringType, typeof(Math)),
            "missing carry call leaves the input unchanged");

        object first = Instruction(OpCodes.Call, original);
        object second = Instruction(OpCodes.Callvirt, original);
        object[] ambiguous = Rewrite(Input(first, second));
        Assert(ambiguous.Length == 2 && Equals(operand.GetValue(first), original) && Equals(operand.GetValue(second), original)
            && Equals(opcode.GetValue(first), OpCodes.Call) && Equals(opcode.GetValue(second), OpCodes.Callvirt),
            "ambiguous carry calls are not partially rewritten");
    }

    private static void ValidateHarmonyTargets(Assembly plugin)
    {
        foreach (Type patchType in plugin.GetTypes())
        {
            CustomAttributeData? patch = patchType.CustomAttributes.FirstOrDefault(attribute =>
                attribute.AttributeType.FullName == "HarmonyLib.HarmonyPatch");
            if (patch == null)
            {
                continue;
            }

            MethodBase[] targets;
            MethodInfo? targetFactory = patchType.GetMethod("TargetMethods", Methods);
            if (patchType.FullName == "AdminQoL.PreventAttackDurabilityLossFromUsePatch")
            {
                // AccessTools' Mono-specific initializer cannot run on the PowerShell Core host.
                // The companion IL check verifies these names against the compiled TargetMethods body.
                Type attack = Assembly.Load("assembly_valheim").GetType("Attack", true)!;
                targets = new[] { "ProjectileAttackTriggered", "DoNonAttack", "DoAreaAttack", "DoMeleeAttack" }
                    .Select(name => (MethodBase)attack.GetMethods(Methods).Single(method => method.Name == name)).ToArray();
            }
            else if (targetFactory != null)
            {
                targets = ((IEnumerable<MethodBase>)targetFactory.Invoke(null, null)!).ToArray();
            }
            else
            {
                Type targetType = (Type)patch.ConstructorArguments[0].Value!;
                string targetName = (string)patch.ConstructorArguments[1].Value!;
                Type[]? parameters = patch.ConstructorArguments.Count > 2
                    ? ((IEnumerable<CustomAttributeTypedArgument>)patch.ConstructorArguments[2].Value!).Select(arg => (Type)arg.Value!).ToArray()
                    : null;
                targets = targetType.GetMethods(Methods).Where(method => method.Name == targetName &&
                    (parameters == null || method.GetParameters().Select(parameter => parameter.ParameterType).SequenceEqual(parameters))).ToArray();
                Assert(targets.Length == 1, patchType.Name + " resolves exactly one original target");
            }

            Assert(targets.Length > 0 && targets.All(target => target != null), patchType.Name + " has valid targets");
            foreach (MethodBase target in targets)
            {
                foreach (MethodInfo hook in patchType.GetMethods(Methods).Where(method =>
                    method.Name == "Prefix" || method.Name == "Postfix" || method.Name == "Finalizer"))
                {
                    foreach (ParameterInfo parameter in hook.GetParameters())
                    {
                        string name = parameter.Name!;
                        Type actual = parameter.ParameterType.IsByRef ? parameter.ParameterType.GetElementType()! : parameter.ParameterType;
                        Type? expected;
                        if (name == "__state")
                        {
                            expected = patchType.GetMethod("Prefix", Methods)!.GetParameters()
                                .First(arg => arg.Name == "__state").ParameterType.GetElementType();
                        }
                        else if (name == "__instance") expected = target.DeclaringType;
                        else if (name == "__result") expected = ((MethodInfo)target).ReturnType;
                        else if (name == "__exception") expected = typeof(Exception);
                        else if (name.StartsWith("___", StringComparison.Ordinal))
                        {
                            FieldInfo? field = null;
                            for (Type? owner = target.DeclaringType; owner != null && field == null; owner = owner.BaseType)
                            {
                                field = owner.GetField(name.Substring(3), Methods | BindingFlags.DeclaredOnly);
                            }
                            expected = field?.FieldType;
                        }
                        else expected = target.GetParameters().FirstOrDefault(arg => arg.Name == name)?.ParameterType;

                        Assert(expected != null && actual.IsAssignableFrom(expected),
                            patchType.Name + "." + hook.Name + " parameter " + name + " binds to " + target.Name);
                    }
                }
            }
        }

        Type input = Assembly.Load("assembly_utils").GetType("ZInput", true)!;
        Assert(input.GetProperty("pointerPosition", Methods)?.PropertyType.FullName == "UnityEngine.Vector3", "1.0 pointer API exists");
        Type command = Assembly.Load("assembly_valheim").GetType("Terminal+ConsoleCommand", true)!;
        ConstructorInfo[] constructors = command.GetConstructors();
        Assert(constructors.Length == 2 && constructors.All(ctor => ctor.GetParameters().Length == 13 &&
            ctor.GetParameters()[8].Name == "hideBehindDevCommands" && Equals(ctor.GetParameters()[8].DefaultValue, false)),
            "1.0 command visibility default remains false");

        foreach (string name in new[] { "m_knownRecipes", "m_knownStations", "m_knownMaterial", "m_trophies" })
        {
            Assert(Assembly.Load("assembly_valheim").GetType("Player", true)!.GetField(name, Methods) != null,
                "knowledge reflection field exists: " + name);
        }
    }
}
