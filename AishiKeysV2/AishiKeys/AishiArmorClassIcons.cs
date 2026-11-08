using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using AishiKeysPro;
using HarmonyLib;
using TMPro;
using UnityEngine;
using UnityEngine.TextCore;

namespace AishiKeys
{
    internal static class AishiArmorClassIcons
    {
        private const string ResourcePrefix = "Mod Types/icon_type_mod_armor_plate_";
        private const string AssetName = "AishiArmorClasses";
        private static readonly Type CacheType = typeof(ItemViewStats).Assembly.GetType("EFT.Utilities.ResourcesCache") ?? typeof(ItemViewStats).Assembly.GetType("CacheResourcesPopAbstractClass");
        private static readonly FieldInfo Storage = CacheType?.GetFields(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public).SingleOrDefault(f => f.FieldType == typeof(Dictionary<string, object>));
        private static readonly string[] RomanClasses = { "VII", "VIII", "IX", "X" };
        private static readonly Dictionary<int, int> TextIconIndexes = Enumerable.Range(7, 4).ToDictionary(value => TMP_TextUtilities.GetSimpleHashCode("armor_classes_" + value), value => value - 7);
        private static readonly Texture2D[] Textures = new Texture2D[4];
        private static readonly Sprite[] Sprites = new Sprite[4];
        private static TMP_SpriteAsset _textAsset;
        private static bool _warned;
        internal static void Enable()
        {
            TMP_Text.OnSpriteAssetRequest += ResolveTextAsset;
            var harmony = new Harmony("com.samc137.aishi.armor-class-vii");
            var inventoryMethod = AccessTools.Method(typeof(ItemViewStats), "SetArmorPlateIcon") ?? AccessTools.Method(typeof(ItemViewStats), "method_1");
            harmony.Patch(inventoryMethod, prefix: new HarmonyMethod(typeof(AishiArmorClassIcons), nameof(BeforeInventoryIcon)));
            harmony.Patch(AccessTools.Method(typeof(TMP_SpriteAsset), "SearchForSpriteByHashCode"), prefix: new HarmonyMethod(typeof(AishiArmorClassIcons), nameof(ResolveMissingClassIcon)));
            BeforeInventoryIcon();
        }

        private static void EnsureInventoryIcons()
        {
            for (int i = 0; i < RomanClasses.Length; i++)
            {
                if (Sprites[i] != null) continue;
                using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Aishi.ArmorClass" + RomanClasses[i] + ".png");
                if (stream == null)
                    throw new InvalidOperationException("Embedded class " + RomanClasses[i] + " sprite is missing.");
                using var bytes = new MemoryStream();
                stream.CopyTo(bytes);
                var texture = new Texture2D(2, 2, TextureFormat.RGBA32, false)
                {
                    name = AssetName + RomanClasses[i],
                    filterMode = FilterMode.Bilinear,
                    wrapMode = TextureWrapMode.Clamp,
                    hideFlags = HideFlags.HideAndDontSave
                };
                if (!ImageConversion.LoadImage(texture, bytes.ToArray(), false))
                    throw new InvalidOperationException("Cannot decode class " + RomanClasses[i] + " sprite.");
                Textures[i] = texture;
                Sprites[i] = Sprite.Create(texture, new Rect(0, 0, texture.width, texture.height), new Vector2(.5f, .5f), 100f);
                Sprites[i].name = "icon_type_mod_armor_plate_" + (i + 7);
                Sprites[i].hideFlags = HideFlags.HideAndDontSave;
            }

            var cache = Storage?.GetValue(null) as IDictionary<string, object>;
            if (cache == null)
                throw new InvalidOperationException("Native sprite cache was not found.");
            for (int i = 0; i < Sprites.Length; i++) cache[ResourcePrefix + (i + 7)] = Sprites[i];
        }

        private static void BeforeInventoryIcon()
        {
            try
            {
                EnsureInventoryIcons();
            }
            catch (Exception e)
            {
                Warn(e);
            }
        }

        private static TMP_SpriteAsset EnsureTextAsset()
        {
            if (_textAsset != null)
                return _textAsset;
            EnsureInventoryIcons();
            TMP_SpriteAsset native = null;
            TMP_SpriteCharacter vi = null;
            foreach (var asset in Resources.FindObjectsOfTypeAll<TMP_SpriteAsset>())
            {
                var index = asset.GetSpriteIndexFromName("armor_classes_6");
                if (index < 0)
                    continue;
                native = asset;
                vi = asset.spriteCharacterTable[index];
                break;
            }

            var shader = native?.material?.shader ?? Shader.Find("TextMeshPro/Sprite");
            if (shader == null)
                throw new InvalidOperationException("Native text sprite shader is not loaded.");
            var textAsset = ScriptableObject.CreateInstance<TMP_SpriteAsset>();
            textAsset.name = AssetName;
            textAsset.hashCode = TMP_TextUtilities.GetSimpleHashCode(AssetName);
            textAsset.hideFlags = HideFlags.HideAndDontSave;
            AccessTools.Field(typeof(TMP_SpriteAsset), "m_Version").SetValue(textAsset, "1.1.0");
            if (native != null)
                AccessTools.Field(typeof(TMP_SpriteAsset), "m_FaceInfo").SetValue(textAsset, native.faceInfo);
            int width = Textures[0].width, height = Textures[0].height;
            var atlas = new Texture2D(width * Textures.Length, height, TextureFormat.RGBA32, false)
            {
                name = AssetName + " Atlas",
                filterMode = FilterMode.Bilinear,
                wrapMode = TextureWrapMode.Clamp,
                hideFlags = HideFlags.HideAndDontSave
            };
            for (int i = 0; i < Textures.Length; i++) atlas.SetPixels32(i * width, 0, width, height, Textures[i].GetPixels32());
            atlas.Apply(false, false);
            textAsset.spriteSheet = atlas;
            textAsset.material = native?.material != null ? new Material(native.material) : new Material(shader);
            textAsset.material.name = AssetName + " Material";
            textAsset.material.mainTexture = atlas;
            textAsset.material.hideFlags = HideFlags.HideAndDontSave;
            var metrics = vi?.glyph?.metrics ?? new GlyphMetrics(18, 18, 0, 15, 18);
            for (int i = 0; i < Sprites.Length; i++)
            {
                var glyph = new TMP_SpriteGlyph((uint)i, metrics, new GlyphRect(i * width, 0, width, height), vi?.glyph?.scale ?? 1f, 0, Sprites[i]);
                var character = new TMP_SpriteCharacter((uint)(0xE007 + i), textAsset, glyph)
                {
                    name = "armor_classes_" + (i + 7),
                    scale = vi?.scale ?? 1f
                };
                textAsset.spriteGlyphTable.Add(glyph);
                textAsset.spriteCharacterTable.Add(character);
            }
            textAsset.fallbackSpriteAssets = new List<TMP_SpriteAsset>();
            textAsset.UpdateLookupTables();
            _textAsset = textAsset;
            return _textAsset;
        }

        private static TMP_SpriteAsset ResolveTextAsset(int hash, string name)
        {
            if (name != AssetName)
                return null;
            try
            {
                return EnsureTextAsset();
            }
            catch (Exception e)
            {
                Warn(e);
                return null;
            }
        }

        private static bool ResolveMissingClassIcon(TMP_SpriteAsset __0, int __1, ref int __3, ref TMP_SpriteAsset __result)
        {
            if (!TextIconIndexes.TryGetValue(__1, out int index) || (__0 != null && __0.GetSpriteIndexFromName("armor_classes_" + (index + 7)) >= 0))
                return true;
            try
            {
                __result = EnsureTextAsset();
                __3 = index;
                return false;
            }
            catch (Exception e)
            {
                Warn(e);
            }

            return true;
        }

        private static void Warn(Exception e)
        {
            if (_warned)
                return;
            _warned = true;
            AishiKeysMod.Logger?.LogWarning("Aishi armor class icons: " + e.Message);
        }
    }
}
