using UnityEngine;

namespace ConsolePanel;
internal static class ConsolePanelInputBlock
{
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
        if (camera == null)
        {
            return;
        }

        if (!_hasStoredMouseCapture)
        {
            _previousMouseCapture = camera.m_mouseCapture;
            _hasStoredMouseCapture = true;
        }

        camera.m_mouseCapture = false;
        camera.UpdateMouseCapture();
    }

    private static void RestoreMouseCapture()
    {
        GameCamera camera = GameCamera.instance;
        if (camera != null && _hasStoredMouseCapture)
        {
            camera.m_mouseCapture = _previousMouseCapture;
            camera.UpdateMouseCapture();
        }

        _hasStoredMouseCapture = false;
    }
}
