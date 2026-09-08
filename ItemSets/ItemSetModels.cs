using System;
using System.Collections.Generic;

namespace AdminQoL;
internal sealed class ActiveItemSetApplication
{
    private readonly string _setName;
    private readonly IReadOnlyList<ItemSetItemModifier> _modifiers;
    private readonly List<CraftingStation> _knownStations;
    private int _nextIndex;

    internal ActiveItemSetApplication? Previous { get; }

    internal ActiveItemSetApplication(string setName, IReadOnlyList<ItemSetItemModifier> modifiers, List<CraftingStation> knownStations, ActiveItemSetApplication? previous)
    {
        _setName = setName;
        _modifiers = modifiers;
        _knownStations = knownStations;
        Previous = previous;
    }

    internal bool ContainsKnownStation(CraftingStation station)
    {
        foreach (CraftingStation knownStation in _knownStations)
        {
            if (ReferenceEquals(knownStation, station))
            {
                return true;
            }
        }

        return false;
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
