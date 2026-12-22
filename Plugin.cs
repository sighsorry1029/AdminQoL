using System;
using System.Collections.Generic;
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
using ValheimAdminAccess;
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
    internal const string ModVersion = "1.1.6";
    internal const string Author = "sighsorry";
    internal const string ModGUID = $"{Author}.{ModName}";

    private static readonly Harmony Harmony = new(ModGUID);
    internal static readonly ManualLogSource Log = BepInEx.Logging.Logger.CreateLogSource(ModName);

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
    private static readonly ServerAdminProbeState AdminProbe = new();
    private static readonly AdminPermissionRpc AdminChannel = new(ModGUID);
    private static readonly bool Dedicated = string.Equals(Paths.ProcessName, "valheim_server", StringComparison.OrdinalIgnoreCase);
    private static int _adminSessionFrame = -1;

    public void Awake()
    {
        ResetServerAdminProbe();
        if (Dedicated)
        {
            // The optional dedicated-server installation only answers permission queries.
            Harmony.CreateClassProcessor(typeof(AdminConnectionPatch)).Patch();
            return;
        }

        string yamlConfigPath = Path.Combine(Paths.ConfigPath, ModName);
        EnsureYamlConfigDirectory(yamlConfigPath);

        bool saveOnSet = Config.SaveOnConfigSet;
        Config.SaveOnConfigSet = false;
        try
        {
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
            InventoryItemDuplicator.Initialize(Config);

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
        if (Dedicated)
        {
            Harmony.UnpatchSelf();
            return;
        }
        FileSystemWatcher? configWatcher = _configWatcher;
        FileSystemWatcher? itemSetWatcher = _itemSetWatcher;
        _configWatcher = null;
        _itemSetWatcher = null;

        RunCleanup(() => configWatcher?.Dispose(), "dispose the configuration watcher");
        RunCleanup(() => itemSetWatcher?.Dispose(), "dispose the itemset watcher");
        RunCleanup(LightweightXRayModule.Shutdown, "shut down prefab profiling");
        RunCleanup(InventoryItemDuplicator.Shutdown, "shut down item duplication");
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
        if (Dedicated) return;
        if (AdminProbe.HasSession)
        {
            float now = Time.realtimeSinceStartup;
            if (RefreshServerAdminSession(now, force: AdminProbe.HasAction))
            {
                try { AdminProbe.DispatchAction(now); }
                catch (Exception error) { Log.LogError(error); }
            }
        }

        LightweightXRayModule.Update();
    }

    private void OnGUI()
    {
        if (!Dedicated) LightweightXRayModule.OnGUI();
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
        return HasServerAdminAccess();
    }

    private static bool HasServerAdminAccess()
    {
        float now = Time.realtimeSinceStartup;
        if (!RefreshServerAdminSession(now))
        {
            return false;
        }

        // An old list can suggest a check but must never supply a grant. An explicit
        // user action can still discover an admin added since the last list update.
        if (AdminProbe.CanStartRequest(now) && RefreshServerAdminSession(now, force: true) &&
            AdminProbe.ServerRpc is ZRpc rpc)
        {
            if (AdminChannel.Supports(rpc) || AdminProbe.HasAccess(now) || LocalAdminAccess.IsLocalAdminOrHost())
                SendAdminProbe(rpc, null, now);
            else
                AdminProbe.DeferPassiveCheck(now);
        }
        // Cache the session snapshot only, never an allow result: revoke/expiry applies within this frame.
        return AdminProbe.HasAccess(now);
    }

    internal static bool HasServerAdminAccessForClientFeature()
    {
        return HasServerAdminAccess();
    }

    internal static bool HasCurrentGrant => AdminProbe.HasAccess(Time.realtimeSinceStartup);

    private static bool IsLocalPlayer(Humanoid humanoid)
    {
        return humanoid is Player player && player == Player.m_localPlayer;
    }

    private static bool IsAdminOnlyFeatureEnabled(ConfigEntry<bool> config, Humanoid humanoid)
    {
        return config.Value
               && IsLocalPlayer(humanoid)
               && HasServerAdminAccess();
    }

    internal static string GetAdminAccessDeniedMessage()
    {
        if (AdminProbe.IsPending)
        {
            return "AdminQoL is verifying server admin access. Try the command again in a moment.";
        }

        return "You must be host or a server admin to use this AdminQoL command.";
    }

    internal static object RequireAdmin(Terminal.ConsoleEventArgs args, Func<Terminal.ConsoleEventArgs, object> action)
    {
        try
        {
            if (!RefreshServerAdminSession(Time.realtimeSinceStartup, force: true))
                return GetAdminAccessDeniedMessage();
            if (AdminProbe.IsHost) return action(args);
            if (!RequestAdminAction(allowed =>
                {
                    if (args.Context == null) return;
                    object result = allowed ? action(args) : GetAdminAccessDeniedMessage();
                    if (result is string message) args.Context.AddString(message);
                })) return GetAdminAccessDeniedMessage();
            return true;
        }
        catch (Exception ex)
        {
            Log.LogError(ex);
            return ex.Message;
        }
    }

    internal static bool HandleServerAdminProbeRemotePrint(ZRpc rpc, string text)
    {
        float now = Time.realtimeSinceStartup;
        if (!RefreshServerAdminSession(now, force: true))
        {
            return false;
        }

        return AdminProbe.HandleReply(rpc, text, now);
    }

    internal static bool RequestAdminAction(Action<bool> action)
    {
        float now = Time.realtimeSinceStartup;
        if (!RefreshServerAdminSession(now, force: true) || AdminProbe.HasAction) return false;
        if (AdminProbe.IsHost)
        {
            action(true);
            return true;
        }
        return AdminProbe.ServerRpc is ZRpc rpc && SendAdminProbe(rpc, action, now);
    }

    [HarmonyPatch(typeof(ZNet), "OnNewConnection")]
    private static class AdminConnectionPatch
    {
        private static void Postfix(ZNet __instance, ZNetPeer peer)
        {
            AdminChannel.Register(__instance, peer, (rpc, nonce, approved) =>
            {
                float now = Time.realtimeSinceStartup;
                if (RefreshServerAdminSession(now, force: true))
                    AdminProbe.HandleDirectReply(rpc, nonce, approved, now);
            });
        }
    }

    private static bool RefreshServerAdminSession(float now, bool force = false)
    {
        try
        {
            ZNet? znet = ZNet.instance;
            Player? player = Player.m_localPlayer;
            if (znet == null || player == null || ZNet.GetConnectionStatus() != ZNet.ConnectionStatus.Connected)
            {
                ResetServerAdminProbe();
                return false;
            }

            bool isHost = znet.IsServer() && !znet.IsDedicated();
            int frame = Time.frameCount;
            if (!force && _adminSessionFrame == frame && AdminProbe.MatchesLocalContext(znet, player, isHost) &&
                (isHost || AdminProbe.ServerRpc is ZRpc cachedRpc && cachedRpc.IsConnected()))
            {
                AdminProbe.Advance(now);
                return AdminProbe.HasSession;
            }

            ZRpc? serverRpc = null;
            long serverUid = 0L;
            if (!isHost)
            {
                ZNetPeer? peer = znet.GetServerPeer();
                if (peer == null || !peer.m_server || !peer.IsReady() || peer.m_rpc == null || !peer.m_rpc.IsConnected())
                {
                    ResetServerAdminProbe();
                    return false;
                }

                serverRpc = peer.m_rpc;
                serverUid = peer.m_uid;
            }

            AdminProbe.UpdateSession(znet, player, player.GetPlayerID(), znet.GetWorldUID(), serverRpc, serverUid, isHost, now);
            _adminSessionFrame = frame;
            return AdminProbe.HasSession;
        }
        catch
        {
            // Joining/shutdown can leave an incomplete world, player, or peer. Unknown permission is denied.
            ResetServerAdminProbe();
            return false;
        }
    }

    private static bool SendAdminProbe(ZRpc rpc, Action<bool>? action, float now)
    {
        bool direct = AdminChannel.Supports(rpc);
        string? token = AdminProbe.StartCheck(now, direct, action);
        if (token == null) return false;
        try
        {
            if (direct) AdminChannel.Query(rpc, token);
            // Only for servers without a read-only query. This invokes the vanilla
            // ban-list removal path with a random, non-account sentinel.
            else ((ZNet)AdminProbe.Network!).Unban(token);
            return true;
        }
        catch (Exception ex)
        {
            AdminProbe.RejectRequest(now);
            Log.LogDebug($"Admin probe failed: {ex.Message}");
            return action != null; // The queued action receives a denial on the next update.
        }
    }

    private static void ResetServerAdminProbe()
    {
        AdminProbe.Reset();
        _adminSessionFrame = -1;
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

// Session identity and permission lifetime are kept together; this class has no Unity/native calls.
internal sealed class ServerAdminProbeState
{
    private const float RetrySeconds = 5f;
    private const float TimeoutSeconds = 3f;
    private const float GrantSeconds = 10f;

    private object? _network;
    private object? _localPlayer;
    private object? _serverRpc;
    private long _playerId;
    private long _worldUid;
    private long _serverUid;
    private bool _isHost;
    private string? _pendingToken;
    private float _pendingDeadline;
    private float _nextRequestAt;
    private float _grantExpiresAt;
    private bool _direct;
    private Action<bool>? _action;
    private bool _approved;

    internal object? Network => _network;
    internal object? ServerRpc => _serverRpc;
    internal bool HasSession => _network != null;
    internal bool IsPending => _pendingToken != null;
    internal bool IsHost => HasSession && _isHost;
    internal bool HasAction => _action != null;

    internal bool MatchesLocalContext(object network, object player, bool isHost)
    {
        return HasSession && ReferenceEquals(_network, network) && ReferenceEquals(_localPlayer, player) && _isHost == isHost;
    }

    internal void UpdateSession(object? network, object? player, long playerId, long worldUid,
        object? serverRpc, long serverUid, bool isHost, float now)
    {
        if (network == null || player == null || playerId == 0L || worldUid == 0L ||
            (!isHost && (serverRpc == null || serverUid == 0L)))
        {
            Reset();
            return;
        }

        if (!MatchesLocalContext(network, player, isHost) || _playerId != playerId || _worldUid != worldUid ||
            !ReferenceEquals(_serverRpc, serverRpc) || _serverUid != serverUid)
        {
            Reset();
            _network = network;
            _localPlayer = player;
            _playerId = playerId;
            _worldUid = worldUid;
            _serverRpc = serverRpc;
            _serverUid = serverUid;
            _isHost = isHost;
        }

        Advance(now);
    }

    internal void Advance(float now)
    {
        if (IsPending && now >= _pendingDeadline)
        {
            RejectRequest(now);
        }
        if (now >= _grantExpiresAt)
        {
            _grantExpiresAt = 0f;
        }
    }

    internal bool HasAccess(float now)
    {
        Advance(now);
        return HasSession && (_isHost || _grantExpiresAt > now);
    }

    internal bool CanStartRequest(float now)
    {
        Advance(now);
        return HasSession && !_isHost && !HasAction && !IsPending && now >= _nextRequestAt;
    }

    internal void DeferPassiveCheck(float now) => _nextRequestAt = now + 1f;

    internal string? StartCheck(float now, bool direct, Action<bool>? action)
    {
        Advance(now);
        if (!HasSession || _isHost || HasAction || (action == null && !CanStartRequest(now))) return null;

        // A click must have a new nonce, even if a passive refresh was in flight.
        _direct = direct;
        _action = action;
        _approved = false;
        _pendingToken = "adminqol_admintest_" + Guid.NewGuid().ToString("N");
        _pendingDeadline = now + TimeoutSeconds;
        _nextRequestAt = now + RetrySeconds;
        return _pendingToken;
    }

    internal void DispatchAction(float now)
    {
        Advance(now);
        if (_action == null || IsPending) return;
        var callback = _action;
        _action = null;
        callback(_approved && now < _pendingDeadline && HasAccess(now));
    }

    internal void HandleDirectReply(object rpc, string nonce, bool allowed, float now)
    {
        Advance(now);
        if (!_direct || !IsPending || !ReferenceEquals(rpc, _serverRpc) || _pendingToken != nonce) return;
        if (allowed) Approve(now);
        else RejectRequest(now);
    }

    private void Approve(float now)
    {
        _approved = true;
        _pendingToken = null;
        _grantExpiresAt = now + GrantSeconds;
        _nextRequestAt = now + RetrySeconds;
    }

    internal bool HandleReply(object rpc, string text, float now)
    {
        Advance(now);
        if (_direct || !HasSession || !IsPending || !ReferenceEquals(_serverRpc, rpc))
        {
            return false;
        }

        if (text == "Unbanning user " + _pendingToken)
        {
            Approve(now);
            return true;
        }

        if (text == "You are not admin")
        {
            // Vanilla omits the nonce on denial. Let other commands see the same denial.
            RejectRequest(now);
            return false;
        }
        return false;
    }

    internal void RejectRequest(float now)
    {
        _approved = false;
        _pendingToken = null;
        _pendingDeadline = 0f;
        _grantExpiresAt = 0f;
        _nextRequestAt = now + RetrySeconds;
    }

    internal void Reset()
    {
        _action = null;
        _approved = false;
        _direct = false;
        _network = null;
        _localPlayer = null;
        _serverRpc = null;
        _playerId = 0L;
        _worldUid = 0L;
        _serverUid = 0L;
        _isHost = false;
        _pendingToken = null;
        _pendingDeadline = 0f;
        _nextRequestAt = 0f;
        _grantExpiresAt = 0f;
    }
}

[HarmonyPatch(typeof(ZNet), "RPC_RemotePrint")]
internal static class ServerAdminProbeRemotePrintPatch
{
    private static bool Prefix(ZRpc rpc, string text)
    {
        return !AdminQoLPlugin.HandleServerAdminProbeRemotePrint(rpc, text);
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
