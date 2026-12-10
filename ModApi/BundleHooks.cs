using System;
using System.Collections.Generic;
using System.Linq;
using EM.Content;
using EM.Core;
using EM.Engine.Rendering;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace Sanctuary.ModApi
{
    /// The game hooks behind <see cref="Bundles"/>. Each is applied on its
    /// own, so a game update that moves one costs that feature, logged.
    internal static class BundleHooks
    {
        internal static void Apply(Harmony h)
        {
            try
            {
                h.Patch(AccessTools.Method(typeof(AssetBundleLoader), nameof(AssetBundleLoader.GetModBundleFolders)),
                    postfix: new HarmonyMethod(typeof(BundleHooks), nameof(FoldersPostfix)));
            }
            catch (Exception e)
            {
                ModApiPlugin.Log.LogWarning($"Mod bundle folders hook failed, so gameplay mods' Gamedata art is missing: {e.Message}");
            }
            try
            {
                var register = AccessTools.Method(typeof(TxRenderGroupSystem), nameof(TxRenderGroupSystem.AddRenderGroup),
                    new[] { typeof(AssetID), typeof(AssetID), typeof(Mesh), typeof(Material),
                            typeof(UnityEngine.Rendering.ShadowCastingMode), typeof(bool) });
                if (register == null) throw new MissingMethodException("TxRenderGroupSystem.AddRenderGroup");
                h.Patch(register, prefix: new HarmonyMethod(typeof(BundleHooks), nameof(RegisterPrefix)));
            }
            catch (Exception e)
            {
                ModApiPlugin.Log.LogWarning($"Unit material hook failed, so converted units' placeholder materials stay as built: {e.Message}");
            }
        }

        /// Both the match's loading (LoadMatch) and the lobby's Lua hash
        /// (FilesCache.ComputeLuaHash) ask for the list, so the picked mods'
        /// bundles are loaded and counted together.
        private static void FoldersPostfix(List<string> __result)
        {
            try
            {
                if (__result == null || Overlay.Applied.Count == 0) return;
                __result.AddRange(Bundles.ForApplied(__result));
            }
            catch (Exception e)
            {
                Bundles.WarnOnce($"Adding mods' bundle folders: {e.Message}");
            }
        }

        // ---- converted units' materials ----------------------------------------

        /// A bundle built outside the game's own project can't carry the
        /// game's unit shader. Units converted with Sanctuary Studio's
        /// converter use a placeholder shader instead and keep the material's
        /// settings in &lt;unit&gt;_material.json beside its &lt;unit&gt;_lod0.mat. Just
        /// before the engine registers such a material (assets that load on
        /// demand included), it gets the game's RTS/Unit shader, a stock
        /// unit material's settings, its own three textures and the json's
        /// settings. (After Killercat4444's Dycom port.)
        internal const string PlaceholderShader = "SanctuaryStudio/NativeUnitPlaceholder";
        private const string UnitShader = "RTS/Unit";
        private const string LodSuffix = "_lod0.mat";
        private static readonly string[] TextureSlots = { "_MainTex", "_NormalMap", "_MaskMap" };
        private static readonly string[] StockMaterials =
        {
            "units/ucl0000/lod0/ucl0000_lod0.mat",
            "units/uel0000/lod0/uel0000_lod0.mat",
            "units/ugl0000/lod0/ugl0000_lod0.mat",
        };

        // Materials already looked at, by instance id, and what each is drawn
        // with (null: as it is). A material is registered once per mesh and
        // shadow mode that uses it.
        private static readonly Dictionary<int, Material> Seen = new Dictionary<int, Material>();
        private static bool _off;

        private static void RegisterPrefix(AssetID __1, ref Material __3)
        {
            if (_off) return;
            try
            {
                var material = __3;
                if (material == null) return;
                var id = material.GetInstanceID();
                if (Seen.TryGetValue(id, out var drawn))
                {
                    if (drawn != null) __3 = drawn;
                    return;
                }
                var shader = material.shader;
                Seen[id] = null;
                if (shader == null || shader.name != PlaceholderShader) return;
                var result = Rebind(material, __1);
                Seen[id] = result;
                __3 = result;
            }
            catch (Exception e)
            {
                // A game update that moved a member this needs throws here
                // on every registration: log it once and stop.
                _off = true;
                ModApiPlugin.Log.LogWarning($"Converted unit materials are off: {e.Message}");
            }
        }

        private static Material Rebind(Material authored, AssetID materialId)
        {
            var path = AssetBundleLoader.clientAssets.GetPath(materialId) ?? authored.name;
            var stock = StockMaterials.Select(p => AssetBundleLoader.Load<Material>(p))
                .FirstOrDefault(m => m != null && m.shader != null && m.shader.name == UnitShader);
            if (stock == null)
            {
                Bundles.WarnOnce($"Converted unit material {path}: no stock {UnitShader} material to borrow the shader from; left as built.");
                return authored;
            }
            if (TextureSlots.Any(slot => !stock.HasProperty(slot) || !authored.HasProperty(slot) || authored.GetTexture(slot) == null))
            {
                Bundles.WarnOnce($"Converted unit material {path} lacks one of {string.Join(", ", TextureSlots)}; the unit draws with a stock unit's material.");
                return stock;
            }

            JObject spec = null;
            if (path.EndsWith(LodSuffix, StringComparison.OrdinalIgnoreCase))
            {
                var recipe = AssetBundleLoader.Load<TextAsset>(path.Substring(0, path.Length - LodSuffix.Length) + "_material.json");
                try { if (recipe != null) spec = JObject.Parse(recipe.text); }
                catch (Exception e) { Bundles.WarnOnce($"Converted unit material {path}: its _material.json doesn't read ({e.Message})."); }
            }
            if (spec == null) Bundles.WarnOnce($"Converted unit material {path} has no _material.json beside it; it uses a stock unit's settings.");

            var textures = TextureSlots.Select(authored.GetTexture).ToArray();
            var scales = TextureSlots.Select(authored.GetTextureScale).ToArray();
            var offsets = TextureSlots.Select(authored.GetTextureOffset).ToArray();
            authored.shader = stock.shader;
            authored.CopyPropertiesFromMaterial(stock);
            for (var i = 0; i < TextureSlots.Length; i++)
            {
                authored.SetTexture(TextureSlots[i], textures[i]);
                authored.SetTextureScale(TextureSlots[i], scales[i]);
                authored.SetTextureOffset(TextureSlots[i], offsets[i]);
            }
            if (spec != null) ApplySettings(authored, spec);
            ModApiPlugin.Log.LogDebug($"Converted unit material {path}: now {UnitShader}.");
            return authored;
        }

        /// The converter's _material.json, as Unity's JsonUtility writes it:
        /// { renderQueue, keywords: [..], floats: [{key, value}],
        ///   colors: [{key, value: {r,g,b,a}}], vectors: [{key, value: {x,y,z,w}}] }.
        private static void ApplySettings(Material m, JObject spec)
        {
            var queue = (int?)spec["renderQueue"] ?? 0;
            if (queue > 0) m.renderQueue = queue;
            foreach (var (key, v) in Entries(spec, "floats"))
                if (v.Type == JTokenType.Float || v.Type == JTokenType.Integer) m.SetFloat(key, (float)v);
            foreach (var (key, v) in Entries(spec, "colors"))
                m.SetColor(key, new Color(F(v, "r"), F(v, "g"), F(v, "b"), F(v, "a")));
            foreach (var (key, v) in Entries(spec, "vectors"))
                m.SetVector(key, new Vector4(F(v, "x"), F(v, "y"), F(v, "z"), F(v, "w")));
            if (spec["keywords"] is JArray keywords)
                foreach (var k in keywords.Where(k => k.Type == JTokenType.String).Select(k => (string)k))
                    if (k.Length > 0) m.EnableKeyword(k);

            IEnumerable<(string, JToken)> Entries(JObject o, string list) =>
                (o[list] as JArray ?? new JArray()).OfType<JObject>()
                    .Select(e => ((string)e["key"], e["value"]))
                    .Where(e => !string.IsNullOrEmpty(e.Item1) && e.Item2 != null && m.HasProperty(e.Item1));
        }

        private static float F(JToken o, string key)
        {
            var t = o?[key];
            return t != null && (t.Type == JTokenType.Float || t.Type == JTokenType.Integer) ? (float)t : 0f;
        }

        /// Matches a match ending: the materials go with their bundles.
        internal static void Forget() => Seen.Clear();
    }
}
