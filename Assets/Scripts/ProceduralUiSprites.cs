using System.Collections.Generic;
using UnityEngine;

public static class ProceduralUiSprites
{
    private static readonly Dictionary<int, Sprite> roundedRectCache = new Dictionary<int, Sprite>();
    private static Sprite circleSprite;
    private static Sprite ringSprite;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    private static void ResetCache()
    {
        roundedRectCache.Clear();
        circleSprite = null;
        ringSprite = null;
    }

    public static Sprite GetCircleSprite()
    {
        if (circleSprite == null)
            circleSprite = GenerateSdfRadialSprite("HdCircle", false);
        return circleSprite;
    }

    public static Sprite GetRingSprite()
    {
        if (ringSprite == null)
            ringSprite = GenerateSdfRadialSprite("HdRing", true);
        return ringSprite;
    }

    public static Sprite GetRoundedRectSprite(float cornerRadius = 24f)
    {
        int key = Mathf.RoundToInt(Mathf.Clamp(cornerRadius, 4f, 60f));
        if (roundedRectCache.TryGetValue(key, out Sprite cached) && cached != null)
            return cached;

        Sprite sprite = GenerateSdfRoundedRectSprite("HdRoundedRect_" + key, key);
        roundedRectCache[key] = sprite;
        return sprite;
    }

    private static Sprite GenerateSdfRadialSprite(string name, bool ringOnly)
    {
        const int size = 256;
        Texture2D texture = new Texture2D(size, size, TextureFormat.RGBA32, false);
        texture.name = name;
        texture.wrapMode = TextureWrapMode.Clamp;
        texture.filterMode = FilterMode.Bilinear;
        Vector2 center = new Vector2((size - 1) * 0.5f, (size - 1) * 0.5f);
        float outerRadius = size * 0.46f;
        float innerRadius = ringOnly ? size * 0.38f : 0f;
        float aa = 2.5f;

        Color[] colors = new Color[size * size];
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                float d = Vector2.Distance(new Vector2(x, y), center);
                float alpha;
                if (ringOnly)
                {
                    float outer = Mathf.Clamp01((outerRadius - d) / aa);
                    float inner = Mathf.Clamp01((d - innerRadius) / aa);
                    alpha = outer * inner;
                }
                else
                {
                    alpha = Mathf.Clamp01((outerRadius - d) / aa);
                }
                colors[y * size + x] = new Color(1f, 1f, 1f, alpha);
            }
        }
        texture.SetPixels(colors);
        texture.Apply();
        return Sprite.Create(texture, new Rect(0f, 0f, size, size), new Vector2(0.5f, 0.5f), 100f);
    }

    private static Sprite GenerateSdfRoundedRectSprite(string name, float cornerRadius)
    {
        const int size = 128;
        Texture2D texture = new Texture2D(size, size, TextureFormat.RGBA32, false);
        texture.name = name;
        texture.wrapMode = TextureWrapMode.Clamp;
        texture.filterMode = FilterMode.Bilinear;

        Vector2 halfSize = new Vector2(size * 0.5f, size * 0.5f);
        float r = Mathf.Clamp(cornerRadius, 4f, 60f);
        Vector2 innerBox = halfSize - new Vector2(r, r);
        float aa = 2f;

        Color[] colors = new Color[size * size];
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                Vector2 p = new Vector2(x - halfSize.x + 0.5f, y - halfSize.y + 0.5f);
                Vector2 d = new Vector2(Mathf.Abs(p.x), Mathf.Abs(p.y)) - innerBox;
                float dist = Mathf.Max(0f, Mathf.Max(d.x, d.y)) +
                             Mathf.Min(0f, Mathf.Max(d.x, d.y));
                if (d.x > 0f && d.y > 0f)
                    dist = d.magnitude;

                float alpha = Mathf.Clamp01((r - dist) / aa);
                colors[y * size + x] = new Color(1f, 1f, 1f, alpha);
            }
        }
        texture.SetPixels(colors);
        texture.Apply();

        int border = Mathf.Clamp(Mathf.RoundToInt(r + 2f), 4, size / 2 - 2);
        return Sprite.Create(
            texture,
            new Rect(0f, 0f, size, size),
            new Vector2(0.5f, 0.5f),
            100f,
            0,
            SpriteMeshType.FullRect,
            new Vector4(border, border, border, border));
    }
}
