using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HarmonyLib;
using UnityEngine;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace AdminQoL;
internal static partial class CustomItemSetManager
{
    private sealed class ReplacementBatch
    {
        internal List<(ItemSets.ItemSet Set, int Index)> Entries { get; }

        internal ReplacementBatch(List<(ItemSets.ItemSet Set, int Index)> entries)
        {
            Entries = entries;
        }
    }

    internal const string FileName = "AdminQoL.ItemSets.yml";
    internal const string FileWatcherFilter = "AdminQoL.ItemSets*.yml";
    private const string EpicLootFileName = "AdminQoL.ItemSets.EpicLoot.yml";
    private const string JewelcraftingFileName = "AdminQoL.ItemSets.Jewelcrafting.yml";

    private static readonly IDeserializer Deserializer = new DeserializerBuilder()
        .WithNamingConvention(CamelCaseNamingConvention.Instance)
        .IgnoreUnmatchedProperties()
        .Build();

    private static readonly ISerializer Serializer = new SerializerBuilder()
        .WithNamingConvention(CamelCaseNamingConvention.Instance)
        .ConfigureDefaultValuesHandling(DefaultValuesHandling.OmitNull)
        .Build();

    private static readonly object ApplyLock = new();
    private static string _configPath = "";
    private static string _filePath = "";
    private static string _epicLootFilePath = "";
    private static string _jewelcraftingFilePath = "";
    private static ItemSets? _snapshotSource;
    // Kept for example YAML generation; reload restore uses the applied/replaced tracking below.
    private static List<ItemSets.ItemSet>? _itemSetSnapshot;
    private static List<ItemSets.ItemSet> _appliedYamlSets = new();
    private static List<ReplacementBatch> _replacementBatches = new();
    private static List<string> _loadedSetNames = new();
    private static Dictionary<string, List<ItemSetItemModifier>> _itemModifiersBySetName = new(StringComparer.OrdinalIgnoreCase);

    [ThreadStatic]
    private static ActiveItemSetApplication? _activeApplication;

    internal static int LoadedSetCount => _loadedSetNames.Count;

    internal static void Initialize(string configPath)
    {
        _configPath = configPath;
        _filePath = Path.Combine(configPath, FileName);
        _epicLootFilePath = Path.Combine(configPath, EpicLootFileName);
        _jewelcraftingFilePath = Path.Combine(configPath, JewelcraftingFileName);
    }

    internal static List<string> GetLoadedSetNames()
    {
        return _loadedSetNames.OrderBy(name => name).ToList();
    }

    internal static void Reload()
    {
        ApplyYamlSetsToItemSets(ItemSets.instance);
    }

    internal static void Shutdown()
    {
        lock (ApplyLock)
        {
            try
            {
                if (_snapshotSource != null)
                {
                    RestorePreviousApplication(_snapshotSource);
                }
            }
            catch (Exception ex)
            {
                AdminQoLPlugin.Log.LogWarning($"Failed to restore YAML itemsets during shutdown: {ex.Message}");
            }
            finally
            {
                _configPath = "";
                _filePath = "";
                _epicLootFilePath = "";
                _jewelcraftingFilePath = "";
                _snapshotSource = null;
                _itemSetSnapshot = null;
                _appliedYamlSets = new List<ItemSets.ItemSet>();
                _replacementBatches = new List<ReplacementBatch>();
                _loadedSetNames = new List<string>();
                _itemModifiersBySetName = new Dictionary<string, List<ItemSetItemModifier>>(StringComparer.OrdinalIgnoreCase);
                _activeApplication = null;
            }
        }
    }

    internal static void ApplyYamlSetsToItemSets(ItemSets? itemSets)
    {
        if (itemSets == null)
        {
            return;
        }

        lock (ApplyLock)
        {
            EnsureSnapshot(itemSets);
            RestorePreviousApplication(itemSets);

            if (!AdminQoLPlugin.ShouldLoadYamlItemSets() || ObjectDB.instance == null)
            {
                _loadedSetNames = new List<string>();
                _itemModifiersBySetName = new Dictionary<string, List<ItemSetItemModifier>>(StringComparer.OrdinalIgnoreCase);
                return;
            }

            List<YamlItemSet> yamlSets;
            try
            {
                yamlSets = LoadConfig();
            }
            catch (Exception ex)
            {
                _loadedSetNames = new List<string>();
                _itemModifiersBySetName = new Dictionary<string, List<ItemSetItemModifier>>(StringComparer.OrdinalIgnoreCase);
                AdminQoLPlugin.Log.LogError($"Failed to prepare YAML itemsets: {ex.Message}");
                return;
            }

            List<string> loadedNames = new();
            List<ItemSets.ItemSet> appliedItemSets = new();
            List<ReplacementBatch> replacementBatches = new();
            Dictionary<string, List<ItemSetItemModifier>> modifiersBySetName = new(StringComparer.OrdinalIgnoreCase);

            foreach (YamlItemSet yamlSet in yamlSets)
            {
                if (yamlSet == null)
                {
                    AdminQoLPlugin.Log.LogWarning("Skipped an empty YAML itemset entry.");
                    continue;
                }

                if (yamlSet.Enabled == false)
                {
                    continue;
                }

                if (string.IsNullOrWhiteSpace(yamlSet.Name))
                {
                    AdminQoLPlugin.Log.LogWarning("Skipped an itemset with no name.");
                    continue;
                }

                bool replaceExisting = yamlSet.ReplaceExisting == true;
                if (!replaceExisting && itemSets.m_sets.Any(set => IsNamedSet(set, yamlSet.Name)))
                {
                    AdminQoLPlugin.Log.LogWarning($"Skipped YAML itemset '{yamlSet.Name}' because a set with that name already exists.");
                    continue;
                }

                ItemSets.ItemSet itemSet;
                List<ItemSetItemModifier> itemModifiers;
                try
                {
                    itemSet = BuildItemSet(yamlSet, out itemModifiers);
                }
                catch (Exception ex)
                {
                    AdminQoLPlugin.Log.LogWarning($"Skipped YAML itemset '{yamlSet.Name}' because it could not be built: {ex.Message}");
                    continue;
                }

                if (replaceExisting)
                {
                    List<(ItemSets.ItemSet Set, int Index)> replacedSets = itemSets.m_sets
                        .Select((set, index) => (Set: set, Index: index))
                        .Where(entry => IsNamedSet(entry.Set, yamlSet.Name) && !appliedItemSets.Any(appliedSet => ReferenceEquals(appliedSet, entry.Set)))
                        .ToList();
                    if (replacedSets.Count > 0)
                    {
                        replacementBatches.Add(new ReplacementBatch(replacedSets));
                    }

                    itemSets.m_sets.RemoveAll(set => IsNamedSet(set, yamlSet.Name));
                }

                itemSets.m_sets.Add(itemSet);
                appliedItemSets.Add(itemSet);
                loadedNames.Add(itemSet.m_name);

                if (itemModifiers.Any(modifier => modifier.HasModData))
                {
                    modifiersBySetName[itemSet.m_name] = itemModifiers;
                }
                else
                {
                    modifiersBySetName.Remove(itemSet.m_name);
                }
            }

            _appliedYamlSets = appliedItemSets;
            _replacementBatches = replacementBatches;
            _loadedSetNames = loadedNames;
            _itemModifiersBySetName = modifiersBySetName;
            AdminQoLPlugin.Log.LogInfo($"Loaded {_loadedSetNames.Count} YAML itemsets.");
        }
    }

    private static void EnsureSnapshot(ItemSets itemSets)
    {
        if (_itemSetSnapshot != null && ReferenceEquals(_snapshotSource, itemSets))
        {
            return;
        }

        _snapshotSource = itemSets;
        _itemSetSnapshot = itemSets.m_sets.ToList();
        _appliedYamlSets = new List<ItemSets.ItemSet>();
        _replacementBatches = new List<ReplacementBatch>();
        _loadedSetNames = new List<string>();
        _itemModifiersBySetName = new Dictionary<string, List<ItemSetItemModifier>>(StringComparer.OrdinalIgnoreCase);
    }

    private static void RestorePreviousApplication(ItemSets itemSets)
    {
        if (_appliedYamlSets.Count > 0)
        {
            itemSets.m_sets.RemoveAll(set => _appliedYamlSets.Any(appliedSet => ReferenceEquals(appliedSet, set)));
        }

        for (int batchIndex = _replacementBatches.Count - 1; batchIndex >= 0; batchIndex--)
        {
            foreach ((ItemSets.ItemSet Set, int Index) replacedSet in _replacementBatches[batchIndex].Entries.OrderBy(entry => entry.Index))
            {
                if (replacedSet.Set != null && !itemSets.m_sets.Any(set => ReferenceEquals(set, replacedSet.Set)))
                {
                    int index = Math.Min(Math.Max(replacedSet.Index, 0), itemSets.m_sets.Count);
                    itemSets.m_sets.Insert(index, replacedSet.Set);
                }
            }
        }

        _appliedYamlSets = new List<ItemSets.ItemSet>();
        _replacementBatches = new List<ReplacementBatch>();
    }

    private static bool IsNamedSet(ItemSets.ItemSet? itemSet, string name)
    {
        return itemSet != null && string.Equals(itemSet.m_name, name, StringComparison.OrdinalIgnoreCase);
    }

    internal static bool TryBeginItemSetApplication(ItemSets itemSets, string setName, out ActiveItemSetApplication? application)
    {
        application = null;
        ItemSets.ItemSet? itemSet = itemSets.GetSet(setName);
        if (itemSet == null)
        {
            return true;
        }

        if (!TryCollectKnownStations(itemSets, itemSet, out List<CraftingStation> knownStations))
        {
            AdminQoLPlugin.Log.LogWarning($"Skipped itemset '{setName}' because its known-item inheritance contains a cycle.");
            return false;
        }

        IReadOnlyList<ItemSetItemModifier> modifiers;
        lock (ApplyLock)
        {
            modifiers = _itemModifiersBySetName.TryGetValue(setName, out List<ItemSetItemModifier> configuredModifiers)
                ? configuredModifiers.ToList()
                : Array.Empty<ItemSetItemModifier>();
        }

        application = new ActiveItemSetApplication(setName, modifiers, knownStations, _activeApplication);
        _activeApplication = application;
        return true;
    }

    private static bool TryCollectKnownStations(ItemSets itemSets, ItemSets.ItemSet root, out List<CraftingStation> knownStations)
    {
        knownStations = new List<CraftingStation>();
        HashSet<ItemSets.ItemSet> visiting = new() { root };
        HashSet<ItemSets.ItemSet> visited = new();
        Stack<(ItemSets.ItemSet Set, int NextParent)> pending = new();
        knownStations.AddRange(root.m_knownStations);
        pending.Push((root, 0));

        while (pending.Count > 0)
        {
            (ItemSets.ItemSet set, int nextParent) = pending.Pop();
            if (nextParent >= set.m_inheritKnownFromItemSet.Count)
            {
                visiting.Remove(set);
                visited.Add(set);
                continue;
            }

            pending.Push((set, nextParent + 1));
            // Use vanilla lookup and visit order so duplicate names, case handling, and missing parents keep their existing meaning.
            ItemSets.ItemSet? inheritedSet = itemSets.GetSet(set.m_inheritKnownFromItemSet[nextParent]);
            if (inheritedSet == null || visited.Contains(inheritedSet))
            {
                continue;
            }

            if (!visiting.Add(inheritedSet))
            {
                return false;
            }

            knownStations.AddRange(inheritedSet.m_knownStations);
            pending.Push((inheritedSet, 0));
        }

        return true;
    }

    internal static void EndItemSetApplication(ActiveItemSetApplication? application)
    {
        if (application != null && ReferenceEquals(_activeApplication, application))
        {
            _activeApplication = application.Previous;
        }
    }

    internal static bool ShouldUsePrefabStationLevel(CraftingStation station)
    {
        return _activeApplication != null &&
               _activeApplication.ContainsKnownStation(station) &&
               station != null &&
               !station.gameObject.scene.IsValid();
    }

    internal static void ApplyItemModifiers(string prefabName, ItemDrop.ItemData itemData)
    {
        _activeApplication?.ApplyNext(prefabName, itemData);
    }
}

[HarmonyPatch(typeof(ItemSets), nameof(ItemSets.Awake))]
internal static class ItemSetsAwakePatch
{
    private static void Postfix(ItemSets __instance)
    {
        CustomItemSetManager.ApplyYamlSetsToItemSets(__instance);
    }
}

[HarmonyPatch(typeof(ItemSets), nameof(ItemSets.TryGetSet))]
internal static class ItemSetsTryGetSetPatch
{
    private static bool Prefix(ItemSets __instance, string name, ref bool __result, out ActiveItemSetApplication? __state)
    {
        __state = null;
        if (Player.m_localPlayer == null || CustomItemSetManager.TryBeginItemSetApplication(__instance, name, out __state))
        {
            return true;
        }

        __result = false;
        return false;
    }

    private static Exception? Finalizer(Exception? __exception, ActiveItemSetApplication? __state)
    {
        CustomItemSetManager.EndItemSetApplication(__state);
        return __exception;
    }
}

[HarmonyPatch(typeof(CraftingStation), nameof(CraftingStation.GetLevel), new[] { typeof(bool) })]
internal static class ItemSetPrefabStationLevelPatch
{
    private static bool Prefix(CraftingStation __instance, ref int __result)
    {
        if (!CustomItemSetManager.ShouldUsePrefabStationLevel(__instance))
        {
            return true;
        }

        __result = 1;
        return false;
    }
}

[HarmonyPatch(typeof(Inventory), nameof(Inventory.AddItem), new[]
{
    typeof(string),
    typeof(int),
    typeof(int),
    typeof(int),
    typeof(long),
    typeof(string),
    typeof(Vector2i),
    typeof(bool),
    typeof(bool),
    typeof(bool)
})]
internal static class InventoryAddItemFromNamePatch
{
    private static void Postfix(string name, ItemDrop.ItemData __result)
    {
        if (__result != null)
        {
            CustomItemSetManager.ApplyItemModifiers(name, __result);
        }
    }
}
