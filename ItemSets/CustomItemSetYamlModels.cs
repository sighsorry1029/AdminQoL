using System;
using System.Collections.Generic;

namespace AdminQoL;
internal static partial class CustomItemSetManager
{
    private sealed class YamlItemSetFile
    {
        public List<YamlItemSet> ItemSets { get; set; } = new();
    }

    private sealed class YamlItemSet
    {
        public bool? Enabled { get; set; }
        public string Name { get; set; } = "";
        public bool? ReplaceExisting { get; set; }
        public List<YamlSetItem> Items { get; set; } = new();
        public List<YamlSetSkill> Skills { get; set; } = new();
        public List<string> KnownStations { get; set; } = new();
        public List<string> KnownItems { get; set; } = new();
        public List<string> InheritKnownFromItemSet { get; set; } = new();
    }

    private sealed class YamlSetItem
    {
        public string Prefab { get; set; } = "";
        public int Quality { get; set; } = 1;
        public int Stack { get; set; } = 1;
        public bool Use { get; set; } = true;
        public int HotbarSlot { get; set; }
        public YamlJewelcraftingItem? Jewelcrafting { get; set; }
        public YamlEpicLootItem? EpicLoot { get; set; }
    }

    private sealed class YamlSetSkill
    {
        public string Skill { get; set; } = "";
        public int Level { get; set; }
    }
}

internal sealed class YamlJewelcraftingItem
{
    public bool? SocketsLocked { get; set; }
    public bool? SocketSlotsLocked { get; set; }
    public List<string> Sockets { get; set; } = new();
}

internal sealed class YamlEpicLootItem
{
    public string? Rarity { get; set; }
    public Dictionary<string, float> RarityWeights { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string? LegendaryId { get; set; }
    public string? SetId { get; set; }
    public string? DisplayName { get; set; }
    public string? TypeNameOverride { get; set; }
    public bool? Unidentified { get; set; }
    public int? EffectCount { get; set; }
    public List<YamlEpicLootEffect> Effects { get; set; } = new();
    public List<int> AugmentedEffectIndices { get; set; } = new();
}

internal sealed class YamlEpicLootEffect
{
    public string Type { get; set; } = "";
    public object? Value { get; set; }
}
