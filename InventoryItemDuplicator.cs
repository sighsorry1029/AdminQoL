using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BepInEx.Configuration;
using HarmonyLib;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace AdminQoL;

internal enum DuplicationOutcome
{
    Created,
    Rejected,
    Uncertain
}

// Keep the input, source selection and insertion checks together. No world items,
// clipboard format, external mod dependency, or independent inventory storage.
internal static class InventoryItemDuplicator
{
    private static readonly MethodInfo? FindEmptySlot = typeof(Inventory).GetMethod(
        "FindEmptySlot", BindingFlags.Instance | BindingFlags.NonPublic, null, new[] { typeof(bool) }, null);
    private static readonly MethodInfo? AddToSlot = typeof(Inventory).GetMethod(
        "AddItem", BindingFlags.Instance | BindingFlags.NonPublic, null,
        new[] { typeof(ItemDrop.ItemData), typeof(int), typeof(int), typeof(int), typeof(bool) }, null);
    private static readonly FieldInfo? CraftTimer = typeof(InventoryGui).GetField("m_craftTimer",
        BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

    private static ConfigEntry<bool> _enabled = null!;
    private static ConfigEntry<KeyboardShortcut> _shortcut = null!;
    private static bool _initialized;
    private static bool _inProgress;
    private static int _lastHandledFrame = -1;

    internal static void Initialize(ConfigFile config)
    {
        const string section = "6 - Item Duplication";
        _enabled = config.Bind(section, "Enabled", true,
            "Admin-only. Duplicate an item from your own inventory into a separate empty slot, preserving custom data. No automatic stacking or ground drops.");
        _shortcut = config.Bind(section, "Duplicate Item Key", new KeyboardShortcut(KeyCode.C, KeyCode.LeftControl),
            "Duplicate the held selection, or the hovered stack when not holding an item. Default: Left Ctrl+C. Rebind to use another shortcut. Original items are not consumed; generated items are marked cheated.");
        _lastHandledFrame = -1;
        _inProgress = false;
        _initialized = true;
    }

    internal static void Shutdown()
    {
        _initialized = false;
        _inProgress = false;
        _lastHandledFrame = -1;
    }

    internal static void HandleShortcut(InventoryGui gui, ItemDrop.ItemData? dragItem,
        Inventory? dragInventory, int dragAmount, float craftTimer)
    {
        if (!_initialized || !_enabled.Value || _inProgress || Application.isBatchMode ||
            !ReferenceEquals(gui, InventoryGui.instance) || !InventoryGui.IsVisible() ||
            _lastHandledFrame == Time.frameCount || !_shortcut.Value.IsDown())
        {
            return;
        }

        _lastHandledFrame = Time.frameCount;
        _inProgress = true;
        try
        {
            Player? player = Player.m_localPlayer;
            if (player == null || player.IsDead() || player.IsTeleporting() || player.InCutscene() ||
                IsInputBlocked(gui, craftTimer))
            {
                return;
            }

            Inventory inventory = player.GetInventory();
            ItemDrop.ItemData? hovered = null;
            if (dragItem == null && gui.m_playerGrid != null &&
                ReferenceEquals(gui.m_playerGrid.GetInventory(), inventory))
            {
                Vector3 pointer = ZInput.pointerPosition;
                hovered = gui.m_playerGrid.GetItem(new Vector2i(Mathf.RoundToInt(pointer.x), Mathf.RoundToInt(pointer.y)));
            }

            ItemDrop.ItemData? source = SelectSource(inventory, dragItem, dragInventory, dragAmount, hovered, out int amount);
            if (source == null)
            {
                return;
            }
            Vector2i position = source.m_gridPos;
            int stack = source.m_stack;
            if (!AdminQoLPlugin.RequestAdminAction(allowed =>
            {
                if (!_initialized || !_enabled.Value || player == null || !ReferenceEquals(player, Player.m_localPlayer) ||
                    gui == null || !ReferenceEquals(gui, InventoryGui.instance) || !InventoryGui.IsVisible() ||
                    player.IsDead() || player.InCutscene() || player.IsTeleporting() ||
                    !ReferenceEquals(player.GetInventory(), inventory) || !inventory.ContainsItem(source) ||
                    source.m_stack != stack || source.m_gridPos != position ||
                    CraftTimer?.GetValue(gui) is not float timer || IsInputBlocked(gui, timer)) return;
                if (!allowed)
                {
                    player.Message(MessageHud.MessageType.Center, AdminQoLPlugin.GetAdminAccessDeniedMessage());
                    return;
                }
                _inProgress = true;
                try { player.Message(MessageHud.MessageType.Center, DuplicateItem(inventory, source, amount)); }
                finally { _inProgress = false; }
            })) player.Message(MessageHud.MessageType.Center, AdminQoLPlugin.GetAdminAccessDeniedMessage());
        }
        catch (Exception ex)
        {
            // This may be a notification exception after insertion. Never retry the operation.
            AdminQoLPlugin.Log.LogError($"Item duplication interrupted; inspect the inventory before retrying: {ex}");
        }
        finally
        {
            _inProgress = false;
        }
    }

    private static bool IsInputBlocked(InventoryGui gui, float craftTimer)
    {
        if (craftTimer >= 0f || global::Console.IsVisible() || Menu.IsVisible() || TextInput.IsVisible() ||
            Minimap.IsOpen() || GameCamera.InFreeFly() || GUIUtility.keyboardControl != 0 ||
            (Chat.instance != null && Chat.instance.HasFocus()) ||
            (TextViewer.instance != null && TextViewer.instance.IsVisible()) ||
            gui.m_splitDialog.IsActive || gui.m_variantDialog.gameObject.activeInHierarchy ||
            gui.m_trophiesPanel.activeInHierarchy || gui.m_skillsDialog.gameObject.activeInHierarchy ||
            gui.m_textsDialog.gameObject.activeInHierarchy || gui.m_achievementsPanel.gameObject.activeInHierarchy)
        {
            return true;
        }

        // Only inspect the focused UI on a shortcut press, not on every frame.
        GameObject? selected = EventSystem.current?.currentSelectedGameObject;
        if (selected == null)
        {
            return false;
        }
        TMP_InputField? tmpInput = selected.GetComponentInParent<TMP_InputField>();
        InputField? input = selected.GetComponentInParent<InputField>();
        return (tmpInput != null && tmpInput.isFocused) || (input != null && input.isFocused);
    }

    internal static ItemDrop.ItemData? SelectSource(Inventory inventory, ItemDrop.ItemData? dragItem,
        Inventory? dragInventory, int dragAmount, ItemDrop.ItemData? hoveredItem, out int amount)
    {
        amount = 0;
        ItemDrop.ItemData? source = dragItem ?? hoveredItem;
        if ((dragItem != null && !ReferenceEquals(dragInventory, inventory)) || source == null ||
            !inventory.ContainsItem(source))
        {
            return null;
        }

        int requested = dragItem != null ? dragAmount : source.m_stack;
        if (source.m_shared == null || requested <= 0 || requested > source.m_stack ||
            requested > source.m_shared.m_maxStackSize)
        {
            return null;
        }
        amount = requested;
        return source;
    }

    internal static ItemDrop.ItemData PrepareClone(ItemDrop.ItemData source, int amount)
    {
        if (source == null || source.m_shared == null || source.m_customData == null ||
            amount <= 0 || amount > source.m_stack || amount > source.m_shared.m_maxStackSize)
        {
            throw new ArgumentException("Invalid item or duplication amount.");
        }

        ItemDrop.ItemData copy = source.Clone();
        if (copy == null || ReferenceEquals(copy, source) || !HasSameItemData(source, copy))
        {
            throw new InvalidOperationException("An item Clone hook did not preserve the item's metadata; duplication cancelled.");
        }
        if (ReferenceEquals(copy.m_customData, source.m_customData))
        {
            copy.m_customData = new Dictionary<string, string>(source.m_customData);
        }

        copy.m_stack = amount;
        copy.m_equipped = false;
        copy.m_gridPos = new Vector2i(-1, -1);
        copy.m_lastAttackTime = 0f;
        copy.m_lastProjectile = null;
        copy.m_cheated = true;
        return copy;
    }

    private static string DuplicateItem(Inventory inventory, ItemDrop.ItemData source, int amount)
    {
        if (FindEmptySlot?.ReturnType != typeof(Vector2i) || AddToSlot?.ReturnType != typeof(bool))
        {
            return "Item duplication is unavailable: the game's inventory API does not match.";
        }

        ItemDrop.ItemData[] beforeItems = inventory.GetAllItems().ToArray();
        int[] beforeStacks = beforeItems.Select(item => item.m_stack).ToArray();
        ItemDrop.ItemData? copy = null;
        Exception? error = null;
        try
        {
            copy = PrepareClone(source, amount);
            // Use the game's slot policy (and existing inventory-mod patches). A
            // capacity check alone may count stack space, which we must not use.
            Vector2i slot = (Vector2i)FindEmptySlot.Invoke(inventory, new object[] { false })!;
            if (!IsEmptyValidSlot(inventory, slot))
            {
                return "Item duplication needs a separate empty inventory slot.";
            }
            // Check the NEW item, not the original: inventory mods may exempt moves
            // of an existing item from their carry-count limits.
            if (!inventory.CanAddItem(copy, amount))
            {
                return "Item duplication was blocked by inventory capacity or item limits.";
            }
            if (ClassifyInsertion(inventory, beforeItems, beforeStacks, copy, amount) != DuplicationOutcome.Rejected ||
                !inventory.ContainsItem(source) || !IsEmptyValidSlot(inventory, slot))
            {
                return "Inventory changed during duplication preparation; no insertion was attempted.";
            }
            Player? currentPlayer = Player.m_localPlayer;
            if (currentPlayer == null || !ReferenceEquals(currentPlayer.GetInventory(), inventory) ||
                currentPlayer.IsDead() || currentPlayer.IsTeleporting() || !AdminQoLPlugin.HasAdminAccess())
            {
                return "Item duplication cancelled: the local player or admin access changed.";
            }

            // The public AddItem overloads merge stacks even with an explicit pos.
            // This original private overload inserts a clone at an empty position,
            // preserving normal Changed()/cheat notifications and existing patches.
            // Only the temporary copy can be consumed by the insertion operation.
            AddToSlot.Invoke(inventory, new object[] { copy, amount, slot.x, slot.y, false });
        }
        catch (Exception ex)
        {
            error = ex is TargetInvocationException { InnerException: { } inner } ? inner : ex;
            AdminQoLPlugin.Log.LogWarning($"Item duplication did not complete normally; it will not be retried: {error}");
        }

        DuplicationOutcome outcome = copy == null ? DuplicationOutcome.Uncertain :
            ClassifyInsertion(inventory, beforeItems, beforeStacks, copy, amount);
        if (outcome == DuplicationOutcome.Created)
        {
            return error == null ? $"Duplicated {amount} item(s) into a separate slot." :
                $"Duplicated {amount} item(s), but an inventory callback failed. Check the log; no retry was made.";
        }
        if (outcome == DuplicationOutcome.Rejected && error == null)
        {
            return "Item duplication was rejected; no item was added.";
        }
        return "Could not verify item duplication. Inspect the inventory before retrying; no automatic retry was made.";
    }

    internal static bool IsEmptyValidSlot(Inventory inventory, Vector2i slot)
    {
        return slot.x >= 0 && slot.y >= 0 && slot.x < inventory.GetWidth() && slot.y < inventory.GetHeight() &&
               inventory.GetItemAt(slot.x, slot.y) == null;
    }

    internal static DuplicationOutcome ClassifyInsertion(Inventory inventory, ItemDrop.ItemData[] beforeItems,
        int[] beforeStacks, ItemDrop.ItemData template, int amount)
    {
        List<ItemDrop.ItemData> after = inventory.GetAllItems();
        if (beforeItems.Length != beforeStacks.Length || after.Count < beforeItems.Length || after.Count > beforeItems.Length + 1)
        {
            return DuplicationOutcome.Uncertain;
        }
        for (int i = 0; i < beforeItems.Length; i++)
        {
            if (!after.Contains(beforeItems[i]) || beforeItems[i].m_stack != beforeStacks[i])
            {
                return DuplicationOutcome.Uncertain;
            }
        }
        if (after.Count == beforeItems.Length)
        {
            return DuplicationOutcome.Rejected;
        }

        ItemDrop.ItemData? created = null;
        foreach (ItemDrop.ItemData item in after)
        {
            if (Array.IndexOf(beforeItems, item) < 0)
            {
                if (created != null) return DuplicationOutcome.Uncertain;
                created = item;
            }
        }
        if (created == null || ReferenceEquals(created, template) || created.m_stack != amount ||
            !HasSameItemData(created, template) || ReferenceEquals(created.m_customData, template.m_customData))
        {
            return DuplicationOutcome.Uncertain;
        }
        if (created.m_gridPos.x < 0 || created.m_gridPos.y < 0 ||
            created.m_gridPos.x >= inventory.GetWidth() || created.m_gridPos.y >= inventory.GetHeight())
        {
            return DuplicationOutcome.Uncertain;
        }
        foreach (ItemDrop.ItemData original in beforeItems)
        {
            if (ReferenceEquals(created.m_customData, original.m_customData) || created.m_gridPos == original.m_gridPos)
            {
                return DuplicationOutcome.Uncertain;
            }
        }
        return DuplicationOutcome.Created;
    }

    private static bool HasSameItemData(ItemDrop.ItemData first, ItemDrop.ItemData second)
    {
        return ReferenceEquals(first.m_shared, second.m_shared) && ReferenceEquals(first.m_dropPrefab, second.m_dropPrefab) &&
               first.m_quality == second.m_quality && first.m_durability.Equals(second.m_durability) &&
               first.m_variant == second.m_variant && first.m_worldLevel == second.m_worldLevel &&
               first.m_crafterID == second.m_crafterID && first.m_crafterName == second.m_crafterName &&
               first.m_pickedUp == second.m_pickedUp && first.m_cheated == second.m_cheated &&
               first.m_equipped == second.m_equipped && first.m_lastAttackTime.Equals(second.m_lastAttackTime) &&
               ReferenceEquals(first.m_lastProjectile, second.m_lastProjectile) && HasSameCustomData(first, second);
    }

    private static bool HasSameCustomData(ItemDrop.ItemData first, ItemDrop.ItemData second)
    {
        if (first.m_customData == null || second.m_customData == null || first.m_customData.Count != second.m_customData.Count)
        {
            return false;
        }
        foreach (KeyValuePair<string, string> entry in first.m_customData)
        {
            if (!second.m_customData.TryGetValue(entry.Key, out string value) || entry.Value != value) return false;
        }
        return true;
    }
}

[HarmonyPatch(typeof(InventoryGui), "Update", new Type[0])]
internal static class InventoryItemDuplicationInputPatch
{
    private static void Postfix(InventoryGui __instance, ItemDrop.ItemData? ___m_dragItem,
        Inventory? ___m_dragInventory, int ___m_dragAmount, float ___m_craftTimer)
    {
        InventoryItemDuplicator.HandleShortcut(__instance, ___m_dragItem, ___m_dragInventory, ___m_dragAmount, ___m_craftTimer);
    }
}
