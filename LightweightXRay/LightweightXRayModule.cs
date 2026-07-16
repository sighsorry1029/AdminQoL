using System;
using BepInEx.Configuration;
using TMPro;
using UnityEngine;

namespace AdminQoL.LightweightXRay;

internal enum XRayDisplayMode
{
    Toggle,
    Hold
}

internal static class LightweightXRayModule
{
    private const float OverlayWidth = 430f;
    private const float OverlayMargin = 16f;
    private const float HoverNameGap = 14f;
    private const float RefreshIntervalSeconds = 1f;
    private const int DefaultFontSize = 14;
    private const int MinimumFontSize = 10;

    private static readonly GUIContent OverlayContent = new();
    private static readonly Vector3[] HoverNameCorners = new Vector3[4];

    private static ConfigEntry<bool> Enabled = null!;
    private static ConfigEntry<bool> RequireAdmin = null!;
    private static ConfigEntry<XRayDisplayMode> DisplayMode = null!;
    private static ConfigEntry<KeyboardShortcut> DisplayKey = null!;
    private static ConfigEntry<KeyboardShortcut> CopyKey = null!;

    private static bool _initialized;
    private static bool _toggleVisible = true;
    private static bool _renderOverlay;
    private static ZNet? _sessionZNet;
    private static Player? _sessionPlayer;
    private static ZDOID _currentZdoId = ZDOID.None;
    private static int _currentViewInstanceId;
    private static float _nextRefreshTime;
    private static string? _snapshotText;
    private static GUIStyle? _boxStyle;
    private static GUIStyle? _labelStyle;
    private static bool _hasLoggedInspectionFailure;
    private static ZDOID _loggedFailureZdoId = ZDOID.None;

    internal static void Initialize(ConfigFile config)
    {
        Enabled = config.Bind(AdminQoLConfigSections.PrefabProfiling, "Enabled", true,
            OrderedDescription("Enable the local read-only hover inspector.", 700));
        RequireAdmin = config.Bind(AdminQoLConfigSections.PrefabProfiling, "Require Admin", true,
            OrderedDescription("Only show inspection data when AdminQoL verifies host or server-admin access.", 600));
        DisplayMode = config.Bind(AdminQoLConfigSections.PrefabProfiling, "Display Mode", XRayDisplayMode.Toggle,
            OrderedDescription("Toggle keeps the inspector enabled after pressing the display key. Hold shows it only while the key is held.", 500));
        DisplayKey = config.Bind(AdminQoLConfigSections.PrefabProfiling, "Display Key", new KeyboardShortcut(KeyCode.G),
            OrderedDescription("Keyboard shortcut used to toggle or hold the inspector.", 400));
        CopyKey = config.Bind(AdminQoLConfigSections.PrefabProfiling, "Copy Key", new KeyboardShortcut(KeyCode.H),
            OrderedDescription("Copy the current cached inspection snapshot to the clipboard.", 300));

        _toggleVisible = true;
        _initialized = true;
    }

    internal static void Shutdown()
    {
        _initialized = false;
        ResetSession();
        OverlayContent.text = string.Empty;
        _boxStyle = null;
        _labelStyle = null;
    }

    internal static bool ShouldPrimeAdminProbe()
    {
        return _initialized && Enabled.Value && RequireAdmin.Value && !Application.isBatchMode;
    }

    internal static void Update()
    {
        if (!_initialized || !Enabled.Value || Application.isBatchMode)
        {
            ResetSession();
            return;
        }

        ZNet? znet = ZNet.instance;
        Player? player = Player.m_localPlayer;
        if (znet == null || player == null)
        {
            ResetSession();
            return;
        }

        if (!ReferenceEquals(_sessionZNet, znet) || !ReferenceEquals(_sessionPlayer, player))
        {
            ResetSession();
            _sessionZNet = znet;
            _sessionPlayer = player;
        }

        if (IsInputBlocked() || !IsDisplayRequested())
        {
            ClearCurrentTarget();
            return;
        }

        if (RequireAdmin.Value && !AdminQoLPlugin.HasServerAdminAccessForClientFeature())
        {
            ClearCurrentTarget();
            return;
        }

        GameObject? target = player.GetHoverObject();
        ZNetView? view = ResolveView(target);
        if (view == null || !view.IsValid())
        {
            ClearCurrentTarget();
            return;
        }

        ZDO? zdo = view.GetZDO();
        if (zdo == null)
        {
            ClearCurrentTarget();
            return;
        }

        int viewInstanceId = view.gameObject.GetInstanceID();
        bool targetChanged = _currentViewInstanceId != viewInstanceId || _currentZdoId != zdo.m_uid;
        float now = Time.realtimeSinceStartup;
        if (targetChanged || now >= _nextRefreshTime)
        {
            RefreshSnapshot(view, zdo, viewInstanceId, now);
        }

        _renderOverlay = _snapshotText != null;
        if (_renderOverlay && CopyKey.Value.IsDown())
        {
            GUIUtility.systemCopyBuffer = _snapshotText!;
        }
    }

    internal static void OnGUI()
    {
        if (!_initialized || !_renderOverlay || _snapshotText == null || Event.current == null || Event.current.type != EventType.Repaint)
        {
            return;
        }

        EnsureStyles();
        if (_boxStyle == null || _labelStyle == null)
        {
            return;
        }

        float width = Mathf.Min(OverlayWidth, Screen.width - OverlayMargin * 2f);
        if (width < 180f)
        {
            return;
        }

        float contentWidth = width - 20f;
        float availableHeight = Screen.height - OverlayMargin * 2f;
        _labelStyle.fontSize = DefaultFontSize;
        float contentHeight = _labelStyle.CalcHeight(OverlayContent, contentWidth);
        if (contentHeight + 20f > availableHeight)
        {
            float scale = availableHeight / (contentHeight + 20f);
            _labelStyle.fontSize = Mathf.Clamp(Mathf.FloorToInt(DefaultFontSize * scale), MinimumFontSize, DefaultFontSize);
            contentHeight = _labelStyle.CalcHeight(OverlayContent, contentWidth);
        }

        float height = Mathf.Min(contentHeight + 20f, availableHeight);
        Rect boxRect = CalculateOverlayRect(width, height);
        Rect labelRect = new(boxRect.x + 10f, boxRect.y + 10f, contentWidth, height - 20f);

        Color previousColor = GUI.color;
        GUI.color = new Color(0.18f, 0.18f, 0.18f, 0.96f);
        GUI.Box(boxRect, GUIContent.none, _boxStyle);
        GUI.color = previousColor;
        GUI.Label(labelRect, OverlayContent, _labelStyle);
    }

    private static Rect CalculateOverlayRect(float width, float height)
    {
        float x;
        float y;
        if (TryGetHoverNameScreenRect(out Rect hoverNameRect))
        {
            x = hoverNameRect.xMax + HoverNameGap;
            y = hoverNameRect.yMin;
            if (x + width > Screen.width - OverlayMargin)
            {
                x = hoverNameRect.xMin - width - HoverNameGap;
            }
        }
        else
        {
            x = Screen.width * 0.5f + HoverNameGap;
            y = Screen.height * 0.5f + HoverNameGap;
        }

        float maxX = Mathf.Max(OverlayMargin, Screen.width - width - OverlayMargin);
        float maxY = Mathf.Max(OverlayMargin, Screen.height - height - OverlayMargin);
        return new Rect(
            Mathf.Clamp(x, OverlayMargin, maxX),
            Mathf.Clamp(y, OverlayMargin, maxY),
            width,
            height);
    }

    private static bool TryGetHoverNameScreenRect(out Rect screenRect)
    {
        screenRect = default;
        Hud? hud = Hud.instance;
        TextMeshProUGUI? hoverName = hud != null ? hud.m_hoverName : null;
        if (hoverName == null || !hoverName.gameObject.activeInHierarchy || string.IsNullOrEmpty(hoverName.text))
        {
            return false;
        }

        RectTransform rectTransform = hoverName.rectTransform;
        Bounds textBounds = hoverName.textBounds;
        if (textBounds.size.sqrMagnitude > 0.0001f)
        {
            Vector3 min = textBounds.min;
            Vector3 max = textBounds.max;
            HoverNameCorners[0] = rectTransform.TransformPoint(new Vector3(min.x, min.y, 0f));
            HoverNameCorners[1] = rectTransform.TransformPoint(new Vector3(min.x, max.y, 0f));
            HoverNameCorners[2] = rectTransform.TransformPoint(new Vector3(max.x, max.y, 0f));
            HoverNameCorners[3] = rectTransform.TransformPoint(new Vector3(max.x, min.y, 0f));
        }
        else
        {
            rectTransform.GetWorldCorners(HoverNameCorners);
        }

        Canvas? canvas = hoverName.canvas;
        Camera? camera = canvas != null && canvas.renderMode != RenderMode.ScreenSpaceOverlay ? canvas.worldCamera : null;
        float xMin = float.PositiveInfinity;
        float xMax = float.NegativeInfinity;
        float yMin = float.PositiveInfinity;
        float yMax = float.NegativeInfinity;
        for (int i = 0; i < HoverNameCorners.Length; i++)
        {
            Vector2 point = RectTransformUtility.WorldToScreenPoint(camera, HoverNameCorners[i]);
            xMin = Mathf.Min(xMin, point.x);
            xMax = Mathf.Max(xMax, point.x);
            yMin = Mathf.Min(yMin, point.y);
            yMax = Mathf.Max(yMax, point.y);
        }

        if (float.IsInfinity(xMin) || float.IsInfinity(yMin))
        {
            return false;
        }

        screenRect = Rect.MinMaxRect(xMin, Screen.height - yMax, xMax, Screen.height - yMin);
        return true;
    }

    private static void RefreshSnapshot(ZNetView view, ZDO zdo, int viewInstanceId, float now)
    {
        _currentViewInstanceId = viewInstanceId;
        _currentZdoId = zdo.m_uid;
        _nextRefreshTime = now + RefreshIntervalSeconds;

        try
        {
            _snapshotText = TargetInspector.Inspect(view, zdo);
            OverlayContent.text = _snapshotText;
            _hasLoggedInspectionFailure = false;
        }
        catch (Exception ex)
        {
            _snapshotText = null;
            OverlayContent.text = string.Empty;
            if (!_hasLoggedInspectionFailure || _loggedFailureZdoId != zdo.m_uid)
            {
                _hasLoggedInspectionFailure = true;
                _loggedFailureZdoId = zdo.m_uid;
                AdminQoLPlugin.Log.LogDebug($"Prefab profiling could not inspect {zdo.m_uid}: {ex.Message}");
            }
        }
    }

    private static ZNetView? ResolveView(GameObject? target)
    {
        if (target == null)
        {
            return null;
        }

        ZNetView? view = target.GetComponentInParent<ZNetView>();
        if (view == null && target.transform.root != null)
        {
            view = target.transform.root.GetComponent<ZNetView>();
        }

        return view;
    }

    private static bool IsDisplayRequested()
    {
        if (DisplayMode.Value == XRayDisplayMode.Hold)
        {
            return DisplayKey.Value.IsPressed();
        }

        if (DisplayKey.Value.IsDown())
        {
            _toggleVisible = !_toggleVisible;
        }

        return _toggleVisible;
    }

    private static bool IsInputBlocked()
    {
        return global::Console.IsVisible()
               || Menu.IsVisible()
               || TextInput.IsVisible()
               || Minimap.InTextInput()
               || (Chat.instance != null && Chat.instance.HasFocus())
               || (TextViewer.instance != null && TextViewer.instance.IsVisible());
    }

    private static void ClearCurrentTarget()
    {
        _renderOverlay = false;
        _currentViewInstanceId = 0;
        _currentZdoId = ZDOID.None;
        _nextRefreshTime = 0f;
        _snapshotText = null;
        OverlayContent.text = string.Empty;
    }

    private static void ResetSession()
    {
        ClearCurrentTarget();
        _sessionZNet = null;
        _sessionPlayer = null;
        _hasLoggedInspectionFailure = false;
        _loggedFailureZdoId = ZDOID.None;
    }

    private static void EnsureStyles()
    {
        if (_boxStyle == null)
        {
            _boxStyle = new GUIStyle(GUI.skin.box);
        }

        if (_labelStyle == null)
        {
            _labelStyle = new GUIStyle(GUI.skin.label)
            {
                alignment = TextAnchor.UpperLeft,
                fontSize = 14,
                richText = false,
                wordWrap = true
            };
            _labelStyle.normal.textColor = Color.white;
        }
    }

    private static ConfigDescription OrderedDescription(string description, int order)
    {
        return new ConfigDescription(description, null, new ConfigurationManagerAttributes { Order = order });
    }

    private sealed class ConfigurationManagerAttributes
    {
        public int? Order { get; set; }
    }

}
