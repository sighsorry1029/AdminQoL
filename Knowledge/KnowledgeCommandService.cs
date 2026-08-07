using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using UnityEngine;

namespace AdminQoL;

internal static class KnowledgeCommandService
{
    private delegate void PlayerAction(Player player);

    private static readonly AccessTools.FieldRef<Player, HashSet<string>> KnownRecipes =
        RequirePlayerField<HashSet<string>>("m_knownRecipes");
    private static readonly AccessTools.FieldRef<Player, Dictionary<string, int>> KnownStations =
        RequirePlayerField<Dictionary<string, int>>("m_knownStations");
    private static readonly AccessTools.FieldRef<Player, HashSet<string>> KnownMaterials =
        RequirePlayerField<HashSet<string>>("m_knownMaterial");
    private static readonly AccessTools.FieldRef<Player, HashSet<string>> KnownTrophies =
        RequirePlayerField<HashSet<string>>("m_trophies");
    private static readonly PlayerAction RefreshKnownRecipes = AccessTools.MethodDelegate<PlayerAction>(
        AccessTools.DeclaredMethod(typeof(Player), "UpdateKnownRecipesList", Type.EmptyTypes)
        ?? throw new MissingMethodException(typeof(Player).FullName, "UpdateKnownRecipesList"));

    internal static KnowledgeCommandResult LearnAll(Player localPlayer)
    {
        KnowledgeTargetIndex index = KnowledgeTargetIndex.Current();
        int learnedRecipes = SetRecipeKnowledge(localPlayer, index.Recipes, learn: true);
        int learnedPieces = SetPieceKnowledge(localPlayer, index.Pieces, learn: true);
        int learnedStations = index.Stations.Sum(station => station != null ? SetStationKnowledge(localPlayer, station, learn: true) : 0);
        int learnedItems = index.Items.Sum(item => item != null ? SetItemAndTrophyDiscovery(localPlayer, item, learn: true) : 0);

        RefreshKnownRecipes(localPlayer);
        return KnowledgeCommandResult.Ok($"AdminQoL learned {learnedRecipes} recipes, {learnedPieces} build pieces, {learnedStations} station entries, and {learnedItems} item/trophy discoveries.");
    }

    internal static KnowledgeCommandResult ResetAll(Player localPlayer)
    {
        localPlayer.ResetCharacterKnownItems();
        return KnowledgeCommandResult.Ok("AdminQoL reset known recipes, stations, materials, and trophies.");
    }

    internal static KnowledgeCommandResult ApplyTarget(Player localPlayer, string target, bool learn)
    {
        KnowledgeTargetIndex index = KnowledgeTargetIndex.Current();
        CraftingStation? station = index.FindStation(target);
        if (station != null)
        {
            List<Recipe> recipes = FindRecipesForStation(index, station).ToList();
            int stationChanged = SetStationKnowledge(localPlayer, station, learn);
            int changed = SetRecipeKnowledge(localPlayer, recipes, learn);

            string stationName = BestStationName(station);
            string message = learn
                ? $"AdminQoL learned {changed}/{recipes.Count} recipes for crafting station '{stationName}' and {stationChanged} station entry."
                : $"AdminQoL unlearned {changed}/{recipes.Count} recipes for crafting station '{stationName}' and {stationChanged} station entry.";
            return KnowledgeCommandResult.Ok(message);
        }

        ItemDrop? itemDrop = index.FindItem(target);
        if (itemDrop != null)
        {
            List<Recipe> itemRecipes = index.FindRecipesByItem(target).ToList();
            int discoveryChanged = SetItemAndTrophyDiscovery(localPlayer, itemDrop, learn);
            int changed = SetRecipeKnowledge(localPlayer, itemRecipes, learn);

            string recipeNames = itemRecipes.Count == 0
                ? "none"
                : string.Join(", ", itemRecipes.Select(BestRecipeName).Distinct(StringComparer.OrdinalIgnoreCase));
            string itemName = BestItemName(itemDrop);
            string message = learn
                ? $"AdminQoL learned item discovery '{itemName}' ({discoveryChanged}) and {changed}/{itemRecipes.Count} recipe(s): {recipeNames}."
                : $"AdminQoL unlearned item discovery '{itemName}' ({discoveryChanged}) and {changed}/{itemRecipes.Count} recipe(s): {recipeNames}.";
            return KnowledgeCommandResult.Ok(message);
        }

        List<Piece> pieces = index.FindPieces(target).ToList();
        if (pieces.Count > 0)
        {
            int changed = SetPieceKnowledge(localPlayer, pieces, learn);
            if (learn)
            {
                RefreshKnownRecipes(localPlayer);
            }

            string pieceNames = string.Join(", ", pieces.Select(BestPieceName).Distinct(StringComparer.OrdinalIgnoreCase));
            string message = learn
                ? $"AdminQoL learned {changed}/{pieces.Count} build piece(s): {pieceNames}."
                : $"AdminQoL unlearned {changed}/{pieces.Count} build piece(s): {pieceNames}.";
            return KnowledgeCommandResult.Ok(message);
        }

        return KnowledgeCommandResult.Error($"AdminQoL could not find an item recipe, crafting station, or build piece matching '{target}'.");
    }

    internal static List<string> GetTargetOptions()
    {
        return KnowledgeTargetIndex.Current().Options.ToList();
    }

    private static int SetRecipeKnowledge(Player player, IEnumerable<Recipe> recipes, bool learn)
    {
        return SetKnownNames(
            KnownRecipes(player),
            recipes.Select(recipe => recipe?.m_item?.m_itemData?.m_shared?.m_name),
            learn);
    }

    private static int SetPieceKnowledge(Player player, IEnumerable<Piece> pieces, bool learn)
    {
        return SetKnownNames(
            KnownRecipes(player),
            pieces.Select(piece => piece?.m_name),
            learn);
    }

    private static int SetKnownNames(ISet<string> knownNames, IEnumerable<string?> names, bool learn)
    {
        int changed = 0;
        IEqualityComparer<string> comparer = knownNames is HashSet<string> hashSet
            ? hashSet.Comparer
            : StringComparer.Ordinal;
        HashSet<string> processed = new(comparer);
        foreach (string? name in names)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            string knownName = name!;
            if (!processed.Add(knownName))
            {
                continue;
            }

            if (learn)
            {
                if (knownNames.Add(knownName))
                {
                    changed++;
                }
            }
            else if (knownNames.Remove(knownName))
            {
                changed++;
            }
        }

        return changed;
    }

    private static int SetStationKnowledge(Player player, CraftingStation station, bool learn)
    {
        if (string.IsNullOrWhiteSpace(station.m_name))
        {
            return 0;
        }

        Dictionary<string, int> knownStations = KnownStations(player);
        if (learn)
        {
            int before = knownStations.TryGetValue(station.m_name, out int knownLevel) ? knownLevel : 0;
            player.AddKnownStation(station);
            int after = knownStations.TryGetValue(station.m_name, out int newLevel) ? newLevel : 0;
            return after > before ? 1 : 0;
        }

        return knownStations.Remove(station.m_name) ? 1 : 0;
    }

    private static int SetItemAndTrophyDiscovery(Player player, ItemDrop itemDrop, bool learn)
    {
        string? sharedName = itemDrop.m_itemData?.m_shared?.m_name;
        if (string.IsNullOrWhiteSpace(sharedName))
        {
            return 0;
        }

        string itemName = sharedName!;
        HashSet<string> knownMaterials = KnownMaterials(player);
        HashSet<string> knownTrophies = KnownTrophies(player);
        if (learn)
        {
            int learnedEntries = knownMaterials.Add(itemName) ? 1 : 0;
            string? learnedTrophyKey = GetTrophyKey(itemDrop);
            if (!string.IsNullOrWhiteSpace(learnedTrophyKey) && knownTrophies.Add(learnedTrophyKey!))
            {
                learnedEntries++;
            }

            return learnedEntries;
        }

        int changed = knownMaterials.Remove(itemName) ? 1 : 0;
        string? trophyKey = GetTrophyKey(itemDrop);
        if (!string.IsNullOrWhiteSpace(trophyKey) && knownTrophies.Remove(trophyKey!))
        {
            changed++;
        }

        return changed;
    }

    private static AccessTools.FieldRef<Player, TField> RequirePlayerField<TField>(string name)
    {
        return AccessTools.FieldRefAccess<Player, TField>(
            AccessTools.DeclaredField(typeof(Player), name)
            ?? throw new MissingFieldException(typeof(Player).FullName, name));
    }

    private static string? GetTrophyKey(ItemDrop itemDrop)
    {
        if (itemDrop.m_itemData.m_shared.m_itemType != ItemDrop.ItemData.ItemType.Trophy)
        {
            return null;
        }

        if (itemDrop.m_itemData.m_dropPrefab != null)
        {
            return itemDrop.m_itemData.m_dropPrefab.name;
        }

        GameObject prefab = ObjectDB.instance.GetItemPrefab(itemDrop.m_itemData.m_shared);
        return prefab != null ? prefab.name : itemDrop.gameObject?.name;
    }

    private static IEnumerable<Recipe> FindRecipesForStation(KnowledgeTargetIndex index, CraftingStation station)
    {
        foreach (Recipe recipe in index.Recipes)
        {
            if (recipe == null)
            {
                continue;
            }

            CraftingStation? recipeStation = recipe.m_craftingStation;
            if (recipeStation == null)
            {
                continue;
            }

            if (string.Equals(recipeStation.m_name, station.m_name, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(recipeStation.gameObject?.name, station.gameObject?.name, StringComparison.OrdinalIgnoreCase))
            {
                yield return recipe;
            }
        }
    }

    private static string BestRecipeName(Recipe recipe)
    {
        return recipe.m_item?.gameObject?.name ?? recipe.m_item?.m_itemData?.m_shared?.m_name ?? "<unknown>";
    }

    private static string BestStationName(CraftingStation station)
    {
        return station.gameObject?.name ?? station.m_name ?? "<unknown>";
    }

    private static string BestItemName(ItemDrop itemDrop)
    {
        return itemDrop.gameObject?.name ?? itemDrop.m_itemData?.m_shared?.m_name ?? "<unknown>";
    }

    private static string BestPieceName(Piece piece)
    {
        return piece.gameObject?.name ?? piece.m_name ?? "<unknown>";
    }
}

internal readonly struct KnowledgeCommandResult
{
    internal bool Success { get; }
    internal string Message { get; }

    private KnowledgeCommandResult(bool success, string message)
    {
        Success = success;
        Message = message;
    }

    internal static KnowledgeCommandResult Ok(string message)
    {
        return new KnowledgeCommandResult(true, message);
    }

    internal static KnowledgeCommandResult Error(string message)
    {
        return new KnowledgeCommandResult(false, message);
    }
}
