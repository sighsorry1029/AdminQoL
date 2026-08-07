using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace ConsolePanel;
internal static class ConsolePanelInputBlock
{
    private static readonly AccessTools.FieldRef<GameCamera, bool>? MouseCaptureAccessor = CreateMouseCaptureAccessor();
    private static bool _active;
    private static bool _hasStoredMouseCapture;
    private static bool _previousMouseCapture;

    internal static bool IsActive => _active;

    internal static void SetActive(bool active, bool releaseMouseCapture = false)
    {
        if (_active == active)
        {
            if (active && releaseMouseCapture)
            {
                ApplyMouseCaptureBlock();
            }
            else if (active)
            {
                RestoreMouseCapture();
            }

            return;
        }

        _active = active;
        if (active && releaseMouseCapture)
        {
            ApplyMouseCaptureBlock();
        }
        else
        {
            RestoreMouseCapture();
        }
    }

    private static void ApplyMouseCaptureBlock()
    {
        GameCamera camera = GameCamera.instance;
        AccessTools.FieldRef<GameCamera, bool>? mouseCaptureAccessor = MouseCaptureAccessor;
        if (camera == null || mouseCaptureAccessor == null)
        {
            return;
        }

        if (!_hasStoredMouseCapture)
        {
            _previousMouseCapture = mouseCaptureAccessor(camera);
            _hasStoredMouseCapture = true;
        }

        mouseCaptureAccessor(camera) = false;
        camera.UpdateMouseCapture();
    }

    private static void RestoreMouseCapture()
    {
        GameCamera camera = GameCamera.instance;
        AccessTools.FieldRef<GameCamera, bool>? mouseCaptureAccessor = MouseCaptureAccessor;
        if (camera != null && mouseCaptureAccessor != null && _hasStoredMouseCapture)
        {
            mouseCaptureAccessor(camera) = _previousMouseCapture;
            camera.UpdateMouseCapture();
        }

        _hasStoredMouseCapture = false;
    }

    private static AccessTools.FieldRef<GameCamera, bool>? CreateMouseCaptureAccessor()
    {
        FieldInfo? field = AccessTools.Field(typeof(GameCamera), "m_mouseCapture");
        return field == null ? null : AccessTools.FieldRefAccess<GameCamera, bool>(field);
    }
}
