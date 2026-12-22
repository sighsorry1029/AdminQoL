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
            ValidateServerAdminProbe(plugin);
            ValidateCarryWeightTranspiler(plugin);
            ValidateCreatorLookupProtocol(plugin);
            _assertions += ItemDuplicationRegression.Run(plugin);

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

    private static void ValidateCreatorLookupProtocol(Assembly plugin)
    {
        Type lookup = plugin.GetType("AdminQoL.LightweightXRay.ZoneSaviorCreatorLookup", true)!;
        Type pendingType = lookup.GetNestedType("PendingRequest", BindingFlags.NonPublic)!;
        object pending = Activator.CreateInstance(pendingType, Methods, null, new object[] { 101L, 202L, 303L, 4f }, null)!;
        MethodInfo read = lookup.GetMethod("TryReadResponse", Methods)!;
        Type packageType = read.GetParameters()[0].ParameterType;
        Assert((int)lookup.GetField("ProtocolVersion", Methods)!.GetRawConstantValue()! == 2,
            "creator protocol requires directly observed character names");

        byte[] Packet(int version = 2, long request = 101, long world = 202, int status = 0,
            long player = 303, bool found = true, string name = "바이킹철수", bool trailing = false)
        {
            using MemoryStream stream = new();
            using BinaryWriter writer = new(stream);
            writer.Write(version);
            writer.Write(request);
            writer.Write(world);
            writer.Write(status);
            writer.Write(player);
            writer.Write(found);
            writer.Write(name);
            if (trailing) writer.Write((byte)1);
            return stream.ToArray();
        }

        bool Read(byte[] data, out int status, out string name)
        {
            object package = Activator.CreateInstance(packageType, new object[] { data })!;
            object?[] args = { package, pending, null, null };
            bool accepted = (bool)read.Invoke(null, args)!;
            status = Convert.ToInt32(args[2]);
            name = (string)args[3]!;
            return accepted;
        }

        Assert(Read(Packet(), out int status, out string name) && status == 0 && name == "바이킹철수",
            "correlated protocol 2 response returns the character name without an id suffix");
        Assert(Read(Packet(name: " 바이킹철수 "), out _, out name) && name == "바이킹철수", "character name whitespace normalized");
        Assert(Read(Packet(found: false, name: ""), out _, out name) && name == "", "missing character mapping stays unknown");
        Assert(!Read(Packet(version: 1), out _, out _), "legacy account-alias responses are rejected");
        Assert(!Read(Packet(version: 3), out _, out _), "unknown future response protocol is rejected");
        Assert(!Read(Packet(request: 102), out _, out _), "another request response is rejected");
        Assert(!Read(Packet(world: 203), out _, out _), "another world response is rejected");
        Assert(!Read(Packet(player: 304), out _, out _), "another character response is rejected");
        Assert(!Read(Packet(status: -1), out _, out _), "negative status is rejected");
        Assert(!Read(Packet(status: 7), out _, out _), "unknown status is rejected");
        Assert(!Read(Packet(trailing: true), out _, out _), "trailing response data is rejected");
        Assert(!Read(new byte[33], out _, out _), "undersized response is rejected");
        Assert(!Read(new byte[513], out _, out _), "oversized response is rejected");
        byte[] truncated = Packet();
        Array.Resize(ref truncated, truncated.Length - 1);
        Assert(!Read(truncated, out _, out _), "truncated string fails without escaping the parser");
        foreach (string invalid in new[] { "", "   ", "바이킹\n철수", "바이킹\0철수", new string('x', 129) })
        {
            Assert(!Read(Packet(name: invalid), out _, out _), "invalid character name is rejected");
        }
        Assert(Read(Packet(name: new string('x', 128)), out _, out _), "maximum valid name length accepted");
        Assert(!Read(Packet(found: false), out _, out _), "not-found response cannot carry a name");
        for (int failure = 1; failure <= 6; failure++)
        {
            Assert(Read(Packet(status: failure, found: false, name: ""), out status, out _) && status == failure,
                "correlated failure status accepted without identity data: " + failure);
            Assert(!Read(Packet(status: failure), out _, out _), "failure response cannot carry a found identity");
            Assert(!Read(Packet(status: failure, found: false), out _, out _), "failure response cannot carry hidden name data");
        }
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

    private static void ValidateServerAdminProbe(Assembly plugin)
    {
        Type type = plugin.GetType("AdminQoL.ServerAdminProbeState", true)!;
        object state = Activator.CreateInstance(type, true)!;
        object network = new object();
        object player = new object();
        object rpc = new object();
        object? Call(string name, params object?[] args) => type.GetMethod(name, Methods)!.Invoke(state, args);
        bool Access(float now) => (bool)Call("HasAccess", now)!;
        bool Pending() => (bool)type.GetProperty("IsPending", Methods)!.GetValue(state)!;
        bool Session() => (bool)type.GetProperty("HasSession", Methods)!.GetValue(state)!;
        string? Start(float now) => (string?)Call("StartCheck", now, false, null);
        bool Reply(object source, string text, float now) => (bool)Call("HandleReply", source, text, now)!;
        void Fresh()
        {
            Call("Reset");
            Call("UpdateSession", network, player, 101L, 202L, rpc, 303L, false, 0f);
        }
        string Grant(float sent = 0f, float received = 0.1f)
        {
            string token = Start(sent)!;
            Assert(token != null, "admin request starts when due");
            Assert(Reply(rpc, "Unbanning user " + token, received), "correlated admin success is consumed");
            Assert(Access(received), "correlated success grants access");
            return token!;
        }

        Assert(!Session() && !Access(0f) && Start(0f) == null, "unknown/disconnected admin state fails closed");
        Fresh();
        Assert(Session() && !Access(0f), "connected client needs a verified grant");
        string first = Start(0f)!;
        const string prefix = "adminqol_admintest_";
        Assert(first.StartsWith(prefix, StringComparison.Ordinal) &&
            Guid.TryParseExact(first.Substring(prefix.Length), "N", out _), "probe uses a fresh GUID non-account sentinel");
        Assert(Start(0.5f) == null && Pending(), "only one admin probe is outstanding");
        Assert(!Reply(new object(), "Unbanning user " + first, 1f) && Pending() && !Access(1f),
            "success from a non-server RPC cannot grant or consume the request");
        Assert(!Reply(rpc, "Unbanning user unrelated", 1f) && Pending(), "a different nonce is not a successful probe");
        Assert(!Reply(rpc, "Unbanning user " + first + " suffix", 1f) && Pending(), "probe success must match the complete reply");
        Assert(!Reply(new object(), "You are not admin", 1f) && Pending(), "denial from a non-server RPC is ignored");
        Assert(Reply(rpc, "Unbanning user " + first, 1f) && !Pending() && Access(1f), "only the current server and nonce grant access");
        Assert(!Reply(rpc, "Unbanning user " + first, 2f), "replayed success without a pending request is ignored");
        Assert(!(bool)Call("CanStartRequest", 5.99f)!, "verified access refresh is throttled for five seconds");
        string second = Start(6f)!;
        Assert(second != null && second != first && Access(6f), "refresh gets a new nonce and preserves the bounded existing grant");
        Assert(!Reply(rpc, "Unbanning user " + first, 6.1f) && Pending(), "old success cannot satisfy a refresh");
        Call("UpdateSession", network, player, 101L, 202L, rpc, 303L, false, 6.1f);
        Assert(Pending() && Access(6.1f), "unchanged session refresh preserves the current pending request and grant");
        Assert(Reply(rpc, "Unbanning user " + second, 6.2f) && Access(12f), "valid refresh extends the grant");

        Fresh();
        string expires = Grant(0f, 1f);
        Assert(!Reply(rpc, "Unbanning user " + expires, 2f), "success replay is not consumed");
        Assert(Access(10.99f) && !Access(11f), "grant expires at ten seconds even without Update or a refresh");

        Fresh();
        string late = Start(0f)!;
        Assert(!Reply(rpc, "Unbanning user " + late, 3f) && !Access(3f) && !Pending(), "reply at the deadline is late and cannot grant access");
        Assert(!Reply(rpc, "You are not admin", 3f), "late generic denial remains visible after the request window");
        Assert(Start(7.99f) == null && Start(8f) != null, "timeout revokes and applies a bounded retry delay");

        Fresh();
        Start(0f);
        Assert(!Reply(rpc, "You are not admin", 3f) && !Pending() && !Access(3f),
            "generic denial received at the deadline is not consumed and cannot keep a request alive");

        Fresh();
        Grant();
        string refresh = Start(5.1f)!;
        Assert(refresh != null && Access(8f), "grant remains usable while a timely refresh is pending");
        Assert(!Access(8.2f) && !Pending(), "refresh timeout immediately revokes an otherwise unexpired grant");
        Assert(!Reply(rpc, "Unbanning user " + refresh, 8.3f) && !Access(8.3f), "late refresh cannot restore revoked access");

        Fresh();
        Grant();
        Assert(!Reply(rpc, "You are not admin", 1f) && Access(1f), "unrelated denial outside a probe is not consumed");
        string denied = Start(5.1f)!;
        Assert(Access(5.2f), "same-frame grant is initially valid");
        Assert(!Reply(rpc, "You are not admin", 5.2f), "uncorrelated denial remains visible to concurrent commands");
        Assert(!Access(5.2f) && !Pending(), "denial invalidates access immediately, including the same frame/time");
        Assert(!Reply(rpc, "Unbanning user " + denied, 5.3f), "success arriving after a denial cannot grant access");

        Fresh();
        Grant();
        Start(5.1f);
        Call("RejectRequest", 5.2f);
        Assert(!Access(5.2f) && !Pending(), "send failure revokes both cached grant and pending request");

        for (int dimension = 0; dimension < 6; dimension++)
        {
            Fresh();
            Grant();
            string oldRequest = Start(5.1f)!;
            object?[] changed = { network, player, 101L, 202L, rpc, 303L, false, 5.2f };
            changed[dimension] = dimension == 0 || dimension == 1 || dimension == 4 ? new object() : (object)999L;
            Call("UpdateSession", changed);
            Assert(Session() && !Access(5.2f) && !Pending(), "session identity change revokes grant/pending: " + dimension);
            Assert(!Reply(rpc, "Unbanning user " + oldRequest, 5.2f), "previous session response is ignored: " + dimension);
            Assert(Start(5.2f) != null, "new session can immediately verify independently: " + dimension);
        }

        object?[][] invalidSessions =
        {
            new object?[] { null, player, 101L, 202L, rpc, 303L, false, 1f },
            new object?[] { network, null, 101L, 202L, rpc, 303L, false, 1f },
            new object?[] { network, player, 0L, 202L, rpc, 303L, false, 1f },
            new object?[] { network, player, 101L, 0L, rpc, 303L, false, 1f },
            new object?[] { network, player, 101L, 202L, null, 303L, false, 1f },
            new object?[] { network, player, 101L, 202L, rpc, 0L, false, 1f }
        };
        foreach (object?[] invalid in invalidSessions)
        {
            Fresh();
            Grant();
            Call("UpdateSession", invalid);
            Assert(!Session() && !Access(1f) && !Pending() && Start(1f) == null, "incomplete session revokes and fails closed");
        }

        Fresh();
        string disconnected = Grant();
        Call("Reset");
        Assert(!Session() && !Access(1f) && !Pending(), "disconnect/shutdown reset clears all authorization");
        Call("UpdateSession", network, player, 101L, 202L, rpc, 303L, false, 1f);
        string reconnected = Start(1f)!;
        Assert(reconnected != disconnected && !Reply(rpc, "Unbanning user " + disconnected, 1.1f) && !Access(1.1f),
            "reconnecting with reused object identities still requires a fresh nonce and grant");

        Call("UpdateSession", network, player, 101L, 202L, null, 0L, true, 2f);
        Assert(Access(2f) && !Pending() && Start(2f) == null, "live local host is allowed without sending an admin RPC");
        Call("UpdateSession", network, player, 101L, 202L, rpc, 303L, false, 2f);
        Assert(!Access(2f) && Start(2f) != null, "host authorization never leaks into a remote-client session");
        Call("Reset");
        Assert(!Access(2f), "host/client lifecycle reset is immediately fail closed");

        int approved = 0, deniedActions = 0;
        Action<bool> complete = ok => { if (ok) approved++; else deniedActions++; };
        Fresh();
        Grant();
        string request = (string)Call("StartCheck", 1f, true, complete)!;
        Assert(request != null && Call("StartCheck", 1.1f, true, complete) == null,
            "a user action requires fresh confirmation and cannot queue a second action");
        Call("HandleDirectReply", new object(), request, true, 1.2f);
        Call("HandleDirectReply", rpc, request + "_stale", true, 1.2f);
        Assert(!Reply(rpc, "Unbanning user " + request, 1.2f), "vanilla reply cannot complete the direct channel");
        Call("DispatchAction", 1.3f);
        Assert(Pending() && approved == 0 && deniedActions == 0, "earlier cached grant cannot approve an action");
        Call("HandleDirectReply", rpc, request, false, 1.4f);
        Call("DispatchAction", 1.4f);
        Call("HandleDirectReply", rpc, request, true, 1.5f);
        Call("DispatchAction", 1.5f);
        Assert(!Access(1.5f) && approved == 0 && deniedActions == 1, "explicit denial revokes grant and cannot be replayed");
        Fresh();
        string passive = Start(0f)!;
        request = (string)Call("StartCheck", 0.1f, false, complete)!;
        Assert(!Reply(rpc, "Unbanning user " + passive, 0.2f) && Pending(),
            "in-flight passive check cannot authorize a later command");
        Call("HandleDirectReply", rpc, request, true, 0.3f);
        Assert(Pending() && Reply(rpc, "Unbanning user " + request, 0.4f), "vanilla-only request matches only its own response");
        Call("DispatchAction", 0.5f);
        Call("DispatchAction", 0.6f);
        Assert(approved == 1 && deniedActions == 1, "completed vanilla action dispatched once");
        request = (string)Call("StartCheck", 1f, true, complete)!;
        Call("HandleDirectReply", rpc, request, true, 1.1f);
        Call("DispatchAction", 1.2f);
        Assert(approved == 2 && deniedActions == 1, "matching direct grant dispatches once");
        Call("StartCheck", 2f, true, complete);
        Call("DispatchAction", 5f);
        Assert(approved == 2 && deniedActions == 2 && !Access(5f), "timeout denies pending action and revokes grant");
        request = (string)Call("StartCheck", 6f, true, complete)!;
        Call("HandleDirectReply", rpc, request, true, 6.1f);
        Call("UpdateSession", network, new object(), 999L, 202L, rpc, 303L, false, 6.2f);
        Call("DispatchAction", 6.3f);
        Assert(approved == 2 && deniedActions == 2 && !Access(6.3f), "character switch drops approved but undispatched action");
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
