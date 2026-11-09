using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;

// Executes production managed policies against original ItemData/Inventory types.
// Insertion outcomes below are simulated inventory states, not live Unity AddItem calls.
internal static class ItemDuplicationRegression
{
    private const BindingFlags Members = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
    private static int _assertions;

    internal static int Run(Assembly plugin)
    {
        _assertions = 0;
        Type duplicator = plugin.GetType("AdminQoL.InventoryItemDuplicator", true)!;
        MethodInfo select = duplicator.GetMethod("SelectSource", Members)!;
        MethodInfo prepare = duplicator.GetMethod("PrepareClone", Members)!;
        MethodInfo empty = duplicator.GetMethod("IsEmptyValidSlot", Members)!;
        MethodInfo classify = duplicator.GetMethod("ClassifyInsertion", Members)!;
        MethodInfo sameData = duplicator.GetMethod("HasSameItemData", Members)!;
        Assembly game = Assembly.Load("assembly_valheim");
        Type itemType = game.GetType("ItemDrop+ItemData", true)!;
        Type sharedType = itemType.GetField("m_shared")!.FieldType;
        Type inventoryType = game.GetType("Inventory", true)!;
        Type positionType = itemType.GetField("m_gridPos")!.FieldType;
        MethodInfo clone = itemType.GetMethod("Clone")!;
        MethodInfo slotBinding = (MethodInfo)duplicator.GetField("FindEmptySlot", Members)!.GetValue(null)!;
        MethodInfo insertionBinding = (MethodInfo)duplicator.GetField("AddToSlot", Members)!.GetValue(null)!;
        Assert(slotBinding.DeclaringType == inventoryType && slotBinding.Name == "FindEmptySlot" && !slotBinding.IsPublic &&
            slotBinding.ReturnType == positionType && slotBinding.GetParameters().Select(arg => arg.ParameterType).SequenceEqual(new[] { typeof(bool) }),
            "cached slot lookup binds the original private policy with the exact signature");
        Assert(insertionBinding.DeclaringType == inventoryType && insertionBinding.Name == "AddItem" && !insertionBinding.IsPublic &&
            insertionBinding.ReturnType == typeof(bool) && insertionBinding.GetParameters().Select(arg => arg.ParameterType)
                .SequenceEqual(new[] { itemType, typeof(int), typeof(int), typeof(int), typeof(bool) }),
            "cached insertion binds the fixed-slot overload rather than a public auto-merge overload");
        Assert(insertionBinding.GetParameters()[4].Name == "skipValidPositionCheck" && Equals(insertionBinding.GetParameters()[4].DefaultValue, false),
            "original destination bounds checks remain enabled by default");

        object Position(int x, int y) => Activator.CreateInstance(positionType, x, y)!;
        void Set(object item, string field, object? value) => itemType.GetField(field)!.SetValue(item, value);
        object? Get(object item, string field) => itemType.GetField(field)!.GetValue(item);
        Dictionary<string, string> Data(object item) => (Dictionary<string, string>)Get(item, "m_customData")!;
        int Stack(object item) => (int)Get(item, "m_stack")!;
        IList Items(object inventory) => (IList)inventoryType.GetMethod("GetAllItems", Type.EmptyTypes)!.Invoke(inventory, null)!;
        object Inventory(int width = 3, int height = 2) => Activator.CreateInstance(inventoryType, "duplication fixture", null, width, height)!;
        object Item(int stack = 7, int x = 0, int y = 0)
        {
            // Avoid Game.m_worldLevel and MonoBehaviour constructors/native methods.
            object item = RuntimeHelpers.GetUninitializedObject(itemType);
            object shared = RuntimeHelpers.GetUninitializedObject(sharedType);
            sharedType.GetField("m_name")!.SetValue(shared, "$item_fixture");
            sharedType.GetField("m_maxStackSize")!.SetValue(shared, 20);
            Set(item, "m_shared", shared);
            Set(item, "m_stack", stack);
            Set(item, "m_quality", 4);
            Set(item, "m_variant", 2);
            Set(item, "m_worldLevel", 3);
            Set(item, "m_durability", 73.5f);
            Set(item, "m_crafterID", 6789L);
            Set(item, "m_crafterName", "바이킹철수");
            Set(item, "m_pickedUp", true);
            Set(item, "m_gridPos", Position(x, y));
            Set(item, "m_equipped", true);
            Set(item, "m_cheated", false);
            Set(item, "m_lastAttackTime", 123f);
            Set(item, "m_customData", new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["mod.example"] = "{\"name\":\"바이킹철수\",\"roll\":42}",
                ["gem"] = "red\nblue",
                ["empty"] = "",
                ["Case"] = "upper",
                ["case"] = "lower"
            });
            return item;
        }

        object Prepare(object item, int amount) => prepare.Invoke(null, new[] { item, (object)amount })!;
        object? Select(object inventory, object? dragged, object? dragInventory, int dragAmount, object? hovered, out int amount)
        {
            object?[] args = { inventory, dragged, dragInventory, dragAmount, hovered, null };
            object? result = select.Invoke(null, args);
            amount = (int)args[5]!;
            return result;
        }
        bool IsEmpty(object inventory, int x, int y) => (bool)empty.Invoke(null, new[] { inventory, Position(x, y) })!;
        Array Snapshot(object inventory)
        {
            IList items = Items(inventory);
            Array snapshot = Array.CreateInstance(itemType, items.Count);
            items.CopyTo(snapshot, 0);
            return snapshot;
        }
        string Outcome(object inventory, Array before, int[] stacks, object template, int amount) =>
            classify.Invoke(null, new object[] { inventory, before, stacks, template, amount })!.ToString()!;

        object source = Item();
        object sourceShared = Get(source, "m_shared")!;
        object originalPosition = Get(source, "m_gridPos")!;
        Dictionary<string, string> originalData = Data(source);
        object projectile = RuntimeHelpers.GetUninitializedObject(itemType.GetField("m_lastProjectile")!.FieldType);
        Set(source, "m_lastProjectile", projectile);
        object copy = Prepare(source, 7);
        Assert(!ReferenceEquals(source, copy), "prepared item is an independent instance");
        Assert(!ReferenceEquals(originalData, Data(copy)), "prepared custom data dictionary is independent");
        Assert(originalData.Count == Data(copy).Count && originalData.All(pair => Data(copy).TryGetValue(pair.Key, out string? value) && value == pair.Value),
            "all custom data keys and exact string values survive preparation");
        foreach (string field in new[] { "m_quality", "m_variant", "m_worldLevel", "m_durability", "m_crafterID", "m_crafterName", "m_pickedUp", "m_dropPrefab" })
        {
            Assert(Equals(Get(source, field), Get(copy, field)), "persistent item value preserved: " + field);
        }
        Assert(ReferenceEquals(sourceShared, Get(copy, "m_shared")), "shared definition is reused without editing it");
        Assert((int)sharedType.GetField("m_maxStackSize")!.GetValue(sourceShared)! == 20, "shared stack limit never temporarily changes");
        Assert(!(bool)Get(copy, "m_equipped")!, "copy is not equipped");
        Assert((bool)Get(copy, "m_cheated")!, "admin-generated item carries the vanilla cheated flag");
        Assert((float)Get(copy, "m_lastAttackTime")! == 0f && Get(copy, "m_lastProjectile") == null, "attack/projectile state is cleared");
        Assert(Equals(Get(copy, "m_gridPos"), Position(-1, -1)), "copy has no occupied source slot");
        Assert(Stack(copy) == 7 && Stack(source) == 7, "full-stack preparation does not consume source items");
        Assert((bool)Get(source, "m_equipped")! && !(bool)Get(source, "m_cheated")! && (float)Get(source, "m_lastAttackTime")! == 123f &&
            ReferenceEquals(Get(source, "m_lastProjectile"), projectile) && Equals(Get(source, "m_gridPos"), originalPosition), "source runtime state is unchanged");
        Data(copy)["mod.example"] = "changed only in copy";
        Assert(originalData["mod.example"].Contains("42"), "editing copy custom data does not edit source");
        originalData["gem"] = "changed only in source";
        Assert(Data(copy)["gem"] == "red\nblue", "editing source custom data does not edit copy");
        object partial = Prepare(source, 3);
        Assert(Stack(partial) == 3 && Stack(source) == 7, "drag amount is independent of the original stack");
        Assert(!ReferenceEquals(Data(partial), Data(copy)) && !ReferenceEquals(Data(partial), originalData), "each duplication owns a fresh dictionary");
        bool Same(object first, object second) => (bool)sameData.Invoke(null, new[] { first, second })!;
        object identical = clone.Invoke(source, null)!;
        Assert(Same(source, identical), "comparison accepts an original Clone before runtime-state normalization");
        foreach (KeyValuePair<string, object?> mutation in new Dictionary<string, object?>
        {
            ["m_quality"] = 99,
            ["m_variant"] = 99,
            ["m_worldLevel"] = 99,
            ["m_durability"] = 1f,
            ["m_crafterID"] = 123L,
            ["m_crafterName"] = "another character",
            ["m_pickedUp"] = false,
            ["m_equipped"] = false,
            ["m_cheated"] = true,
            ["m_lastAttackTime"] = 0f,
            ["m_lastProjectile"] = null,
            ["m_shared"] = RuntimeHelpers.GetUninitializedObject(sharedType)
        })
        {
            object altered = clone.Invoke(source, null)!;
            Set(altered, mutation.Key, mutation.Value);
            Assert(!Same(source, altered), "Clone-hook mutation is not silently accepted: " + mutation.Key);
        }
        foreach (int invalid in new[] { 0, -1, 8, int.MaxValue })
        {
            AssertThrows(() => Prepare(source, invalid), "invalid copy amount rejected: " + invalid);
            Assert(Stack(source) == 7 && ReferenceEquals(Data(source), originalData), "invalid amount leaves source intact");
        }
        object oversized = Item(21);
        AssertThrows(() => Prepare(oversized, 21), "copy amount cannot exceed the item's stack limit");
        object missingShared = Item();
        Set(missingShared, "m_shared", null);
        AssertThrows(() => Prepare(missingShared, 1), "missing item definition fails validation");
        object missingData = Item();
        Set(missingData, "m_customData", null);
        AssertThrows(() => Prepare(missingData, 1), "missing custom data fails before Clone instead of mutating inventory");

        object inventory = Inventory();
        object otherInventory = Inventory();
        Items(inventory).Add(source);
        object hovered = Item(4, 1, 0);
        Items(inventory).Add(hovered);
        object foreign = Item();
        Items(otherInventory).Add(foreign);
        Assert(ReferenceEquals(Select(inventory, null, null, 0, hovered, out int amount), hovered) && amount == 4, "hover selects the complete local stack");
        Assert(ReferenceEquals(Select(inventory, source, inventory, 3, hovered, out amount), source) && amount == 3, "drag source takes priority over hovered item");
        Assert(Select(inventory, foreign, otherInventory, 1, hovered, out _) == null, "container drag cannot fall back to local hover");
        Assert(Select(inventory, source, otherInventory, 1, hovered, out _) == null, "drag inventory identity must be local");
        Assert(Select(inventory, foreign, inventory, 1, hovered, out _) == null, "stale drag item must still belong to local inventory");
        Assert(Select(inventory, null, null, 0, foreign, out _) == null, "foreign hovered item is rejected");
        Assert(Select(inventory, null, null, 0, null, out _) == null, "empty hovered slot does not copy a previous item");
        foreach (int invalid in new[] { 0, -1, 8, int.MaxValue })
        {
            Assert(Select(inventory, source, inventory, invalid, hovered, out _) == null, "invalid drag amount cannot fall back to hover");
        }
        Assert(Items(inventory).Count == 2 && Items(otherInventory).Count == 1 && Stack(source) == 7, "source selection has no inventory side effects");

        Assert(!IsEmpty(inventory, 0, 0) && !IsEmpty(inventory, 1, 0), "occupied slots are rejected even when stacking might fit");
        Assert(IsEmpty(inventory, 2, 0) && IsEmpty(inventory, 0, 1), "valid empty slots are accepted");
        foreach (int[] position in new[] { new[] { -1, 0 }, new[] { 0, -1 }, new[] { 3, 0 }, new[] { 0, 2 }, new[] { int.MaxValue, int.MaxValue } })
        {
            Assert(!IsEmpty(inventory, position[0], position[1]), "out-of-bounds destination is rejected");
        }
        object full = Inventory(1, 1);
        Items(full).Add(Item(1));
        Assert(!IsEmpty(full, 0, 0), "full inventory has no legal insertion even with partial stack capacity");

        // Build explicit post-insertion states, exercising classification from the built DLL.
        object destination = Inventory();
        object original = Item();
        Items(destination).Add(original);
        Array before = Snapshot(destination);
        int[] beforeStacks = { 7 };
        object template = Prepare(original, 3);
        Assert(Outcome(destination, before, beforeStacks, template, 3) == "Rejected", "no inventory change is a rejection, not success");
        Assert(Outcome(destination, before, Array.Empty<int>(), template, 3) == "Uncertain", "mismatched snapshot arrays cannot claim success");
        object inserted = clone.Invoke(template, null)!;
        Set(inserted, "m_gridPos", Position(1, 0));
        Set(template, "m_stack", 0); // Vanilla's fixed-slot insertion consumes only the temporary template.
        Items(destination).Add(inserted);
        Assert(Outcome(destination, before, beforeStacks, template, 3) == "Created", "one separate metadata-identical stack is a confirmed success");
        Assert(Stack(original) == 7 && Stack(inserted) == 3, "verified duplication adds only the requested amount");

        void Restore()
        {
            Items(destination).Clear();
            Items(destination).Add(original);
            Items(destination).Add(inserted);
            Set(original, "m_stack", 7);
            Set(inserted, "m_stack", 3);
            Set(inserted, "m_customData", new Dictionary<string, string>(Data(template)));
            Set(inserted, "m_quality", Get(template, "m_quality"));
            Set(inserted, "m_gridPos", Position(1, 0));
        }
        Set(original, "m_stack", 10);
        Assert(Outcome(destination, before, beforeStacks, template, 3) == "Uncertain", "merging into an original stack is never reported as safe success");
        Restore();
        Set(original, "m_stack", 4);
        Assert(Outcome(destination, before, beforeStacks, template, 3) == "Uncertain", "source consumption is detected");
        Restore();
        Items(destination).Remove(original);
        Assert(Outcome(destination, before, beforeStacks, template, 3) == "Uncertain", "source removal is detected");
        Restore();
        Items(destination).Add(clone.Invoke(inserted, null)!);
        Assert(Outcome(destination, before, beforeStacks, template, 3) == "Uncertain", "more than one new item is detected");
        Restore();
        Set(inserted, "m_stack", 2);
        Assert(Outcome(destination, before, beforeStacks, template, 3) == "Uncertain", "partial insert is not reported as a complete copy");
        Restore();
        Data(inserted).Remove("mod.example");
        Assert(Outcome(destination, before, beforeStacks, template, 3) == "Uncertain", "lost custom data is detected");
        Restore();
        Data(inserted)["mod.example"] = "rewritten by another component";
        Assert(Outcome(destination, before, beforeStacks, template, 3) == "Uncertain", "changed custom data is detected");
        Restore();
        Set(inserted, "m_quality", 99);
        Assert(Outcome(destination, before, beforeStacks, template, 3) == "Uncertain", "changed persistent item values are detected");
        Restore();
        Set(inserted, "m_customData", Data(original));
        Assert(Outcome(destination, before, beforeStacks, template, 3) == "Uncertain", "a clone may not share the original custom data dictionary");
        Restore();
        Set(inserted, "m_customData", Data(template));
        Assert(Outcome(destination, before, beforeStacks, template, 3) == "Uncertain", "the inserted item must not alias its disposable template dictionary");
        Restore();
        Items(destination).Remove(inserted);
        Items(destination).Add(template);
        Set(template, "m_stack", 3);
        Assert(Outcome(destination, before, beforeStacks, template, 3) == "Uncertain", "unexpected direct insertion of the template is detected");
        Set(template, "m_stack", 0);
        Restore();
        Items(destination).Remove(inserted);
        Items(destination).Add(original);
        Assert(Outcome(destination, before, beforeStacks, template, 3) == "Uncertain", "duplicating an existing reference is not a new independent item");
        Restore();
        foreach (int[] invalidPosition in new[] { new[] { -1, -1 }, new[] { 3, 0 }, new[] { 0, 2 }, new[] { 0, 0 } })
        {
            Set(inserted, "m_gridPos", Position(invalidPosition[0], invalidPosition[1]));
            Assert(Outcome(destination, before, beforeStacks, template, 3) == "Uncertain", "inserted position must be valid and not overlap an original item");
        }
        Set(inserted, "m_gridPos", Position(2, 1));
        Assert(Outcome(destination, before, beforeStacks, template, 3) == "Created", "inventory callback may move a copy to a different valid empty slot");
        Restore();
        Items(destination).Clear();
        Items(destination).Add(original);
        Set(original, "m_stack", 10);
        Assert(Outcome(destination, before, beforeStacks, template, 3) == "Uncertain", "merge-only mutation is not retried as a rejection");

        return _assertions;
    }

    private static void AssertThrows(Action action, string scenario)
    {
        try { action(); }
        catch (TargetInvocationException error) when (error.InnerException is ArgumentException || error.InnerException is InvalidOperationException)
        {
            Assert(true, scenario);
            return;
        }
        throw new InvalidOperationException("Item duplication regression: expected managed validation failure: " + scenario);
    }

    private static void Assert(bool condition, string scenario)
    {
        if (!condition) throw new InvalidOperationException("Item duplication regression: " + scenario);
        _assertions++;
    }
}
