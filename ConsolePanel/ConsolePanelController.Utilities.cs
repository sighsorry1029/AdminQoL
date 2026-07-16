using UnityEngine;

namespace ConsolePanel;
internal sealed partial class ConsolePanelController
{
    private static GameObject CreateUiObject(string name, Transform parent)
    {
        GameObject obj = new(name, typeof(RectTransform));
        obj.layer = 5;
        obj.transform.SetParent(parent, false);
        return obj;
    }

    private static void Stretch(RectTransform rect)
    {
        rect.anchorMin = Vector2.zero;
        rect.anchorMax = Vector2.one;
        rect.offsetMin = Vector2.zero;
        rect.offsetMax = Vector2.zero;
        rect.pivot = new Vector2(0.5f, 0.5f);
    }
}
