using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace AdminQoL;
internal static partial class CustomItemSetManager
{
    private static List<YamlItemSet> LoadConfig()
    {
        TryGenerateFile(_filePath, EnsureYamlFileFromVanillaSets);
        EnsureOptionalExampleFiles();

        List<YamlItemSet> itemSets = new();
        foreach (string path in GetConfigFilePaths())
        {
            try
            {
                string yaml = File.ReadAllText(path);
                YamlItemSetFile? file = Deserializer.Deserialize<YamlItemSetFile>(yaml);
                if (file?.ItemSets != null)
                {
                    itemSets.AddRange(file.ItemSets);
                }
            }
            catch (Exception ex)
            {
                AdminQoLPlugin.Log.LogError($"Failed to read {Path.GetFileName(path)}: {ex.Message}");
            }
        }

        return itemSets;
    }

    private static List<string> GetConfigFilePaths()
    {
        if (string.IsNullOrWhiteSpace(_configPath) || !Directory.Exists(_configPath))
        {
            return new List<string>();
        }

        return Directory.GetFiles(_configPath, FileWatcherFilter)
            .Where(ShouldLoadConfigFile)
            .OrderBy(path => string.Equals(Path.GetFileName(path), FileName, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static bool ShouldLoadConfigFile(string path)
    {
        string fileName = Path.GetFileName(path);
        if (string.Equals(fileName, EpicLootFileName, StringComparison.OrdinalIgnoreCase))
        {
            return IsAssemblyLoaded("EpicLoot");
        }

        if (string.Equals(fileName, JewelcraftingFileName, StringComparison.OrdinalIgnoreCase))
        {
            return IsAssemblyLoaded("Jewelcrafting");
        }

        return true;
    }

    private static bool IsAssemblyLoaded(string assemblyName)
    {
        return OptionalModReflection.FindAssembly(assemblyName) != null;
    }

    private static void EnsureOptionalExampleFiles()
    {
        if (!string.IsNullOrWhiteSpace(_epicLootFilePath) && !File.Exists(_epicLootFilePath))
        {
            TryGenerateFile(_epicLootFilePath, () => WriteExampleFile(_epicLootFilePath, BuildEpicLootExampleYaml()));
        }

        if (!string.IsNullOrWhiteSpace(_jewelcraftingFilePath) && !File.Exists(_jewelcraftingFilePath))
        {
            TryGenerateFile(_jewelcraftingFilePath, () => WriteExampleFile(_jewelcraftingFilePath, BuildJewelcraftingExampleYaml()));
        }
    }

    private static void TryGenerateFile(string path, Action generateFile)
    {
        try
        {
            generateFile();
        }
        catch (Exception ex)
        {
            AdminQoLPlugin.Log.LogWarning($"Failed to create {Path.GetFileName(path)}: {ex.Message}");
        }
    }

    private static void WriteExampleFile(string path, string contents)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, contents);
        AdminQoLPlugin.Log.LogInfo($"Created {Path.GetFileName(path)}.");
    }
}
