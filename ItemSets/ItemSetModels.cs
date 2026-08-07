using System;
using System.Collections.Generic;

namespace AdminQoL;
internal sealed class ActiveItemSetApplication
{
    private readonly string _setName;
    private readonly List<ItemSetItemModifier> _modifiers;
    private int _nextIndex;

    internal ActiveItemSetApplication(string setName, List<ItemSetItemModifier> modifiers)
    {
        _setName = setName;
        _modifiers = modifiers;
    }

    internal void ApplyNext(string prefabName, ItemDrop.ItemData itemData)
    {
        if (_nextIndex >= _modifiers.Count)
        {
            return;
        }

        int matchIndex = -1;
        for (int index = _nextIndex; index < _modifiers.Count; index++)
        {
            if (string.Equals(_modifiers[index].PrefabName, prefabName, StringComparison.OrdinalIgnoreCase))
            {
                matchIndex = index;
                break;
            }
        }

        if (matchIndex < 0)
        {
            return;
        }

        ItemSetItemModifier modifier = _modifiers[matchIndex];
        _nextIndex = matchIndex + 1;

        if (!modifier.HasModData)
        {
            return;
        }

        if (modifier.Jewelcrafting != null)
        {
            JewelcraftingItemSetIntegration.Apply(_setName, modifier.PrefabName, itemData, modifier.Jewelcrafting);
        }

        if (modifier.EpicLoot != null)
        {
            EpicLootItemSetIntegration.Apply(_setName, modifier.PrefabName, itemData, modifier.EpicLoot);
        }
    }
}
internal sealed class ItemSetItemModifier
{
    internal string PrefabName { get; }
    internal YamlJewelcraftingItem? Jewelcrafting { get; }
    internal YamlEpicLootItem? EpicLoot { get; }
    internal bool HasModData => Jewelcrafting != null || EpicLoot != null;

    internal ItemSetItemModifier(string prefabName, YamlJewelcraftingItem? jewelcrafting, YamlEpicLootItem? epicLoot)
    {
        PrefabName = prefabName;
        Jewelcrafting = jewelcrafting;
        EpicLoot = epicLoot;
    }
}
