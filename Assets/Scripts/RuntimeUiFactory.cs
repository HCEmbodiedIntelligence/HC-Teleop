using System;
using TMPro;
using UnityEngine;

public static class RuntimeUiFactory
{
    public static void ConfigureCenteredRect(RectTransform rect, Vector2 position, Vector2 size)
    {
        if (rect == null)
            return;

        rect.anchorMin = rect.anchorMax = rect.pivot = new Vector2(0.5f, 0.5f);
        rect.anchoredPosition = position;
        rect.sizeDelta = size;
    }

    public static GameObject FindOrCreate(Transform parent, string name, params Type[] components)
    {
        Transform found = parent != null ? parent.Find(name) : null;
        if (found != null)
            return found.gameObject;

        GameObject obj = new GameObject(name, components);
        if (parent != null)
            obj.transform.SetParent(parent, false);
        return obj;
    }

    public static RectTransform CreateRect(Transform parent, string name)
    {
        GameObject obj = new GameObject(name, typeof(RectTransform));
        if (parent != null)
            obj.transform.SetParent(parent, false);
        return obj.GetComponent<RectTransform>();
    }

    public static TMP_Text ConfigureLabel(
        TMP_Text tmp,
        TMP_FontAsset font,
        string text,
        float fontSize,
        FontStyles style,
        TextAlignmentOptions alignment,
        Color color,
        bool raycastTarget = false,
        bool wordWrap = false)
    {
        if (tmp == null)
            return null;

        if (font != null)
        {
            tmp.font = font;
            if (font.material != null)
                tmp.fontSharedMaterial = font.material;
        }

        tmp.text = text;
        tmp.fontSize = fontSize;
        tmp.fontStyle = style;
        tmp.alignment = alignment;
        tmp.color = color;
        tmp.raycastTarget = raycastTarget;
        tmp.enableWordWrapping = wordWrap;
        return tmp;
    }

    public static void SetTextIfChanged(TMP_Text tmp, string text)
    {
        if (tmp != null && tmp.text != text)
            tmp.text = text;
    }
}
