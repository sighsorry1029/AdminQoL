using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using AdminQoL.LightweightXRay;
using ConsolePanel;
using HarmonyLib;
using UnityEngine;

namespace AdminQoL;

internal static class AdminQoLConfigSections
{
    internal const string General = "1 - General";
    internal const string GameplayQoL = "2 - Gameplay QoL";
    internal const string PrefabProfiling = "5 - Prefab Profiling";
}

[BepInPlugin(ModGUID, ModName, ModVersion)]
public class AdminQoLPlugin : BaseUnityPlugin
{
    internal const string ModName = "AdminQoL";
    internal const string ModVersion = "1.1.4";
    internal const string Author = "sighsorry";
    internal const string ModGUID = $"{Author}.{ModName}";

    private static readonly Harmony Harmony = new(ModGUID);
    internal static readonly ManualLogSource Log = BepInEx.Logging.Logger.CreateLogSource(ModName);

    private static ConfigEntry<bool> _requireServerAdmin = null!;
    private static ConfigEntry<bool> _suppressUnlockNotifications = null!;
    private static ConfigEntry<bool> _logSuppressedUnlocks = null!;
    private static ConfigEntry<bool> _removeSkillLevelUpEffects = null!;
    private static ConfigEntry<bool> _removeSkillLevelUpAlarm = null!;
    private static ConfigEntry<bool> _removeEquipDelay = null!;
    private static ConfigEntry<bool> _ignoreCraftingStationRoofRequirement = null!;
    private static ConfigEntry<bool> _ignoreCarryWeight = null!;
    private static ConfigEntry<bool> _preventDurabilityLossFromDamage = null!;
    private static ConfigEntry<bool> _preventDurabilityLossFromUse = null!;
    private static ConfigEntry<bool> _loadYamlItemSets = null!;

    private static FileSystemWatcher? _configWatcher;
    private static FileSystemWatcher? _itemSetWatcher;
    private const string AdminProbePrefix = "adminqol_admintest_";
    private const float AdminProbeRetrySeconds = 5f;
    private const float AdminProbeTimeoutSeconds = 3f;
    private static ZNet? _adminProbeZNet;
    private static long _adminProbePlayerId;
    private static string _adminProbeToken = "";
    private static bool _adminProbePending;
    private static bool? _adminProbeVerified;
    private static float _adminProbeNextTime;
    private static float _adminProbeDeadline;
    private static int _adminOnlyFeatureAccessFrame = -1;
    private static bool _adminOnlyFeatureAccess;

    public void Awake()
    {
        ResetServerAdminProbe();

        string yamlConfigPath = Path.Combine(Paths.ConfigPath, ModName);
        EnsureYamlConfigDirectory(yamlConfigPath);

        bool saveOnSet = Config.SaveOnConfigSet;
        Config.SaveOnConfigSet = false;
        try
        {
            _requireServerAdmin = Config.Bind(AdminQoLConfigSections.General, "Require Server Admin", true, "Require the local player to be host or listed in the server admin list before AdminQoL commands run.");
            _loadYamlItemSets = Config.Bind(AdminQoLConfigSections.General, "Load YAML Item Sets", true, "Load AdminQoL.ItemSets.yml and inject those sets into Valheim's vanilla itemset command.");
            _suppressUnlockNotifications = Config.Bind(AdminQoLConfigSections.GameplayQoL, "Suppress Unlock Notifications", true, "Suppress the top-left unlock popup queue used for new recipes, items, pieces, stations, materials, and trophies.");
            _logSuppressedUnlocks = Config.Bind(AdminQoLConfigSections.GameplayQoL, "Log Suppressed Unlocks", true, "When unlock popups are suppressed, keep the unlock text in the MessageHud log.");
            _removeSkillLevelUpEffects = Config.Bind(AdminQoLConfigSections.GameplayQoL, "Remove Skill Level Up Effects", true, "Remove the VFX/SFX played when a skill gains a level.");
            _removeSkillLevelUpAlarm = Config.Bind(AdminQoLConfigSections.GameplayQoL, "Remove Skill Level Up Alarm", true, "Remove the top-left or center message when a skill gains a level.");
            _removeEquipDelay = Config.Bind(AdminQoLConfigSections.GameplayQoL, "Remove Equip Delay", true, "Equip and unequip items immediately instead of using Valheim's timed equip action.");
            _ignoreCraftingStationRoofRequirement = Config.Bind(AdminQoLConfigSections.GameplayQoL, "Ignore Crafting Station Roof Requirement", true, "Admin-only. Ignore roof and exposure checks when using crafting stations. Fire requirements still apply.");
            _ignoreCarryWeight = Config.Bind(AdminQoLConfigSections.GameplayQoL, "Ignore Carry Weight", true, "Admin-only. Prevent encumbrance and allow auto-pickup above the carry weight limit. Inventory space, stacking rules, and the game's auto-pickup toggle still apply. Displayed item weights and carry capacity are unchanged.");
            _preventDurabilityLossFromDamage = Config.Bind(AdminQoLConfigSections.GameplayQoL, "Prevent Durability Loss From Damage", true, "Admin-only. Prevent equipped armor durability loss caused by taking damage.");
            _preventDurabilityLossFromUse = Config.Bind(AdminQoLConfigSections.GameplayQoL, "Prevent Durability Loss From Use", true, "Admin-only. Prevent equipped item durability loss caused by attacking, blocking, building, repairing, or passive use drain.");
            ConsolePanelModule.Initialize(gameObject, Config);
            LightweightXRayModule.Initialize(Config);

            CustomItemSetManager.Initialize(yamlConfigPath);
            LanguageSequenceManager.Initialize(yamlConfigPath);

            Harmony.PatchAll(Assembly.GetExecutingAssembly());
            Config.Save();
        }
        finally
        {
            Config.SaveOnConfigSet = saveOnSet;
        }

        SetupConfigWatcher();
        SetupItemSetWatcher(yamlConfigPath);
    }

    private void OnDestroy()
    {
        FileSystemWatcher? configWatcher = _configWatcher;
        FileSystemWatcher? itemSetWatcher = _itemSetWatcher;
        _configWatcher = null;
        _itemSetWatcher = null;

        RunCleanup(() => configWatcher?.Dispose(), "dispose the configuration watcher");
        RunCleanup(() => itemSetWatcher?.Dispose(), "dispose the itemset watcher");
        RunCleanup(LightweightXRayModule.Shutdown, "shut down prefab profiling");
        RunCleanup(ConsolePanelModule.Shutdown, "shut down the console panel");
        RunCleanup(CustomItemSetManager.Shutdown, "restore YAML itemsets");
        RunCleanup(LanguageSequenceManager.Shutdown, "shut down the language sequence");
        RunCleanup(Config.Save, "save the configuration");
        KnowledgeTargetIndex.Invalidate();
        ResetServerAdminProbe();
        RunCleanup(Harmony.UnpatchSelf, "remove Harmony patches");
    }

    private void Update()
    {
        if (_requireServerAdmin.Value || _ignoreCraftingStationRoofRequirement.Value || _ignoreCarryWeight.Value || _preventDurabilityLossFromDamage.Value || _preventDurabilityLossFromUse.Value || LightweightXRayModule.ShouldPrimeAdminProbe())
        {
            PrimeServerAdminProbe();
        }

        LightweightXRayModule.Update();
    }

    private void OnGUI()
    {
        LightweightXRayModule.OnGUI();
    }

    private void SetupConfigWatcher()
    {
        string configFileName = $"{ModGUID}.cfg";
        _configWatcher = new FileSystemWatcher(Paths.ConfigPath, configFileName)
        {
            IncludeSubdirectories = false,
            SynchronizingObject = ThreadingHelper.SynchronizingObject,
            EnableRaisingEvents = true
        };
        _configWatcher.Changed += ReloadConfigAfterFileChange;
        _configWatcher.Created += ReloadConfigAfterFileChange;
        _configWatcher.Renamed += ReloadConfigAfterFileChange;
    }

    private void SetupItemSetWatcher(string yamlConfigPath)
    {
        try
        {
            _itemSetWatcher = new FileSystemWatcher(yamlConfigPath, CustomItemSetManager.FileWatcherFilter)
            {
                IncludeSubdirectories = false,
                SynchronizingObject = ThreadingHelper.SynchronizingObject,
                EnableRaisingEvents = true
            };
            _itemSetWatcher.Changed += ReloadItemSetsAfterFileChange;
            _itemSetWatcher.Created += ReloadItemSetsAfterFileChange;
            _itemSetWatcher.Deleted += ReloadItemSetsAfterFileChange;
            _itemSetWatcher.Renamed += ReloadItemSetsAfterFileChange;
        }
        catch (Exception ex)
        {
            _itemSetWatcher?.Dispose();
            _itemSetWatcher = null;
            Log.LogWarning($"Failed to watch the AdminQoL YAML directory: {ex.Message}");
        }
    }

    private static void EnsureYamlConfigDirectory(string yamlConfigPath)
    {
        try
        {
            Directory.CreateDirectory(yamlConfigPath);
        }
        catch (Exception ex)
        {
            Log.LogWarning($"Failed to create the AdminQoL YAML directory; YAML features will use safe fallbacks: {ex.Message}");
        }
    }

    private void ReloadConfigAfterFileChange(object sender, FileSystemEventArgs e)
    {
        bool saveOnSet = Config.SaveOnConfigSet;
        Config.SaveOnConfigSet = false;
        try
        {
            Config.Reload();
            CustomItemSetManager.Reload();
            Log.LogInfo("Configuration reloaded.");
        }
        catch (Exception ex)
        {
            Log.LogError($"Failed to reload configuration: {ex.Message}");
        }
        finally
        {
            Config.SaveOnConfigSet = saveOnSet;
        }
    }

    private void ReloadItemSetsAfterFileChange(object sender, FileSystemEventArgs e)
    {
        try
        {
            CustomItemSetManager.Reload();
        }
        catch (Exception ex)
        {
            Log.LogError($"Failed to reload YAML itemsets after '{e.ChangeType}': {ex.Message}");
        }
    }

    internal static bool ShouldSuppressUnlockNotifications()
    {
        return _suppressUnlockNotifications.Value;
    }

    internal static bool ShouldLogSuppressedUnlocks()
    {
        return _logSuppressedUnlocks.Value;
    }

    internal static bool ShouldLoadYamlItemSets()
    {
        return _loadYamlItemSets.Value;
    }

    internal static bool ShouldRemoveSkillLevelUpEffects()
    {
        return _removeSkillLevelUpEffects.Value;
    }

    internal static bool ShouldRemoveSkillLevelUpAlarm()
    {
        return _removeSkillLevelUpAlarm.Value;
    }

    internal static bool ShouldRemoveEquipDelay()
    {
        return _removeEquipDelay.Value;
    }

    internal static bool ShouldIgnoreCraftingStationRoofRequirement(Player player)
    {
        return IsAdminOnlyFeatureEnabled(_ignoreCraftingStationRoofRequirement, player);
    }

    internal static bool ShouldPreventDurabilityLossFromDamage(Player player)
    {
        return IsAdminOnlyFeatureEnabled(_preventDurabilityLossFromDamage, player);
    }

    internal static bool ShouldIgnoreCarryWeight(Player player)
    {
        return IsAdminOnlyFeatureEnabled(_ignoreCarryWeight, player);
    }

    internal static bool ShouldPreventDurabilityLossFromUse(Humanoid humanoid)
    {
        return IsAdminOnlyFeatureEnabled(_preventDurabilityLossFromUse, humanoid);
    }

    internal static ItemDurabilitySnapshot CaptureDurabilityForUse(Humanoid humanoid, ItemDrop.ItemData? item)
    {
        return ShouldPreventDurabilityLossFromUse(humanoid)
            ? new ItemDurabilitySnapshot(item)
            : default;
    }

    internal static bool HasAdminAccess()
    {
        return !_requireServerAdmin.Value || HasServerAdminAccess();
    }

    private static bool HasServerAdminAccess()
    {
        if (ZNet.instance == null)
        {
            return true;
        }

        if (ZNet.instance.IsServer() || ZNet.instance.LocalPlayerIsAdminOrHost())
        {
            MarkServerAdminProbeSuccess(ZNet.instance);
            return true;
        }

        UpdateServerAdminProbeState();
        if (_adminProbeVerified == true && !string.IsNullOrWhiteSpace(_adminProbeToken))
        {
            StartServerAdminProbe();
            return true;
        }

        StartServerAdminProbe();
        return false;
    }

    private static bool HasCachedServerAdminAccessForAdminOnlyFeature()
    {
        int frame = Time.frameCount;
        if (_adminOnlyFeatureAccessFrame == frame)
        {
            return _adminOnlyFeatureAccess;
        }

        _adminOnlyFeatureAccessFrame = frame;
        _adminOnlyFeatureAccess = HasServerAdminAccess();
        return _adminOnlyFeatureAccess;
    }

    internal static bool HasServerAdminAccessForClientFeature()
    {
        return HasCachedServerAdminAccessForAdminOnlyFeature();
    }

    private static bool IsLocalPlayer(Humanoid humanoid)
    {
        return humanoid is Player player && player == Player.m_localPlayer;
    }

    private static bool IsAdminOnlyFeatureEnabled(ConfigEntry<bool> config, Humanoid humanoid)
    {
        return config.Value
               && IsLocalPlayer(humanoid)
               && HasCachedServerAdminAccessForAdminOnlyFeature();
    }

    internal static string GetAdminAccessDeniedMessage()
    {
        if (_adminProbePending)
        {
            return "AdminQoL is verifying server admin access. Try the command again in a moment.";
        }

        return "You must be host or a server admin to use this AdminQoL command.";
    }

    internal static object RequireAdmin(Terminal.ConsoleEventArgs args, Func<Terminal.ConsoleEventArgs, object> action)
    {
        try
        {
            if (!HasAdminAccess())
            {
                return GetAdminAccessDeniedMessage();
            }

            return action(args);
        }
        catch (Exception ex)
        {
            Log.LogError(ex);
            return ex.Message;
        }
    }

    internal static bool HandleServerAdminProbeRemotePrint(string text)
    {
        if (!_adminProbePending)
        {
            return false;
        }

        if (string.Equals(text, $"Unbanning user {_adminProbeToken}", StringComparison.Ordinal))
        {
            MarkServerAdminProbeSuccess(ZNet.instance);
            return true;
        }

        if (string.Equals(text, "You are not admin", StringComparison.Ordinal))
        {
            MarkServerAdminProbeFailure();
            return true;
        }

        return false;
    }

    private static void PrimeServerAdminProbe()
    {
        if (ZNet.instance == null || ZNet.instance.IsServer())
        {
            ResetServerAdminProbe();
            return;
        }

        UpdateServerAdminProbeState();
        StartServerAdminProbe();
    }

    private static void UpdateServerAdminProbeState()
    {
        ZNet? znet = ZNet.instance;
        long playerId = GetLocalPlayerId();
        if (!ReferenceEquals(_adminProbeZNet, znet) || _adminProbePlayerId != playerId)
        {
            ResetServerAdminProbe();
            _adminProbeZNet = znet;
            _adminProbePlayerId = playerId;
            _adminProbeToken = playerId > 0 ? AdminProbePrefix + playerId.ToString(CultureInfo.InvariantCulture) : "";
        }

        if (_adminProbePending && Time.realtimeSinceStartup > _adminProbeDeadline)
        {
            MarkServerAdminProbeFailure();
        }
    }

    private static void StartServerAdminProbe()
    {
        ZNet? znet = ZNet.instance;
        if (znet == null || znet.IsServer())
        {
            return;
        }

        UpdateServerAdminProbeState();
        if (_adminProbePending || string.IsNullOrWhiteSpace(_adminProbeToken))
        {
            return;
        }

        float now = Time.realtimeSinceStartup;
        if (now < _adminProbeNextTime)
        {
            return;
        }

        try
        {
            _adminProbePending = true;
            _adminProbeDeadline = now + AdminProbeTimeoutSeconds;
            _adminProbeNextTime = now + AdminProbeRetrySeconds;
            znet.Unban(_adminProbeToken);
        }
        catch (Exception ex)
        {
            MarkServerAdminProbeFailure();
            Log.LogDebug($"Admin probe failed: {ex.Message}");
        }
    }

    private static void MarkServerAdminProbeSuccess(ZNet? znet)
    {
        _adminProbeZNet = znet;
        _adminProbePlayerId = GetLocalPlayerId();
        _adminProbeToken = _adminProbePlayerId > 0
            ? AdminProbePrefix + _adminProbePlayerId.ToString(CultureInfo.InvariantCulture)
            : "";
        _adminProbePending = false;
        _adminProbeVerified = true;
        _adminProbeNextTime = Time.realtimeSinceStartup + AdminProbeRetrySeconds;
    }

    private static void MarkServerAdminProbeFailure()
    {
        _adminProbePending = false;
        _adminProbeVerified = false;
        _adminProbeNextTime = Time.realtimeSinceStartup + AdminProbeRetrySeconds;
    }

    private static void ResetServerAdminProbe()
    {
        _adminProbeZNet = null;
        _adminProbePlayerId = 0;
        _adminProbeToken = "";
        _adminProbePending = false;
        _adminProbeVerified = null;
        _adminProbeNextTime = 0f;
        _adminProbeDeadline = 0f;
        _adminOnlyFeatureAccessFrame = -1;
        _adminOnlyFeatureAccess = false;
    }

    private static long GetLocalPlayerId()
    {
        long playerId = Game.instance?.GetPlayerProfile()?.GetPlayerID() ?? 0L;
        if (playerId != 0L)
        {
            return playerId;
        }

        Player localPlayer = Player.m_localPlayer;
        return localPlayer != null ? localPlayer.GetPlayerID() : 0L;
    }

    private static void RunCleanup(Action cleanup, string description)
    {
        try
        {
            cleanup();
        }
        catch (Exception ex)
        {
            Log.LogError($"Failed to {description}: {ex.Message}");
        }
    }
}

[HarmonyPatch(typeof(ZNet), "RPC_RemotePrint")]
internal static class ServerAdminProbeRemotePrintPatch
{
    private static bool Prefix(string text)
    {
        return !AdminQoLPlugin.HandleServerAdminProbeRemotePrint(text);
    }
}

internal readonly struct ItemDurabilitySnapshot
{
    private readonly ItemDrop.ItemData? _item;
    private readonly float _durability;

    internal ItemDurabilitySnapshot(ItemDrop.ItemData? item)
    {
        _item = item;
        _durability = item?.m_durability ?? 0f;
    }

    internal void RestoreLoss()
    {
        if (_item != null && _item.m_durability < _durability)
        {
            _item.m_durability = _durability;
        }
    }
}

[HarmonyPatch(typeof(MessageHud), nameof(MessageHud.QueueUnlockMsg))]
internal static class SuppressUnlockMessagePatch
{
    private static readonly MethodInfo? AddLogMethod = AccessTools.Method(
        typeof(MessageHud),
        "AddLog",
        new[] { typeof(string) });

    private static bool Prefix(MessageHud __instance, string topic, string description)
    {
        if (!AdminQoLPlugin.ShouldSuppressUnlockNotifications())
        {
            return true;
        }

        if (AdminQoLPlugin.ShouldLogSuppressedUnlocks())
        {
            AddLogMethod?.Invoke(__instance, new object[] { $"{topic}: {description}" });
        }

        return false;
    }
}

[HarmonyPatch(typeof(Player), nameof(Player.OnSkillLevelup))]
internal static class SkillLevelUpEffectsPatch
{
    private static bool Prefix()
    {
        return !AdminQoLPlugin.ShouldRemoveSkillLevelUpEffects();
    }
}

[HarmonyPatch(typeof(Player), nameof(Player.Message))]
internal static class SkillLevelUpAlarmPatch
{
    private static bool Prefix(string msg)
    {
        return !AdminQoLPlugin.ShouldRemoveSkillLevelUpAlarm() || !IsSkillLevelUpMessage(msg);
    }

    private static bool IsSkillLevelUpMessage(string? msg)
    {
        string message = msg ?? "";
        if (string.IsNullOrWhiteSpace(message))
        {
            return false;
        }

        return message.TrimStart().StartsWith("$msg_skillup ", StringComparison.OrdinalIgnoreCase);
    }
}

[HarmonyPatch(typeof(CraftingStation), nameof(CraftingStation.CheckUsable), new[] { typeof(Player), typeof(bool) })]
internal static class IgnoreCraftingStationRoofRequirementPatch
{
    private static void Prefix(CraftingStation __instance, Player player, ref bool __state)
    {
        __state = __instance.m_craftRequireRoof;
        if (__state && AdminQoLPlugin.ShouldIgnoreCraftingStationRoofRequirement(player))
        {
            __instance.m_craftRequireRoof = false;
        }
    }

    private static Exception? Finalizer(Exception? __exception, CraftingStation __instance, bool __state)
    {
        __instance.m_craftRequireRoof = __state;
        return __exception;
    }
}

[HarmonyPatch(typeof(Player), nameof(Player.IsEncumbered), new Type[0])]
internal static class IgnoreCarryWeightEncumbrancePatch
{
    private static void Postfix(Player __instance, ref bool __result)
    {
        if (__result && AdminQoLPlugin.ShouldIgnoreCarryWeight(__instance))
        {
            __result = false;
        }
    }
}

[HarmonyPatch(typeof(Player), "AutoPickup", new[] { typeof(float) })]
internal static class IgnoreCarryWeightAutoPickupPatch
{
    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        List<CodeInstruction> code = instructions.ToList();
        MethodInfo carryLimit = typeof(Player).GetMethod(nameof(Player.GetMaxCarryWeight), Type.EmptyTypes)!;
        int index = -1;
        int matches = 0;
        for (int i = 0; i < code.Count; i++)
        {
            if ((code[i].opcode == OpCodes.Call || code[i].opcode == OpCodes.Callvirt)
                && Equals(code[i].operand, carryLimit))
            {
                index = i;
                matches++;
            }
        }

        if (matches != 1)
        {
            AdminQoLPlugin.Log.LogWarning($"Cannot apply Ignore Carry Weight to auto-pickup: expected one carry-limit call, found {matches}. Auto-pickup retains its existing weight check.");
            return code;
        }

        // Change only this weight comparison; keep slot, ownership, delay, and pickup handling intact.
        // Reuse the instruction so branch labels and exception-block markers stay attached.
        code[index].opcode = OpCodes.Call;
        code[index].operand = typeof(IgnoreCarryWeightAutoPickupPatch).GetMethod(
            nameof(GetAutoPickupCarryLimit), BindingFlags.Static | BindingFlags.NonPublic)!;
        return code;
    }

    private static float GetAutoPickupCarryLimit(Player player)
    {
        float limit = player.GetMaxCarryWeight();
        return AdminQoLPlugin.ShouldIgnoreCarryWeight(player) ? float.PositiveInfinity : limit;
    }
}

[HarmonyPatch(typeof(Player), "DamageArmorDurability")]
internal static class PreventArmorDurabilityLossFromDamagePatch
{
    private static bool Prefix(Player __instance)
    {
        return !AdminQoLPlugin.ShouldPreventDurabilityLossFromDamage(__instance);
    }
}

[HarmonyPatch(typeof(Humanoid), "DrainEquipedItemDurability")]
internal static class PreventPassiveDurabilityLossFromUsePatch
{
    private static bool Prefix(Humanoid __instance)
    {
        return !AdminQoLPlugin.ShouldPreventDurabilityLossFromUse(__instance);
    }
}

[HarmonyPatch(typeof(Humanoid), "BlockAttack", new[] { typeof(HitData), typeof(Character) })]
internal static class PreventBlockDurabilityLossFromUsePatch
{
    private static void Prefix(
        Humanoid __instance,
        ItemDrop.ItemData? ___m_leftItem,
        ref ItemDurabilitySnapshot __state)
    {
        __state = AdminQoLPlugin.CaptureDurabilityForUse(
            __instance,
            ___m_leftItem ?? __instance.GetCurrentWeapon());
    }

    private static void Postfix(ItemDurabilitySnapshot __state)
    {
        __state.RestoreLoss();
    }
}

[HarmonyPatch]
internal static class PreventAttackDurabilityLossFromUsePatch
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(Attack), "ProjectileAttackTriggered");
        yield return AccessTools.Method(typeof(Attack), "DoNonAttack");
        yield return AccessTools.Method(typeof(Attack), "DoAreaAttack");
        yield return AccessTools.Method(typeof(Attack), "DoMeleeAttack");
    }

    private static void Prefix(
        Humanoid ___m_character,
        ItemDrop.ItemData? ___m_weapon,
        ref ItemDurabilitySnapshot __state)
    {
        __state = AdminQoLPlugin.CaptureDurabilityForUse(___m_character, ___m_weapon);
    }

    private static void Postfix(ItemDurabilitySnapshot __state)
    {
        __state.RestoreLoss();
    }
}

[HarmonyPatch(typeof(Player), "UpdatePlacement", new[] { typeof(bool), typeof(float) })]
internal static class PreventPlacementDurabilityLossFromUsePatch
{
    private static void Prefix(
        Player __instance,
        ItemDrop.ItemData? ___m_rightItem,
        ref ItemDurabilitySnapshot __state)
    {
        __state = AdminQoLPlugin.CaptureDurabilityForUse(__instance, ___m_rightItem);
    }

    private static void Postfix(ItemDurabilitySnapshot __state)
    {
        __state.RestoreLoss();
    }
}

[HarmonyPatch(typeof(Player), "Repair", new[] { typeof(ItemDrop.ItemData), typeof(Piece) })]
internal static class PreventRepairDurabilityLossFromUsePatch
{
    private static void Prefix(Player __instance, ItemDrop.ItemData toolItem, ref ItemDurabilitySnapshot __state)
    {
        __state = AdminQoLPlugin.CaptureDurabilityForUse(__instance, toolItem);
    }

    private static void Postfix(ItemDurabilitySnapshot __state)
    {
        __state.RestoreLoss();
    }
}

[HarmonyPatch(typeof(Player), "QueueEquipAction")]
internal static class InstantEquipActionPatch
{
    private static readonly MethodInfo? CancelReloadAction = AccessTools.Method(typeof(Player), "CancelReloadAction");

    private static bool Prefix(Player __instance, ItemDrop.ItemData item)
    {
        if (!AdminQoLPlugin.ShouldRemoveEquipDelay())
        {
            return true;
        }

        if (item == null)
        {
            return false;
        }

        if (__instance.IsEquipActionQueued(item))
        {
            __instance.RemoveEquipAction(item);
            return false;
        }

        CancelReloadAction?.Invoke(__instance, null);
        __instance.EquipItem(item);
        return false;
    }
}

[HarmonyPatch(typeof(Player), "QueueUnequipAction")]
internal static class InstantUnequipActionPatch
{
    private static readonly MethodInfo? CancelReloadAction = AccessTools.Method(typeof(Player), "CancelReloadAction");

    private static bool Prefix(Player __instance, ItemDrop.ItemData item)
    {
        if (!AdminQoLPlugin.ShouldRemoveEquipDelay())
        {
            return true;
        }

        if (item == null)
        {
            return false;
        }

        if (__instance.IsEquipActionQueued(item))
        {
            __instance.RemoveEquipAction(item);
            return false;
        }

        CancelReloadAction?.Invoke(__instance, null);
        __instance.UnequipItem(item);
        return false;
    }
}

[HarmonyPatch(typeof(ObjectDB), "Awake")]
internal static class ObjectDBAwakePatch
{
    private static void Postfix()
    {
        KnowledgeTargetIndex.Invalidate();
        CustomItemSetManager.ApplyYamlSetsToItemSets(ItemSets.instance);
    }
}
