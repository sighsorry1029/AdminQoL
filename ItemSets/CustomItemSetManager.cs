using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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

    internal static ActiveItemSetApplication? BeginItemSetApplication(string setName)
    {
        if (string.IsNullOrWhiteSpace(setName))
        {
            return null;
        }

        List<ItemSetItemModifier>? modifiers;
        lock (ApplyLock)
        {
            if (!_itemModifiersBySetName.TryGetValue(setName, out modifiers))
            {
                return null;
            }

            modifiers = modifiers.ToList();
        }

        ActiveItemSetApplication application = new(setName, modifiers);
        _activeApplication = application;
        return application;
    }

    internal static void EndItemSetApplication(ActiveItemSetApplication? application)
    {
        if (application != null && ReferenceEquals(_activeApplication, application))
        {
            _activeApplication = null;
        }
    }

    internal static void ApplyItemModifiers(string prefabName, ItemDrop.ItemData itemData)
    {
        _activeApplication?.ApplyNext(prefabName, itemData);
    }
}
