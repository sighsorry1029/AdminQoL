using System.Collections.Generic;
using System.Globalization;
using System.Text;
using UnityEngine;

namespace AdminQoL.LightweightXRay;

internal static class TargetInspector
{
    internal static string Inspect(ZNetView view, ZDO zdo)
    {
        int prefabHash = zdo.GetPrefab();
        string prefabName = ResolvePrefabName(view.gameObject, prefabHash);
        long creatorId = zdo.GetLong(ZDOVars.s_creator, 0L);
        long ownerId = zdo.GetOwner();
        StringBuilder builder = new(384);

        AppendValue(builder, "Prefab", $"{prefabName} ({prefabHash.ToString(CultureInfo.InvariantCulture)})");
        AppendValue(builder, "ZDOID", zdo.m_uid.ToString());
        AppendValue(builder, "Creator", ResolveCreator(zdo, creatorId));
        AppendValue(builder, "Owner", ResolveOwner(ownerId));
        builder.AppendLine("Components:").Append(BuildComponentText(view.gameObject.GetComponents<Component>()));
        return builder.ToString();
    }

    private static string ResolvePrefabName(GameObject root, int prefabHash)
    {
        string prefabName = Utils.GetPrefabName(root);
        if (!string.IsNullOrWhiteSpace(prefabName))
        {
            return prefabName;
        }

        GameObject? prefab = ZNetScene.instance != null ? ZNetScene.instance.GetPrefab(prefabHash) : null;
        if (prefab == null)
        {
            return "Unknown";
        }

        prefabName = Utils.GetPrefabName(prefab);
        return string.IsNullOrWhiteSpace(prefabName) ? prefab.name : prefabName;
    }

    private static string ResolveOwnerName(long ownerId)
    {
        if (ownerId == 0L || ZNet.instance == null)
        {
            return "Unknown";
        }

        List<ZNet.PlayerInfo> players = ZNet.instance.GetPlayerList();
        string? ownerName = null;
        int matches = 0;
        for (int i = 0; i < players.Count; i++)
        {
            ZNet.PlayerInfo player = players[i];
            if (player.m_characterID.UserID != ownerId)
            {
                continue;
            }

            matches++;
            ownerName = player.m_name;
        }

        return matches == 1 && !string.IsNullOrWhiteSpace(ownerName) ? ownerName! : "Unknown";
    }

    private static string ResolveCreator(ZDO zdo, long creatorId)
    {
        if (creatorId == 0L)
        {
            return "None";
        }

        string? creatorName = null;
        Player? creator = Player.GetPlayer(creatorId);
        if (creator != null)
        {
            creatorName = creator.GetPlayerName();
        }

        if (string.IsNullOrWhiteSpace(creatorName))
        {
            creatorName = zdo.GetString(ZDOVars.s_creatorName, string.Empty);
        }

        if (string.IsNullOrWhiteSpace(creatorName) &&
            ZoneSaviorCreatorLookup.TryResolve(creatorId, out string resolvedName))
        {
            creatorName = resolvedName;
        }

        string numericId = creatorId.ToString(CultureInfo.InvariantCulture);
        return string.IsNullOrWhiteSpace(creatorName) ? $"Unknown ({numericId})" : $"{creatorName} ({numericId})";
    }

    private static string ResolveOwner(long ownerId)
    {
        if (ownerId == 0L)
        {
            return "None";
        }

        string ownerName = ResolveOwnerName(ownerId);
        string numericId = ownerId.ToString(CultureInfo.InvariantCulture);
        return $"{ownerName} ({numericId})";
    }

    private static string BuildComponentText(Component[] components)
    {
        StringBuilder builder = new(192);
        for (int i = 0; i < components.Length; i++)
        {
            Component component = components[i];
            if (component == null)
            {
                continue;
            }

            builder.Append("  ").Append(component.GetType().Name).AppendLine();
        }

        return builder.ToString();
    }

    private static void AppendValue(StringBuilder builder, string label, string value)
    {
        builder.Append(label).Append(": ").AppendLine(value);
    }
}
