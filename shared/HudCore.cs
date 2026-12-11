using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace SanctuaryHud
{
    // Shared plumbing for the Sanctuary UI mods: the economy snapshot (which
    // doubles as the in-match signal), the ECS idle/commander poll, the Lua
    // bridge for selection and camera moves, and the IMGUI styles.
    //
    // This file is compiled INTO each mod that needs it (via a Compile include
    // of shared\**), so every mod DLL is fully standalone and distributable on
    // its own. Each assembly therefore has its own copy of this state: the
    // frame-stamped SharedTick dedupes within an assembly (a mod calling it
    // from several components), while two mods running side by side each feed
    // their own copy — slightly redundant, deliberately independent.
    //
    // Plugins that use it add `using static SanctuaryHud.HudCore;` so the
    // member names read the same as when this lived inside the HUD plugin.
    internal static class HudCore
    {
        internal static BepInEx.Logging.ManualLogSource _log;

        // ---- economy snapshot, written by the Harmony postfix ----
        internal static readonly object _ecoLock = new object();
        internal static Dictionary<string, float> _eco;
        private static FieldInfo[] _ecoFields;

        // ---- idle-builder polling ----
        internal static int _idleCount;
        internal static string _pollStatus = "starting";
        private static float _pollAccum = ScanPhase();

        /// Where in each second this copy of the core runs its scan. Every mod
        /// that compiles this file has its own copy, and they all see a match
        /// start on the same frame, so without this their scans would all
        /// land on one frame each second. Each copy takes the next slot from
        /// a counter kept on the AppDomain, which every mod shares.
        private static float ScanPhase()
        {
            try
            {
                const string key = "SanctuaryMods.ScanSlot";
                var domain = AppDomain.CurrentDomain;
                var slot = domain.GetData(key) is int n ? n : 0;
                domain.SetData(key, slot + 1);
                return slot * 0.37f % 1f;
            }
            catch
            {
                return 0f;
            }
        }

        /// One row per tech tier, plus the unit ids behind it for selection.
        internal class IdleGroup
        {
            public string Label;
            public int Tier;
            /// Factory rows only: an index into FactoryDomains.
            public int Domain;
            /// Units in this row. Counted even when the id lookup fails (in
            /// which case the row shows but can't select).
            public int Count;
            public readonly List<int> UnitIds = new List<int>();
            /// This row's build-menu art, as an AssetID index (0 = none).
            /// See ResolveSprite; filled from the Lua template data.
            public uint IconId;
            /// The plate the game draws behind that art, coloured by where
            /// the unit goes (land, water, both); 0 = none.
            public uint PlateId;
        }

        internal static readonly object _groupLock = new object();
        internal static List<IdleGroup> _idleGroups = new List<IdleGroup>();

        // ---- idle factories (for the IdleEngineers mod) ----
        // Off unless the mod switches it on, so other assemblies' copies of
        // this file never collect factory ids in their army sweep.
        internal static bool _trackIdleFactories = false;
        /// Ordered by domain (land, air, naval), then tier.
        internal static List<IdleGroup> _idleFactoryGroups = new List<IdleGroup>();
        internal static int _idleFactoryCount;
        /// Headings by IdleGroup.Domain, in the order the rows are sorted.
        internal static readonly string[] FactoryDomains = { "", "LAND", "AIR", "NAVAL" };

        // ---- alloy structures, by tier (for the EcoManager mod) ----
        // Extractors are `structure1_t{1,2,3}_alloy` in the icon registry,
        // identically across all three factions. The Tier-3 Alloy Furnace
        // (ues3603/ucs3603/ugs3603, tagged ALLOYS_PRODUCTION rather than
        // ALLOYS_EXTRACTION) carries that same strategic icon, and nothing on
        // the render entity distinguishes the two — so the T3 row counts both.
        // Rows are labelled by tier rather than "extractor" for that reason.
        internal static List<IdleGroup> _alloyGroups = new List<IdleGroup>();
        /// The subset currently upgrading, same tier keys.
        internal static List<IdleGroup> _alloyUpgradingGroups = new List<IdleGroup>();
        internal static int _alloyCount;

        // ---- commander ----
        // "bot2_t1_direct" is the commander icon for all three factions and is
        // used by nothing else, so icon + own army colour pins ours exactly.
        private const string CommanderIconSuffix = "bot2_t1_direct";
        internal static int _commanderLocalIndex = -1;
        internal static int _commanderIconIndex = -1;
        internal static float _commanderHealth;
        internal static float _commanderMaxHealth;

        // Strategic icons are packed into one atlas at load time (the source
        // .dds files are unloaded), so drawing the real icon means sampling
        // the atlas with the icon's own rect.
        internal static Texture _iconAtlas;
        internal static List<Rect> _iconUvRects;
        private static bool _loggedAtlasWait;

        // ---- unit sprites (the build menu's own art) ----------------------
        //
        // Distinct from the strategic icon atlas above. Those are the map
        // symbols; these are the per-template `.sansprite` assets the build and
        // selection panels draw, loaded through the game's own pipeline into a
        // registry keyed by AssetID. SanctuaryUI.Utils.TryGetLoadedSprite is
        // the public way in, and EM.Core.AssetID is a struct wrapping exactly
        // the uint that Lua reports as `general.foregroundIconID.index` (or
        // `backgroundIconID` for the land/air/water plate behind it).

        private static MethodInfo _tryGetSprite;
        private static Type _assetIdType;
        private static bool _spriteBridgeTried;
        private static readonly Dictionary<uint, Sprite> _spriteCache = new Dictionary<uint, Sprite>();
        /// Ids the registry did not have. It only holds what the game has
        /// already loaded, so a miss early in a match must not be permanent:
        /// the ECS poll clears this once a second, which lets late art in
        /// while sparing a reflected call per row per frame.
        private static readonly HashSet<uint> _spriteMisses = new HashSet<uint>();
        /// Misses per id this match. Since game build 26880003 the sprites
        /// come out of AssetBundles synchronously, so an id that keeps missing
        /// is broken art (ues2101's, in 26888717), and every try makes the
        /// game log an error to Player.log: give up after a few.
        private static readonly Dictionary<uint, int> _spriteMissCount = new Dictionary<uint, int>();
        private const int MaxSpriteTries = 5;
        /// Misses already logged, so each id is reported once a match.
        private static readonly HashSet<uint> _spriteMissReported = new HashSet<uint>();

        private static void ResolveSpriteBridge()
        {
            if (_spriteBridgeTried) return;
            _spriteBridgeTried = true;
            try
            {
                _assetIdType = TypeIndex.ByFullName("EM.Core.AssetID");
                _tryGetSprite = TypeIndex.ByFullName("SanctuaryUI.Utils")
                    ?.GetMethod("TryGetLoadedSprite", BindingFlags.Public | BindingFlags.Static);
                if (_tryGetSprite == null || _assetIdType == null)
                    _log?.LogWarning("Unit sprite lookup unavailable; callers fall back to text.");
            }
            catch (Exception e)
            {
                _log?.LogWarning($"Unit sprite lookup failed to resolve ({e.Message}).");
            }
        }

        /// Each match reloads the sprites through Engine.LoadSprite, so last
        /// match's AssetIDs are not safe to assume still valid.
        internal static void ClearSpriteCache()
        {
            _spriteCache.Clear();
            _spriteMisses.Clear();
            _spriteMissCount.Clear();
            _spriteMissReported.Clear();
        }

        /// Lets missed sprites be tried again, except ids that have missed
        /// MaxSpriteTries times this match.
        private static void RetrySpriteMisses()
        {
            _spriteMisses.RemoveWhere(id => !_spriteMissCount.TryGetValue(id, out var n) || n < MaxSpriteTries);
        }

        /// The game's own sprite for an AssetID index, or null while the game
        /// has not loaded it (or when the bridge is missing entirely).
        internal static Sprite ResolveSprite(uint index)
        {
            if (index == 0) return null;
            if (_spriteCache.TryGetValue(index, out var cached)) return cached;
            if (_spriteMisses.Contains(index)) return null;

            ResolveSpriteBridge();
            Sprite sprite = null;
            if (_tryGetSprite != null && _assetIdType != null)
            {
                try
                {
                    var args = new[] { Activator.CreateInstance(_assetIdType, index), null };
                    if (_tryGetSprite.Invoke(null, args) is bool ok && ok) sprite = args[1] as Sprite;
                }
                catch { /* one bad id must not take the caller down */ }
            }

            if (sprite != null)
            {
                _spriteCache[index] = sprite;
            }
            else
            {
                _spriteMisses.Add(index);
                var misses = (_spriteMissCount.TryGetValue(index, out var n) ? n : 0) + 1;
                _spriteMissCount[index] = misses;
                if (misses == MaxSpriteTries)
                    _log?.LogInfo($"Build-menu art {index}: still missing after {misses} tries; not asking again this match.");
                // An id the registry has never heard of and one whose art has
                // not loaded yet look the same on screen; only the log can
                // tell them apart.
                if (_tryGetSprite != null && _spriteMissReported.Add(index))
                    _log?.LogInfo($"Build-menu art {index}: not in the loaded sprite registry (yet).");
            }
            return sprite;
        }

        /// Whether art for this id can be drawn right now. Panels ask so every
        /// row shares one indent, rather than rows jumping as their art loads.
        internal static bool HasSprite(uint index) => ResolveSprite(index) != null;

        /// The sprite itself, for a uGUI Image; null when it isn't loaded.
        internal static Sprite SpriteFor(uint index) => ResolveSprite(index);

        private static readonly int IconAtlasId = Shader.PropertyToID("_StrategicIconAtlas");

        private static void ResolveIconAtlas()
        {
            try
            {
                if (_iconLoaderType == null) return;
                _iconAtlas = Shader.GetGlobalTexture(IconAtlasId);
                if (_iconAtlas == null)
                {
                    if (!_loggedAtlasWait)
                    {
                        _loggedAtlasWait = true;
                        _log.LogInfo("Strategic icon atlas not bound yet; will keep retrying each poll.");
                    }
                    return;
                }

                var rectsMember = _iconLoaderType.GetField("iconRects", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null)
                    as System.Collections.IEnumerable;
                if (rectsMember == null) return;

                // IconRect.rect is a float4 of atlas *pixels*; convert to UVs.
                var uvs = new List<Rect>();
                float aw = _iconAtlas.width, ah = _iconAtlas.height;
                foreach (var entry in rectsMember)
                {
                    var f4 = entry.GetType().GetField("rect", BindingFlags.Public | BindingFlags.Instance)?.GetValue(entry);
                    if (f4 == null) { uvs.Add(new Rect(0, 0, 1, 1)); continue; }
                    var t = f4.GetType();
                    float px = Convert.ToSingle(t.GetField("x").GetValue(f4));
                    float py = Convert.ToSingle(t.GetField("y").GetValue(f4));
                    float pw = Convert.ToSingle(t.GetField("z").GetValue(f4));
                    float ph = Convert.ToSingle(t.GetField("w").GetValue(f4));
                    // The atlas is built by Texture2D.PackTextures from
                    // imported textures, so it is already bottom-up like any
                    // Unity texture: sample it as is.
                    uvs.Add(new Rect(px / aw, py / ah, pw / aw, ph / ah));
                }
                _iconUvRects = uvs;
                _log.LogInfo($"Strategic icon atlas: {_iconAtlas.width}x{_iconAtlas.height}, {uvs.Count} rects.");
            }
            catch (Exception e)
            {
                if (!_loggedAtlasWait)
                {
                    _loggedAtlasWait = true;
                    _log.LogWarning($"Icon atlas unavailable ({e.Message}); commander icon falls back to a glyph.");
                }
            }
        }

        // The game's own selection system also sees our click (IMGUI doesn't
        // block it) and clears the selection when it lands on open ground. So
        // queue the selection and apply it a couple of frames after the mouse
        // is released, once the game has finished processing the click.
        internal static List<int> _pendingSelection;
        internal static bool _pendingCommander;
        internal static int _applyOnFrame = -1;

        /// Bound by the HUD plugin (which owns the commander widget); other
        /// assemblies' copies stay null and fall back to the default factor.
        internal static ConfigEntry<float> _cfgCommanderZoom = null;

        // ---- economy capture ----------------------------------------------

        // Harmony-parameterised: several mods need the economy stream (it is
        // also the in-match signal), and each must survive the others being
        // unloaded. Double-patching is harmless — the postfix just rewrites
        // the same snapshot — and each mod unpatches only its own instance.
        internal static void ApplyEconomyPatch(Harmony harmony)
        {
            var types = TypeIndex.All.Where(t => t.Name == "EconomyPanelUI").ToList();

            var postfix = new HarmonyMethod(typeof(HudCore), nameof(EconomyValuesPostfix));
            var patched = 0;

            foreach (var type in types)
            {
                foreach (var method in type
                             .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static)
                             .Where(m => !m.IsAbstract && !m.ContainsGenericParameters)
                             .Where(m => m.GetParameters().Any(p => p.ParameterType.Name.Contains("UIEconomyValues"))))
                {
                    harmony.Patch(method, postfix: postfix);
                    patched++;
                }
            }
            _log?.LogInfo($"Economy hook: patched {patched} method(s).");
        }

        private static float[] _ecoValues;

        internal static void EconomyValuesPostfix(object __instance, object[] __args)
        {
            object box = null;
            if (__args != null)
            {
                foreach (var arg in __args)
                {
                    if (arg != null && arg.GetType().Name.Contains("UIEconomyValues"))
                    {
                        box = arg;
                        break;
                    }
                }
            }
            if (box == null) return;

            _ecoFields ??= box.GetType().GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            _ecoValues ??= new float[_ecoFields.Length];

            // The patch lands on both SetAlloyValues and SetEnergyValues,
            // which the game calls back to back with the same struct, so
            // every Lua update arrives here twice. Count it once, so a
            // consumer smoothing per update runs at the real data rate, and
            // only make a new snapshot (consumers keep the old one) when a
            // value moved.
            var changed = false;
            for (var i = 0; i < _ecoFields.Length; i++)
            {
                var v = _ecoFields[i].GetValue(box);
                var f = v is IConvertible c ? Convert.ToSingle(c, CultureInfo.InvariantCulture) : 0f;
                if (f != _ecoValues[i]) changed = true;
                _ecoValues[i] = f;
            }
            lock (_ecoLock)
            {
                if (changed || _eco == null)
                {
                    var snapshot = new Dictionary<string, float>(_ecoFields.Length);
                    for (var i = 0; i < _ecoFields.Length; i++) snapshot[_ecoFields[i].Name] = _ecoValues[i];
                    _ecoSequence++;
                    _eco = snapshot;
                }
            }
            if (__instance is Component panel) _ecoPanel = panel;
            // The host streams economy continuously during a match and never
            // outside one, so this doubles as the "am I in a game?" signal.
            _lastEcoRealtime = Time.realtimeSinceStartup;
        }

        private static float _lastEcoRealtime = -999f;

        /// Bumps whenever the economy snapshot changes, so a consumer can
        /// tell "first data of a match" and "new data" from a re-read. It
        /// does not tick on every update: a steady economy sends identical
        /// snapshots ten times a second, so never step a filter on this.
        internal static int _ecoSequence;

        /// The game's own EconomyPanelUI, caught from the postfix. Its
        /// visibility is the game's idea of "in a match", which unlike the
        /// stream itself survives a pause of any length. Also what the HUD
        /// hides when asked to replace the built-in readouts.
        internal static Component _ecoPanel;
        private static PropertyInfo _ecoPanelVisible;
        private static bool _ecoPanelVisibleResolved;

        private static bool EcoPanelVisible()
        {
            var panel = _ecoPanel;
            if (panel == null) return false;   // Unity null: destroyed with the scene
            try
            {
                if (!_ecoPanelVisibleResolved)
                {
                    _ecoPanelVisibleResolved = true;
                    _ecoPanelVisible = panel.GetType().GetProperty("IsVisible", BindingFlags.Public | BindingFlags.Instance);
                }
                if (_ecoPanelVisible == null) return false;
                return panel.gameObject.activeInHierarchy && _ecoPanelVisible.GetValue(panel) is bool b && b;
            }
            catch { return false; }
        }

        /// True while the game is in a match. The economy stream is the
        /// primary signal, with a grace period for loading hitches; the
        /// game's economy panel staying visible carries it through a pause,
        /// where the stream stops for as long as the pause lasts (the HUD
        /// used to drop out five seconds into every pause while the game's
        /// own readouts stayed put). Lua hides that panel when the match
        /// ends, and the scene change destroys it.
        internal static bool InMatch =>
            Time.realtimeSinceStartup - _lastEcoRealtime < 5f ||
            (Time.realtimeSinceStartup - _lastEcoRealtime < 3600f && EcoPanelVisible());

        /// True while the host's economy stream has gone quiet mid-match,
        /// which is what a pause looks like from here: the postfix fires
        /// every tick otherwise, identical values or not. Anything that
        /// measures progress against real time should freeze while this is
        /// set rather than read the silence as a stall.
        internal static bool Paused => InMatch && Time.realtimeSinceStartup - _lastEcoRealtime > 0.75f;

        // ---- idle-builder polling (the game's own entity worlds) ----------
        //
        // Since 0.0.1.21 the game runs its own entity engine (EM.Entities)
        // instead of Unity.Entities. Strategic icons live on the client's
        // rendering world, one IconEntityElementComponent buffer per unit,
        // on the entity whose LocalID is the unit's `localId` in Lua.

        private static int _idleImageIndex = -1;
        private static int _upgradeImageIndex = -1;
        private static bool _loggedUpgradeIndexWait;
        private static bool _ecsResolved;
        private static bool _ecsResolveFailed;
        private static float _nextResolveRetry;
        private static bool _loggedResolveFail;
        private static bool _loggedIdleIndexWait;
        // Cached for the late-resolve retries (see PollIdleBuilders).
        private static Type _iconLoaderType;

        // ---- ownership ----
        // Render entities carry no army id. The client's Lua does know: the
        // army sweep (RefreshArmyLookups) lists every unit of the focused
        // army by LocalID, and that set is the ownership test. The lobby
        // colours below are only for tinting when Lua can't say.
        private static Vector4[] _armyColours;
        private static MethodInfo _getClientIdMi;
        private static Type _lobbyInfoType;
        /// Our army's colour, for tinting the commander icon like the game does.
        internal static Color? _ownArmyColourUi;

        private static void ResolveOwnership()
        {
            // ownClientID lives in a Burst SharedStatic, but the Lua-facing
            // getter is a plain managed method we can just call.
            _getClientIdMi = TypeIndex.ByFullName("EM.Lua.Client.ClientLuaInterface")
                ?.GetMethod("GetClientID", BindingFlags.Public | BindingFlags.Static);
            _lobbyInfoType = TypeIndex.ByName("LobbyInformationManaged");

            // engine\lua since game build 26880003, engine\LJ\lua before.
            var colorsPath = System.IO.Path.Combine(Paths.GameRootPath, "lua", "common", "colors.lua");
            if (!System.IO.File.Exists(colorsPath))
                colorsPath = System.IO.Path.Combine(Paths.GameRootPath, "LJ", "lua", "common", "colors.lua");
            _armyColours = ParseArmyColours(colorsPath);
            _log.LogInfo($"Ownership filter: {_armyColours?.Length ?? 0} army colours, GetClientID {(_getClientIdMi != null ? "found" : "missing")}, lobbyInfo {(_lobbyInfoType != null ? "found" : "missing")}.");
        }

        /// A Lua numeric literal, or a division of two (`216/255`).
        private static float LuaNumber(string s)
        {
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            var slash = s.IndexOf('/');
            if (slash < 0) return float.Parse(s.Trim(), inv);
            var a = float.Parse(s.Substring(0, slash).Trim(), inv);
            var b = float.Parse(s.Substring(slash + 1).Trim(), inv);
            return b == 0f ? 0f : a / b;
        }

        private static Vector4[] ParseArmyColours(string path)
        {
            try
            {
                var text = System.IO.File.ReadAllText(path);
                var colours = new Dictionary<string, Vector4>();
                foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(
                             text, "\\[\"(\\w+)\"\\]\\s*=\\s*EngineClasses\\.float4\\(([^)]+)\\)"))
                {
                    // Components are literals or, since the 2026-09-04 update,
                    // byte fractions such as `216/255`.
                    var parts = m.Groups[2].Value.Split(',').Select(LuaNumber).ToArray();
                    if (parts.Length >= 3) colours[m.Groups[1].Value] = new Vector4(parts[0], parts[1], parts[2], parts.Length > 3 ? parts[3] : 1f);
                }

                var armyBlock = System.Text.RegularExpressions.Regex.Match(text, "ArmyColors\\s*=\\s*\\{([^}]+)\\}");
                if (!armyBlock.Success) return null;
                var list = new List<Vector4>();
                foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(armyBlock.Groups[1].Value, "Colors\\.(\\w+)"))
                {
                    if (colours.TryGetValue(m.Groups[1].Value, out var c)) list.Add(c);
                }
                return list.Count > 0 ? list.ToArray() : null;
            }
            catch (Exception e)
            {
                _log.LogWarning($"Army colour parse failed: {e.Message}");
                return null;
            }
        }

        /// The authoritative ownership signal: the client marks exactly one
        /// army as focused (the one you are playing), and that army object
        /// carries the very colour the renderer tints its units with. Army
        /// colours are assigned by registration-order `colorId`, NOT by lobby
        /// armyID, so deriving the colour from the lobby can land on another
        /// player's colour — which is how enemy engineers leaked into the
        /// idle list. Ask the game instead of inferring.
        private static Vector4? FocusedArmyColourFromLua()
        {
            // Guards the read-back below too: it goes straight into LuaJIT
            // with the same null-able state handle that RunLua checks.
            if (!LuaReady) return null;
            try
            {
                // Exactly one focused army is a player; a replay's all-armies
                // view marks every army focused, and an observer with no seat
                // has none. Neither owns anything, so neither gets a colour,
                // and everything downstream (idle rows, commander, alerts)
                // stays quiet rather than reporting for both sides.
                RunLua(
                    "__SdbOwn = '' " +
                    "local own, n = nil, 0 " +
                    "for id, a in pairs(Armies or {}) do " +
                    "  if a.focused and not a.civilian then n = n + 1 own = a end " +
                    "end " +
                    "if n == 1 and own.color then " +
                    "  __SdbOwn = string.format('%f,%f,%f', own.color.x, own.color.y, own.color.z) " +
                    "end");

                var raw = GetLuaGlobal("__SdbOwn");
                // The client answered (possibly "nobody"): that answer stands,
                // and the lobby-derived guess below must not overrule it.
                _luaOwnerAnswered = raw != null;
                if (string.IsNullOrEmpty(raw)) return null;

                var parts = raw.Split(',');
                if (parts.Length < 3) return null;
                var ci = System.Globalization.CultureInfo.InvariantCulture;
                var colour = new Vector4(
                    float.Parse(parts[0], ci), float.Parse(parts[1], ci), float.Parse(parts[2], ci), 1f);

                if (!_loggedOwnColour)
                {
                    _loggedOwnColour = true;
                    _log.LogInfo(FormattableString.Invariant($"Ownership: focused army colour {colour.x:0.###},{colour.y:0.###},{colour.z:0.###} (from client Lua)."));
                }

                var lift = Mathf.Max(0.35f, Mathf.Max(colour.x, Mathf.Max(colour.y, colour.z)));
                var normalised = new Color(colour.x / lift, colour.y / lift, colour.z / lift, 1f);
                _ownArmyColourUi = Color.Lerp(normalised, Color.white, 0.7f);
                return colour;
            }
            catch (Exception e)
            {
                if (!_loggedOwnColour)
                {
                    _loggedOwnColour = true;
                    _log.LogWarning($"Could not read focused army colour from Lua: {e.Message}");
                }
                return null;
            }
        }

        private static bool _loggedOwnColour;
        private static bool _luaOwnerAnswered;

        private static Vector4? LocalArmyColour()
        {
            // Prefer the game's own answer; the lobby-derived guess is only a
            // fallback for when the Lua bridge isn't available. When the
            // client did answer and named nobody (an observer, or a replay's
            // all-armies view) that is final: the lobby would otherwise hand
            // back the recording player's seat and alert for them.
            var fromLua = FocusedArmyColourFromLua();
            if (fromLua != null) return fromLua;
            if (_luaOwnerAnswered) return null;

            try
            {
                if (_armyColours == null || _getClientIdMi == null || _lobbyInfoType == null) return null;

                var ownClientId = Convert.ToInt32(_getClientIdMi.Invoke(null, null));
                if (ownClientId == 254) return null; // UnknownClientID

                var lobby = (object)_lobbyInfoType.GetField("currentLobbyInformation", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null)
                    ?? _lobbyInfoType.GetProperty("currentLobbyInformation", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null);
                var players = lobby?.GetType().GetField("playersInformation")?.GetValue(lobby) as System.Collections.IEnumerable;
                if (players == null) return null;

                foreach (var p in players)
                {
                    var t = p.GetType();
                    if (Convert.ToInt32(t.GetField("clientID").GetValue(p)) == ownClientId)
                    {
                        var armyId = Convert.ToInt32(t.GetField("armyID").GetValue(p));
                        if (armyId >= 1 && armyId <= _armyColours.Length)
                        {
                            var c = _armyColours[armyId - 1];
                            // Team colours are dark by design — normalise, then
                            // pull most of the way to white so the icon reads
                            // clearly against the dark panel.
                            var lift = Mathf.Max(0.35f, Mathf.Max(c.x, Mathf.Max(c.y, c.z)));
                            var normalised = new Color(c.x / lift, c.y / lift, c.z / lift, 1f);
                            _ownArmyColourUi = Color.Lerp(normalised, Color.white, 0.7f);
                            return c;
                        }
                    }
                }
            }
            catch
            {
                // fall through to unfiltered counting
            }
            return null;
        }

        /// Whether the unit with this LocalID index is one of ours, by the
        /// army sweep. Fails closed: no answer from Lua, nothing is ours.
        private static bool OwnsUnit(int localIndex) => _ownIdsValid && _ownLocalIds.Contains(localIndex);

        // The strategic icon (slot 0) image name encodes the unit's tier and
        // role, e.g. "bot1_t2_engineer_normal" — so the icon registry gives us
        // a tech breakdown without touching unit templates.
        private static Dictionary<int, string> _iconNamesByIndex;

        private static string IconName(int registryIndex)
        {
            return _iconNamesByIndex != null && _iconNamesByIndex.TryGetValue(registryIndex, out var name) ? name : null;
        }

        /// An iconLookup key as the bare icon name. Since game build 26880003
        /// (AssetBundles) the keys are asset paths,
        /// "gameplay/strategicicons/structure1_t1_alloy.png"; before, the bare
        /// name. Everything here matches on the bare name.
        private static string BareIconName(string key)
        {
            var slash = key.LastIndexOfAny(new[] { '/', '\\' });
            var name = slash >= 0 ? key.Substring(slash + 1) : key;
            var dot = name.LastIndexOf('.');
            return dot > 0 ? name.Substring(0, dot) : name;
        }

        // IconLoader.iconLookup maps name -> registry index; invert it so we
        // can read a unit's tier off its strategic icon. Icons are registered
        // by Lua during match load, so the table can legitimately be empty on
        // the first polls of a session — only a non-empty result is kept, and
        // callers retry until then.
        private static bool _loggedIconNamesWait;

        private static void ResolveIconNames()
        {
            try
            {
                if (_iconLoaderType == null) return;
                var lookupMember = (object)_iconLoaderType.GetField("iconLookup", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null)
                    ?? _iconLoaderType.GetProperty("iconLookup", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null);
                if (lookupMember == null) return;

                var map = new Dictionary<int, string>();
                foreach (var entry in (System.Collections.IEnumerable)lookupMember)
                {
                    var t = entry.GetType();
                    var k = t.GetProperty("Key")?.GetValue(entry)?.ToString();
                    var v = t.GetProperty("Value")?.GetValue(entry);
                    if (k != null && v != null) map[Convert.ToInt32(v)] = BareIconName(k);
                }
                if (map.Count == 0)
                {
                    if (!_loggedIconNamesWait)
                    {
                        _loggedIconNamesWait = true;
                        _log.LogInfo("Icon name table empty (icons not registered yet); will keep retrying each poll.");
                    }
                    return;
                }
                _iconNamesByIndex = map;
                _log.LogInfo($"Icon names: {map.Count} entries (idle = {IconName(_idleImageIndex)}).");
            }
            catch (Exception e)
            {
                if (!_loggedIconNamesWait)
                {
                    _loggedIconNamesWait = true;
                    _log.LogWarning($"Icon name table unavailable (no tech split yet): {e.Message}");
                }
            }
        }

        // Adornment images are registered by Lua during match load, often
        // after the economy stream (our in-match signal) has started — so
        // these can fail on the first polls and are retried until they stick.
        //
        // Read straight from IconLoader.iconLookup, which is all the game's
        // ClientLuaInterface.CheckValidIcon does: its (functionName, name)
        // form logs an error to Player.log on every miss, a dozen lines a
        // session while we wait for the first match's icons.
        private static int ResolveAdornmentIndex(string iconName)
        {
            try
            {
                if (_iconLoaderType == null) return -1;
                var lookup = _iconLoaderType.GetField("iconLookup", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null)
                             ?? _iconLoaderType.GetProperty("iconLookup", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null);
                if (lookup == null) return -1;
                // Keyed by asset path since game build 26880003, so match on
                // the bare name. Runs only until the index is found.
                foreach (var entry in (System.Collections.IEnumerable)lookup)
                {
                    var t = entry.GetType();
                    var k = t.GetProperty("Key")?.GetValue(entry)?.ToString();
                    if (k == null || !string.Equals(BareIconName(k), iconName, StringComparison.OrdinalIgnoreCase)) continue;
                    var v = t.GetProperty("Value")?.GetValue(entry);
                    return v != null ? Convert.ToInt32(v) : -1;
                }
                return -1;
            }
            catch
            {
                return -1;
            }
        }

        private static void TryResolveIdleImageIndex()
        {
            _idleImageIndex = ResolveAdornmentIndex("strategic_icon_adornment_idle");
            if (_idleImageIndex >= 0)
            {
                _log.LogInfo($"ECS idle poll: idle image registry index = {_idleImageIndex}.");
            }
            else if (!_loggedIdleIndexWait)
            {
                _loggedIdleIndexWait = true;
                _log.LogInfo("ECS idle poll: idle image not registered yet; will keep retrying each poll.");
            }
        }

        // The upgrade adornment is what ClientUnit:CheckShowUpgradingAdornment
        // enables (`icons.Upgrade:SetEnabled(self:IsUpgradeQueued())`), so it
        // is the game's own "this building is upgrading" signal.
        private static void TryResolveUpgradeImageIndex()
        {
            _upgradeImageIndex = ResolveAdornmentIndex("strategic_icon_adornment_upgrade");
            if (_upgradeImageIndex >= 0)
            {
                _log.LogInfo($"ECS poll: upgrade image registry index = {_upgradeImageIndex}.");
            }
            else if (!_loggedUpgradeIndexWait)
            {
                _loggedUpgradeIndexWait = true;
                _log.LogInfo("ECS poll: upgrade image not registered yet; will keep retrying each poll.");
            }
        }

        // ---- Lua bridge: run a snippet in the client's own VM ----
        // Selection lives in client Lua and needs live entity objects, so
        // rather than marshalling them we ask the client VM to do the work.
        // Client-side only: no sim state, no hashed files touched.
        private static LuaBridge.Calls _lua;
        private static float _nextLuaBridgeTry;
        private static string _lastLuaError;

        /// True once the client VM exists and can be called into. Outside a
        /// match ClientLuaInterface.Data.luaState is a null handle, and handing
        /// that to luaL_dostring dereferences null inside LuaJIT - a native
        /// access violation that no managed try/catch can stop, so the process
        /// dies. Everything that reaches into Lua has to check this first.
        ///
        /// Resolves the bridge itself if nothing has yet: a mod that skips
        /// the unit scan (LadderReporter) used to be left with no bridge, so
        /// this read false all match and its result hook never went in.
        internal static bool LuaReady
        {
            get
            {
                if (_lua == null) EnsureLuaBridge();
                try { return _lua != null && _lua.Ready(); }
                catch { return false; }
            }
        }

        /// Resolves the Lua bridge on demand, outside the in-match poll that
        /// normally does it. Replay playback needs to talk to the client VM
        /// before the economy stream (and so InMatch) has started, and a mod
        /// that never polls the ECS still wants RunLua to work.
        internal static void EnsureLuaBridge()
        {
            if (_lua != null) return;
            // Callers poll this every frame; a bridge that won't resolve (a
            // game update renamed something) would rescan every assembly and
            // log a warning each time.
            if (Time.realtimeSinceStartup < _nextLuaBridgeTry) return;
            _nextLuaBridgeTry = Time.realtimeSinceStartup + 5f;
            try
            {
                _lua = LuaBridge.Emit(typeof(HudCore), out var missing);
                if (_lua == null) _log?.LogWarning($"Lua bridge unavailable, missing: {missing}.");
                else _log?.LogInfo("Lua bridge: ready (emitted).");
            }
            catch (Exception e)
            {
                _log?.LogWarning($"Lua bridge resolve failed: {e.Message}");
            }
        }

        /// Reads a global out of the client VM as a string, or null. Booleans
        /// read as null: expose a number or a string to read something back.
        internal static string GetLuaGlobal(string name)
        {
            if (!LuaReady) return null;
            try { return _lua.GetGlobal(name); }
            catch { return null; }
        }

        /// Runs a chunk in the client's own VM. Returns false (rather than
        /// throwing) when there is no VM yet or the chunk raised an error, so
        /// callers can simply retry. The same error twice running is logged
        /// once.
        internal static bool RunLua(string chunk)
        {
            try
            {
                // No VM yet (menu, loading, or after a match): calling in
                // would segfault the process rather than throw.
                if (!LuaReady) return false;
                var err = _lua.Run(chunk);
                if (err == null) return true;
                if (err != _lastLuaError)
                {
                    _lastLuaError = err;
                    _log?.LogWarning($"Lua chunk failed: {err} (in: {LuaBridge.Trim(chunk)})");
                }
                return false;
            }
            catch (Exception e)
            {
                _log?.LogWarning($"Lua bridge call failed: {e.Message}");
                return false;
            }
        }

        /// Selects the given units via the client's own selection system.
        /// SetSelectedEntities wants a table keyed by LocalID index holding the
        /// unit objects, but __Entities.Units is keyed by GlobalID index — so
        /// the chunk walks the unit table and matches on each unit's localId.
        internal static void SelectUnits(List<int> localIdIndices)
        {
            if (localIdIndices == null || localIdIndices.Count == 0) return;
            var ids = string.Join(",", localIdIndices.Distinct().Take(200).Select(i => $"[{i}]=true"));
            var chunk =
                "local ok, err = pcall(function() " +
                "local sel = Import('client/input/selectionSystem.lua') " +
                $"local want = {{{ids}}} " +
                "local out = {} " +
                "for _, u in pairs(__Entities.Units) do " +
                "  local li = u.localId and u.localId.index " +
                "  if li and want[li] then out[li] = u end " +
                "end " +
                "sel.SetSelectedEntities(out) " +
                "end) " +
                "if not ok then Warn('SanctuaryHud select: ' .. tostring(err)) end";
            RunLua(chunk);
        }

        // Health lives on the sim-side entity, not the render entity, so hop
        // via LocalPairedGlobalIDComponent and use the engine's own accessors.
        private static void RecordCommander(EM.Core.LocalID localId)
        {
            try
            {
                _commanderLocalIndex = (int)localId.index;
                if (!EM.Engine.ClientEngine.TryGetLocalComponent<EM.Components.LocalPairedGlobalIDComponent>(localId, out var paired)) return;
                var globalId = paired.Value;
                // A commander that has died can still be drawn for a while;
                // its id is known to be gone, so don't ask about it again.
                if (_refusedCommanderId == globalId) return;
                _commanderGlobalId = globalId;
                if (!ReadCommanderHealth(globalId)) ForgetCommanderId();
            }
            catch
            {
                // Keep the last known values rather than flickering to zero.
            }
        }

        /// The commander's sim-side id, kept so the health can be re-read
        /// between the once-a-second unit scans (the alerts want damage
        /// noticed within a quarter second, not a second later).
        private static EM.Core.GlobalID? _commanderGlobalId;

        /// The last id the engine refused: the commander died. Every refused
        /// ask writes a line to the game's log, and the alerts ask four times
        /// a second, so it is asked about once.
        private static EM.Core.GlobalID? _refusedCommanderId;

        private static void ForgetCommanderId()
        {
            _refusedCommanderId = _commanderGlobalId;
            _commanderGlobalId = null;
        }

        /// Re-reads the commander's health off its cached global id. False
        /// when there is no commander on record or the engine refuses the
        /// id (the entity is gone, and the id is then forgotten); the last
        /// values are kept either way.
        internal static bool RefreshCommanderHealth()
        {
            if (_commanderLocalIndex < 0 || _commanderGlobalId == null) return false;
            try
            {
                if (ReadCommanderHealth(_commanderGlobalId.Value)) return true;
                ForgetCommanderId();
                return false;
            }
            catch { return false; }
        }

        private static bool ReadCommanderHealth(EM.Core.GlobalID globalId)
        {
            // Anything but Success means the id no longer names a live
            // entity and the value is meaningless.
            if (EM.Lua.Client.ClientLuaInterface.GetHealth(in globalId, out var health) != EM.Core.EngineErrorCode.Success) return false;
            _commanderHealth = health;
            if (EM.Lua.Client.ClientLuaInterface.GetMaxHealth(in globalId, out var max) == EM.Core.EngineErrorCode.Success)
                _commanderMaxHealth = max;
            return true;
        }

        /// Selects the commander and flies the camera to it, reusing the same
        /// camera fit the game's own control-group focus uses.
        internal static void GoToCommander()
        {
            if (_commanderLocalIndex < 0) return;

            // FitCameraToPositions zooms to the bounding box of what it is
            // given, so a single point collapses to the minimum height. Hand it
            // a square sized from the current camera height instead, which
            // keeps roughly the zoom the player is already using.
            var camera = Camera.main;
            if (camera == null)
            {
                var all = Camera.allCameras;
                camera = all != null && all.Length > 0 ? all[0] : null;
            }
            var camHeight = camera != null ? Mathf.Abs(camera.transform.position.y) : 400f;
            var zoomFactor = _cfgCommanderZoom?.Value ?? 0.5f;
            var radius = Mathf.Clamp(camHeight * zoomFactor, 40f, 4000f);

            var chunk =
                "local ok, err = pcall(function() " +
                "local sel = Import('client/input/selectionSystem.lua') " +
                "local cam = Import('client/input/cameraController.lua') " +
                $"local want = {_commanderLocalIndex} " +
                $"local r = {radius.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)} " +
                "for _, u in pairs(__Entities.Units) do " +
                "  local li = u.localId and u.localId.index " +
                "  if li == want then " +
                "    sel.SetSelectedEntities({[li] = u}) " +
                "    local p = u:GetPosition() " +
                "    cam.FitCameraToPositions({ " +
                "      EngineClasses.float3(p.x - r, p.y, p.z - r), " +
                "      EngineClasses.float3(p.x + r, p.y, p.z + r) }) " +
                "    return " +
                "  end " +
                "end " +
                "end) " +
                "if not ok then Warn('SanctuaryHud commander: ' .. tostring(err)) end";
            RunLua(chunk);
        }

        /// What a strategic icon says about its unit. Worked out once per icon
        /// and kept: the scan meets every unit on the map once a second, in
        /// each mod that runs it, and a match has only a few dozen distinct
        /// icons, so a regex and a culture-aware StartsWith per unit per scan
        /// were nearly all repeat work.
        private sealed class IconKind
        {
            internal string Name;
            internal bool IsCommander;
            /// The idle row this unit would go in: 0 for the commander, the
            /// tech tier for a mobile engineer, -1 for anything else.
            internal int IdleRow = -1;
            /// Tech tier of an alloy structure's icon, 0 when it isn't one.
            internal int AlloyTier;
        }

        private static readonly Dictionary<int, IconKind> _iconKinds = new Dictionary<int, IconKind>();
        private static readonly IconKind NoIcon = new IconKind();

        private static IconKind KindOf(int registryIndex)
        {
            if (_iconKinds.TryGetValue(registryIndex, out var kind)) return kind;
            var name = IconName(registryIndex);
            kind = new IconKind { Name = name };
            if (!string.IsNullOrEmpty(name))
            {
                kind.IsCommander = name.StartsWith(CommanderIconSuffix, StringComparison.Ordinal);

                // The strategic icon (slot 0) is named shape_tier_role, e.g.
                // "land1_t2_engineer_normal". Engineers carry the "engineer"
                // role; factories carry what they build (land/air/naval), and
                // commanders carry "direct" — so this is what separates them.
                var m = System.Text.RegularExpressions.Regex.Match(name, @"^(\w+?)_t(\d)_(\w+?)(_normal)?$");
                if (m.Success)
                {
                    var shape = m.Groups[1].Value;
                    var tier = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
                    var role = m.Groups[3].Value;
                    // The commander gets its own row (sorted first). Otherwise:
                    // mobile engineers only — skip factories and other
                    // builders, and skip structure-shaped "engineer" units
                    // (build stations).
                    if (kind.IsCommander) kind.IdleRow = 0;
                    else if (role == "engineer" && !shape.StartsWith("structure", StringComparison.Ordinal)) kind.IdleRow = tier;
                }

                if (IsAlloyStructure(name, out var alloyTier)) kind.AlloyTier = alloyTier;
            }
            // Before the name table loads every icon reads as nameless; that
            // answer must not outlive it.
            if (_iconNamesByIndex != null) _iconKinds[registryIndex] = kind;
            return kind;
        }

        private static void RecordIdle(int localIndex, IconKind kind, Dictionary<int, IdleGroup> groups)
        {
            try
            {
                if (kind.IdleRow < 0) return;
                var isCommander = kind.IsCommander;
                var key = kind.IdleRow;
                if (!groups.TryGetValue(key, out var group))
                {
                    group = new IdleGroup
                    {
                        Tier = key,
                        // "COM", not "COMMANDER": the row carries the
                        // commander's own art, so the label only confirms it,
                        // and the long word would set the panel's width alone.
                        Label = isCommander ? "COM" : $"T{key}",
                        IconId = RowIcon(isCommander ? "cmd" : "eng" + key),
                        PlateId = RowPlate(isCommander ? "cmd" : "eng" + key),
                    };
                    groups[key] = group;
                }
                group.Count++;
                // LocalID index is the key the selection system uses.
                group.UnitIds.Add(localIndex);
            }
            catch
            {
                // A row without ids still counts; it just won't be clickable.
            }
        }

        // ---- extractor identity, from the client's own tag tables ----
        // The strategic icon cannot answer this: alloy extractors, alloy
        // storages (ues1602 &c.) and the T3 alloy furnace (ues3603) all carry
        // the same `structure1_t{n}_alloy` icon, and the render entity holds
        // no template id. The client Lua does know — every template is filed
        // into Tags[tag][tpId] as it loads, so Tags.ALLOYS_EXTRACTION is
        // exactly the set of extractor template ids, and Armies[focused].units
        // is exactly our own units. Ask once per poll and match on LocalID.
        //
        // Only completed extractors count. An upgrading extractor builds its
        // replacement as a second entity that exists from the moment the
        // upgrade starts, already carrying the higher tier's icon — so without
        // the IsCompleted() test a T1 mid-upgrade reads as a finished T2. The
        // T1 itself stays until the upgrade lands, and it is the one wearing
        // the upgrade adornment, so it is what fills the UPGRADING row.
        private static readonly HashSet<int> _extractorLocalIds = new HashSet<int>();
        private static bool _extractorIdsValid;
        /// Every unit of the focused army, by LocalID: the ownership test.
        private static readonly HashSet<int> _ownLocalIds = new HashSet<int>();
        private static bool _ownIdsValid;
        private static bool _loggedArmyLookupFail;

        // ---- factory identity, from the same tag tables ----
        // The strategic icon cannot give a factory's type: the T3 naval
        // factories (ues3513, ucs3513, ugs3513) ship with the air symbol. Every
        // factory template carries exactly one of LAND_FACTORY, AIR_FACTORY and
        // NAVAL_FACTORY, so the tag tables answer it, and the template loader
        // fills in `general.techNumber` for the tier. Idle itself still comes
        // off the game's adornment, which ClientFactory lights by the same rule
        // as ClientEngineer: completed, no order, nothing queued.
        // Keyed by LocalID; the value is domain * 10 + tier.
        private static readonly Dictionary<int, int> _factoryKinds = new Dictionary<int, int>();
        private static bool _factoryKindsValid;

        // ---- row art, from the same sweep ----
        // The rows are grouped by tier off the strategic icon, but that icon is
        // the abstract map symbol, shared across factions and tiers, so it can
        // only ever be labelled. The build-menu sprite lives on the template,
        // which the ECS entity does not carry; Lua has both, so the sweep keeps
        // one representative template per row and hands back its
        // `foregroundIconID`, which ResolveSprite turns into the real Sprite.
        // Keys are "cmd", "eng{tier}", "alloy{tier}" and "fac{domain}{tier}",
        // matching how RecordIdle, RecordAlloy and RecordIdleFactory key rows.
        private static readonly Dictionary<string, uint> _rowIcons = new Dictionary<string, uint>();
        private static string _loggedRowIcons;

        /// The build-menu art for a row, or 0 when Lua hasn't answered yet.
        internal static uint RowIcon(string key) => _rowIcons.TryGetValue(key, out var id) ? id : 0u;
        private static readonly Dictionary<string, uint> _rowPlates = new Dictionary<string, uint>();
        /// The plate behind a row's art, as an AssetID index (0 = none).
        internal static uint RowPlate(string key) => _rowPlates.TryGetValue(key, out var id) ? id : 0u;

        /// One sweep over our own army's units per poll: completed extractors,
        /// factories by type and tier (only while a mod wants them), and a
        /// representative template per panel row for its art.
        private static void RefreshArmyLookups()
        {
            // A failed refresh shows no factory or extractor rows rather than
            // last poll's (or, local ids being reused, last match's).
            _factoryKindsValid = false;
            _extractorIdsValid = false;
            _ownIdsValid = false;
            if (!LuaReady) return;
            try
            {
                if (!RunLua(
                        "__SdbExtractors = '' " +
                        "__SdbOwnUnits = '' " +
                        "__SdbFactories = '' " +
                        "__SdbRowIcons = '' " +
                        // Tags fills in as templates load, so early in a match
                        // any of these can still be missing.
                        "local T = Tags or {} " +
                        "local ext, cmd = T.ALLOYS_EXTRACTION or {}, T.COMMAND or {} " +
                        "local eng, stn = T.ENGINEER or {}, T.ENGINEERING_STATION or {} " +
                        "local fac = { T.LAND_FACTORY or {}, T.AIR_FACTORY or {}, T.NAVAL_FACTORY or {} } " +
                        "local tps = __Templates and __Templates.Units or {} " +
                        "local function techOf(tp) " +
                        "  local g = tps[tp] and tps[tp].general " +
                        "  return tonumber(g and g.techNumber) or 1 " +
                        "end " +
                        $"local wantFactories = {(_trackIdleFactories ? "true" : "false")} " +
                        "local out, facs, reps, own = {}, {}, {}, {} " +
                        "for _, a in pairs(Armies or {}) do " +
                        "  if a.focused then " +
                        "    for _, u in pairs(a.units or {}) do " +
                        "      local li = u.localId and u.localId.index " +
                        "      local tp = u.tpId " +
                        "      if li then own[#own+1] = li end " +
                        "      if li and tp then " +
                        "        local d = (fac[1][tp] and 1) or (fac[2][tp] and 2) or (fac[3][tp] and 3) " +
                        "        if ext[tp] then " +
                        "          if u.IsCompleted and u:IsCompleted() then " +
                        "            out[#out+1] = li " +
                        "            reps['alloy' .. techOf(tp)] = tp " +
                        "          end " +
                        "        elseif cmd[tp] then " +
                        "          reps['cmd'] = tp " +
                        // Factories before engineers, so a factory that also
                        // carries an engineer tag can never lend its art to
                        // the engineer rows.
                        "        elseif d then " +
                        "          if wantFactories then " +
                        "            local kind = d * 10 + techOf(tp) " +
                        "            facs[#facs+1] = string.format('%d:%d', li, kind) " +
                        "            reps['fac' .. kind] = tp " +
                        "          end " +
                        // Engineering stations are structures; the idle rows
                        // list mobile engineers only, so the art must too.
                        "        elseif eng[tp] and not stn[tp] then " +
                        "          reps['eng' .. techOf(tp)] = tp " +
                        "        end " +
                        "      end " +
                        "    end " +
                        "  end " +
                        "end " +
                        "__SdbExtractors = table.concat(out, ',') " +
                        "__SdbOwnUnits = table.concat(own, ',') " +
                        "__SdbFactories = table.concat(facs, ',') " +
                        // The art is a nicety and the ids are not, so an
                        // unexpected template shape must not take the ids down.
                        "pcall(function() " +
                        "  local icons = {} " +
                        "  for k, tp in pairs(reps) do " +
                        "    local g = tps[tp] and tps[tp].general " +
                        // foregroundIconID is the build-menu button art. The
                        // FFI hands back uint32 cdata, which would concatenate
                        // as '1234ULL', hence tonumber and string.format.
                        "    local id = g and g.foregroundIconID and tonumber(g.foregroundIconID.index) or 0 " +
                        // backgroundIconID is the plate behind it, which the
                        // game colours by where the unit goes (land, water, both).
                        "    local plate = g and g.backgroundIconID and tonumber(g.backgroundIconID.index) or 0 " +
                        "    if id ~= 0 then icons[#icons+1] = k .. '=' .. string.format('%d', id) .. ':' .. string.format('%d', plate) end " +
                        "  end " +
                        // pairs() order changes between polls; sorted, the
                        // string only changes when the answer does.
                        "  table.sort(icons) " +
                        "  __SdbRowIcons = table.concat(icons, '|') " +
                        "end)"))
                    return;

                var raw = GetLuaGlobal("__SdbExtractors");
                if (raw == null) return;

                _extractorLocalIds.Clear();
                // An empty string is a valid answer: no extractors yet.
                foreach (var part in raw.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    if (int.TryParse(part, out var id)) _extractorLocalIds.Add(id);
                }
                _extractorIdsValid = true;

                var ownRaw = GetLuaGlobal("__SdbOwnUnits");
                if (ownRaw != null)
                {
                    _ownLocalIds.Clear();
                    foreach (var part in ownRaw.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        if (int.TryParse(part, out var id)) _ownLocalIds.Add(id);
                    }
                    _ownIdsValid = true;
                }

                if (_trackIdleFactories)
                {
                    var factoriesRaw = GetLuaGlobal("__SdbFactories");
                    if (factoriesRaw != null)
                    {
                        _factoryKinds.Clear();
                        // Empty is valid here too: no factories yet.
                        foreach (var part in factoriesRaw.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
                        {
                            var colon = part.IndexOf(':');
                            if (colon > 0 && int.TryParse(part.Substring(0, colon), out var id) &&
                                int.TryParse(part.Substring(colon + 1), out var kind))
                            {
                                _factoryKinds[id] = kind;
                            }
                        }
                        _factoryKindsValid = true;
                    }
                }

                // Art is a nicety: without it the rows stay labelled.
                var iconsRaw = GetLuaGlobal("__SdbRowIcons");
                if (iconsRaw == null) return;
                // What Lua found. The per-id sprite line says what the registry
                // made of it, so a blank row can be pinned on one or the other.
                if (iconsRaw != _loggedRowIcons)
                {
                    _loggedRowIcons = iconsRaw;
                    _log.LogInfo($"Row art ids: {(iconsRaw.Length == 0 ? "(none)" : iconsRaw)}");
                }
                _rowIcons.Clear();
                _rowPlates.Clear();
                foreach (var part in iconsRaw.Split(new[] { '|' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    var split = part.IndexOf('=');
                    if (split <= 0) continue;
                    var key = part.Substring(0, split);
                    var ids = part.Substring(split + 1).Split(':');
                    if (uint.TryParse(ids[0], out var icon)) _rowIcons[key] = icon;
                    if (ids.Length > 1 && uint.TryParse(ids[1], out var plate)) _rowPlates[key] = plate;
                }
            }
            catch (Exception e)
            {
                if (!_loggedArmyLookupFail)
                {
                    _loggedArmyLookupFail = true;
                    _log.LogWarning($"Army lookup failed (the alloy panel and idle factories will stay hidden): {e.Message}");
                }
            }
        }

        /// Files an idle entity under its factory row, if it is one of our
        /// factories. The kind table only holds our own army's units, so this
        /// is the ownership check as well.
        private static void RecordIdleFactory(int localIndex, Dictionary<int, IdleGroup> groups)
        {
            try
            {
                if (!_factoryKinds.TryGetValue(localIndex, out var kind)) return;

                if (!groups.TryGetValue(kind, out var group))
                {
                    group = new IdleGroup
                    {
                        Domain = kind / 10,
                        Tier = kind % 10,
                        Label = $"T{kind % 10}",
                        IconId = RowIcon("fac" + kind),
                        PlateId = RowPlate("fac" + kind),
                    };
                    groups[kind] = group;
                }
                group.Count++;
                group.UnitIds.Add(localIndex);
            }
            catch
            {
                // One we cannot attribute is left out rather than guessed at.
            }
        }

        /// True for an alloy structure by icon — extractors are
        /// `structure1_t{n}_alloy` across every faction, but so are alloy
        /// storages and the T3 furnace, so callers must also check
        /// `_extractorLocalIds`. This only supplies the tier.
        private static bool IsAlloyStructure(string iconName, out int tier)
        {
            tier = 0;
            if (string.IsNullOrEmpty(iconName)) return false;
            var m = System.Text.RegularExpressions.Regex.Match(iconName, @"^structure\d*_t(\d)_alloy(_\w+)?$");
            if (!m.Success) return false;
            tier = int.Parse(m.Groups[1].Value);
            return true;
        }

        /// Files an alloy structure into its tier row (and the upgrading row
        /// when the game's upgrade adornment is lit). `name` is the already
        /// resolved strategic icon name, `tier` its parsed tech level.
        private static void RecordAlloy(int localIndex, int tier, bool upgrading,
            Dictionary<int, IdleGroup> groups, Dictionary<int, IdleGroup> upgradingGroups)
        {
            try
            {
                // Extractors only — the icon also matches storages and the
                // furnace, and Lua's tag set is what separates them. It is
                // already restricted to our own army, so this doubles as the
                // ownership check.
                if (localIndex < 0 || !_extractorLocalIds.Contains(localIndex)) return;

                Add(groups);
                // An upgrading extractor is still one of its current tier, so
                // it is counted in both rows rather than moved.
                if (upgrading) Add(upgradingGroups);

                void Add(Dictionary<int, IdleGroup> into)
                {
                    if (!into.TryGetValue(tier, out var group))
                    {
                        group = new IdleGroup { Tier = tier, Label = $"T{tier}", IconId = RowIcon("alloy" + tier), PlateId = RowPlate("alloy" + tier) };
                        into[tier] = group;
                    }
                    group.Count++;
                    if (localIndex >= 0) group.UnitIds.Add(localIndex);
                }
            }
            catch
            {
                // A row without ids still counts; it just won't be clickable.
            }
        }

        private static bool ResolveEcs()
        {
            if (_ecsResolved) return true;
            if (_ecsResolveFailed)
            {
                // The first poll can land during the loading screen (economy
                // streams before the match world is fully up), so a failure
                // must not disable the mod for the session — retry on a delay.
                if (Time.realtimeSinceStartup < _nextResolveRetry) return false;
                _ecsResolveFailed = false;
            }

            try
            {
                // Resolve the registry index of the idle-adornment image so we
                // can match the idle icon exactly — entities like resource
                // deposits and wrecks carry icon buffers too, so slot position
                // alone overcounts badly. Registration happens during match
                // load, so this (and the other icon lookups below) may not
                // succeed yet — PollIdleBuilders keeps retrying them.
                _iconLoaderType = NeedType(TypeIndex.ByName("IconLoader"), "IconLoader");
                TryResolveIdleImageIndex();
                TryResolveUpgradeImageIndex();

                try
                {
                    ResolveOwnership();
                }
                catch (Exception e)
                {
                    _log.LogWarning($"Lobby colour fallback unavailable: {e.Message}");
                }

                ResolveIconNames();
                ResolveIconAtlas();

                _nextLuaBridgeTry = 0f;
                EnsureLuaBridge();

                _ecsResolved = true;
                _log.LogInfo("Unit scan: resolved.");
                return true;
            }
            catch (Exception e)
            {
                _ecsResolveFailed = true;
                _nextResolveRetry = Time.realtimeSinceStartup + 5f;
                _pollStatus = "resolve failed";
                if (!_loggedResolveFail)
                {
                    _loggedResolveFail = true;
                    _log.LogError($"Unit scan: resolve failed (will keep retrying): {e}");
                }
                return false;
            }
        }

        // The game switches a unit's idle marker off while it is selected
        // (the selection takes its place on the strategic icon), so a poll
        // that reads only the marker loses every idle builder the moment you
        // click the row that selects them — and the panel vanishes. The
        // client's Lua still knows: the same test its CheckShowIdleAdornment
        // makes, run over the selection each poll, fills in the gap.
        private static readonly HashSet<int> _idleSelected = new HashSet<int>();
        private const string IdleSelectedChunk =
            "local ok, err = pcall(function() " +
            "  local sel = Import('client/input/selectionSystem.lua') " +
            "  local picked = (sel.GetSelectedUnits and sel.GetSelectedUnits()) " +
            "    or (sel.GetSelectedEntities and sel.GetSelectedEntities()) or {} " +
            "  local out = {} " +
            "  for _, u in pairs(picked) do " +
            "    if u.tp and u.tp.construction and u.localId and u.simOrderState " +
            "       and u.simOrderState.activeOrder == nil " +
            "       and (not u.buildQueue or #u.buildQueue == 0) " +
            "       and (not u.IsCompleted or u:IsCompleted()) " +
            "       and (not u.CanShowIdleAdornment or u:CanShowIdleAdornment()) then " +
            "      out[#out + 1] = tostring(u.localId.index) " +
            "    end " +
            "  end " +
            "  __SdbIdleSelected = table.concat(out, ',') " +
            "end) " +
            "if not ok then __SdbIdleSelected = '' end";

        private static void PollIdleSelected()
        {
            _idleSelected.Clear();
            try
            {
                EnsureLuaBridge();
                if (!LuaReady || !RunLua(IdleSelectedChunk)) return;
                var raw = GetLuaGlobal("__SdbIdleSelected");
                if (string.IsNullOrEmpty(raw)) return;
                foreach (var part in raw.Split(','))
                {
                    if (int.TryParse(part, out var index)) _idleSelected.Add(index);
                }
            }
            catch { /* the marker alone will have to do this poll */ }
        }

        /// One pass over every entity carrying strategic icons in the
        /// client's rendering world. Typed against the game's own entity
        /// engine, so a rename there fails the build, not the match.
        private static void ScanIconWorld(Dictionary<int, IdleGroup> groups, Dictionary<int, IdleGroup> alloyGroups,
            Dictionary<int, IdleGroup> alloyUpgrading, Dictionary<int, IdleGroup> factoryGroups)
        {
            ref var world = ref EM.Engine.ClientEngine.Data.localEngineData.localWorld;
            if (!world.IsCreated) return;
            var query = EM.Entities.EntityQuery.Of<EM.Components.IconEntityElementComponent>();
            foreach (var instance in world.QueryInstances(in query))
            {
                var entities = instance.GetEntities<EM.Components.IconEntityElementComponent>();
                for (var n = 0; n < entities.Length; n++)
                {
                    var entity = entities[n];
                    var buffer = instance.GetBuffer<EM.Components.IconEntityElementComponent>(entity);
                    var localId = instance.GetEntityID<EM.Core.LocalID>(entity);
                    var localIndex = (int)localId.index;
                    var length = buffer.Length;

                    // The strategic icon (slot 0) identifies what the unit
                    // is; the rest of the buffer carries adornments. Read the
                    // name once, then scan the buffer once for every
                    // adornment we care about, rather than a pass per feature.
                    var kind = NoIcon;
                    if (length > 0)
                    {
                        int strategicIndex = buffer[0].IconIndex;
                        kind = KindOf(strategicIndex);

                        // The commander is tracked whether or not it is idle,
                        // for the always-on health readout.
                        if (kind.IsCommander && OwnsUnit(localIndex))
                        {
                            _commanderIconIndex = strategicIndex;
                            RecordCommander(localId);
                        }
                    }

                    if (_idleImageIndex < 0 && _upgradeImageIndex < 0) continue;
                    var idle = false;
                    var upgrading = false;
                    for (var e = 0; e < length; e++)
                    {
                        var element = buffer[e];
                        int index = element.IconIndex;
                        if (index != _idleImageIndex && index != _upgradeImageIndex) continue;
                        if (!element.Enabled) continue;
                        if (index == _idleImageIndex) idle = true;
                        else upgrading = true;
                    }
                    // Selected and idle by the client's own test, marker or
                    // no marker.
                    if (!idle && _idleSelected.Contains(localIndex)) idle = true;

                    if (idle)
                    {
                        if (OwnsUnit(localIndex)) RecordIdle(localIndex, kind, groups);
                        // The kind table holds only our own factories, so it
                        // is the ownership check as well.
                        if (_factoryKindsValid) RecordIdleFactory(localIndex, factoryGroups);
                    }

                    // RecordAlloy does its own ownership check, via the
                    // army-scoped extractor id set.
                    if (_extractorIdsValid && kind.AlloyTier > 0)
                        RecordAlloy(localIndex, kind.AlloyTier, upgrading, alloyGroups, alloyUpgrading);
                }
            }
        }

        /// Whether this mod runs the once-a-second unit scan (idle groups,
        /// extractors, the commander). On by default; a mod that only needs
        /// the in-match signal turns it off and skips the scan.
        internal static bool UnitScan = true;

        private static void PollIdleBuilders()
        {
            if (!ResolveEcs()) return;
            PollIdleSelected();

            // Icon data is registered by the game during match load, often
            // after the economy stream (our in-match signal) has started — so
            // the one-shot resolve above can run too early for these. Without
            // them the idle rows and the commander stay invisible all session,
            // so retry until they exist.
            if (_idleImageIndex < 0) TryResolveIdleImageIndex();
            if (_upgradeImageIndex < 0) TryResolveUpgradeImageIndex();
            if (_iconNamesByIndex == null) ResolveIconNames();
            if (_iconAtlas == null || _iconUvRects == null) ResolveIconAtlas();
            // Give art that hadn't loaded a second ago another chance.
            RetrySpriteMisses();

            try
            {
                var ownColour = LocalArmyColour();
                RefreshArmyLookups();
                var groups = new Dictionary<int, IdleGroup>();
                var alloyGroups = new Dictionary<int, IdleGroup>();
                var alloyUpgrading = new Dictionary<int, IdleGroup>();
                var factoryGroups = new Dictionary<int, IdleGroup>();

                // Without a trustworthy owner, show nothing rather than
                // everything: listing an enemy's idle engineers as if they were
                // yours is worse than an empty panel.
                if (ownColour == null)
                {
                    _idleCount = 0;
                    _idleFactoryCount = 0;
                    _alloyCount = 0;
                    _commanderLocalIndex = -1;
                    lock (_groupLock)
                    {
                        _idleGroups = new List<IdleGroup>();
                        _idleFactoryGroups = new List<IdleGroup>();
                        _alloyGroups = new List<IdleGroup>();
                        _alloyUpgradingGroups = new List<IdleGroup>();
                    }
                    _pollStatus = "no owner";
                    return;
                }
                ScanIconWorld(groups, alloyGroups, alloyUpgrading, factoryGroups);

                var ordered = groups.Values.OrderBy(g => g.Tier).ToList();
                // The headline number is idle *engineers*: factories and the
                // commander are left out of the rows on purpose.
                _idleCount = ordered.Sum(g => g.Count);

                var alloyOrdered = alloyGroups.Values.OrderBy(g => g.Tier).ToList();
                var alloyUpgradingOrdered = alloyUpgrading.Values.OrderBy(g => g.Tier).ToList();
                _alloyCount = alloyOrdered.Sum(g => g.Count);

                // The key is domain * 10 + tier, so it sorts land, air, naval.
                var factoryOrdered = factoryGroups.OrderBy(kv => kv.Key).Select(kv => kv.Value).ToList();
                _idleFactoryCount = factoryOrdered.Sum(g => g.Count);

                lock (_groupLock)
                {
                    _idleGroups = ordered;
                    _idleFactoryGroups = factoryOrdered;
                    _alloyGroups = alloyOrdered;
                    _alloyUpgradingGroups = alloyUpgradingOrdered;
                }
                _pollStatus = "ok";
            }
            catch (Exception e)
            {
                if (_pollStatus != "poll error") _log.LogError($"ECS idle poll failed: {e}");
                _pollStatus = "poll error";
            }
        }

        // ---- shared per-frame upkeep --------------------------------------

        // Upkeep for everything fed by the ECS poll (idle groups, commander)
        // plus the deferred selection. Every consumer calls this from Update;
        // the frame stamp keeps it from running twice within one assembly.
        private static int _lastSharedTickFrame = -1;

        /// The army the client is looking through: an army id, -1 for the
        /// all-armies view a replay can sit in, and int.MinValue before it has
        /// been read.
        internal static int FocusedArmy
        {
            get
            {
                // Polled only for a mod that reads it (two of the mods that
                // run this tick do; the rest needn't ask Lua every second).
                _focusWanted = true;
                return _focusedArmy;
            }
        }

        private static int _focusedArmy = int.MinValue;
        private static bool _focusWanted;

        /// Whether the client is looking through one army's eyes.
        ///
        /// A replay watched from a seat is; the all-armies view is not, and
        /// anything reported per-army — an economy readout above all — means
        /// nothing there. An unread value counts as focused on purpose: a
        /// failed read must never be what makes the HUD vanish.
        internal static bool OwnArmyFocused => FocusedArmy != -1;

        // GetFocusArmy is a genuine _G global (common/lobby.lua), so unlike a
        // module function it can be called straight from an injected chunk.
        private static void PollFocusArmy()
        {
            if (!LuaReady) return;
            if (!RunLua("__SdbFocusArmy = tostring(GetFocusArmy())")) return;
            var raw = GetLuaGlobal("__SdbFocusArmy");
            _focusedArmy = int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id)
                ? id
                : int.MinValue;
        }

        private static bool _wasInMatch;

        // How long the unit scan takes, for the log at the end of a match:
        // it reads every unit through reflection once a second, in each mod
        // that runs it, so it is the first thing to measure if the HUD mods
        // ever show up as a hitch.
        private static readonly System.Diagnostics.Stopwatch _scanWatch = new System.Diagnostics.Stopwatch();
        private static int _scans;
        private static double _scanTotalMs, _scanMaxMs;

        private static void TimedScan()
        {
            _scanWatch.Restart();
            PollIdleBuilders();
            _scanWatch.Stop();
            var ms = _scanWatch.Elapsed.TotalMilliseconds;
            _scans++;
            _scanTotalMs += ms;
            if (ms > _scanMaxMs) _scanMaxMs = ms;
        }

        private static void LogScanTimes()
        {
            if (_scans == 0) return;
            _log?.LogInfo(FormattableString.Invariant(
                $"Unit scan: {_scans} scans this match, {_scanTotalMs / _scans:0.00} ms on average, {_scanMaxMs:0.00} ms at most."));
            _scans = 0;
            _scanTotalMs = 0;
            _scanMaxMs = 0;
        }

        internal static void SharedTick()
        {
            if (Time.frameCount == _lastSharedTickFrame) return;
            _lastSharedTickFrame = Time.frameCount;

            if (!InMatch)
            {
                // Leaving a match: drop everything so the next one starts clean
                // rather than flashing the previous game's units. Ids are
                // reused between matches, so a refused one is forgotten too.
                _commanderGlobalId = null;
                _refusedCommanderId = null;
                // Once per match left, whatever it counted: an observer or a
                // replay's all-armies view counts nothing, and its icon table
                // and seat must not carry into the next match either.
                if (_wasInMatch)
                {
                    _wasInMatch = false;
                    LogScanTimes();
                    _commanderLocalIndex = -1;
                    _commanderIconIndex = -1;
                    _idleCount = 0;
                    _idleFactoryCount = 0;
                    _alloyCount = 0;
                    // Unread again, so the next match starts by showing rather
                    // than by carrying the last one's seat over.
                    _focusedArmy = int.MinValue;
                    // Each match reloads its sprites through Engine.LoadSprite,
                    // so a reused id could otherwise draw last game's art.
                    ClearSpriteCache();
                    // Icons register per match too; resolved again on demand.
                    ClearIconRegistry();
                    _idleImageIndex = -1;
                    _upgradeImageIndex = -1;
                    _extractorIdsValid = false;
                    _extractorLocalIds.Clear();
                    _rowIcons.Clear();
                    _rowPlates.Clear();
                    _loggedRowIcons = null;
                    lock (_groupLock)
                    {
                        _idleGroups = new List<IdleGroup>();
                        _idleFactoryGroups = new List<IdleGroup>();
                        _alloyGroups = new List<IdleGroup>();
                        _alloyUpgradingGroups = new List<IdleGroup>();
                    }
                    lock (_ecoLock) _eco = null;
                }
                return;
            }

            _wasInMatch = true;
            _pollAccum += Time.unscaledDeltaTime;
            if (_pollAccum >= 1f)
            {
                // The remainder, not zero, so each copy keeps its own place in
                // the second (ScanPhase), and a long stall still fires once
                // rather than on every frame after it.
                _pollAccum %= 1f;
                if (UnitScan) TimedScan();
                if (_focusWanted) PollFocusArmy();
            }

            // Deferred selection: wait for the mouse to come up, then let two
            // frames pass so the game's click handling completes first.
            if (_pendingSelection != null || _pendingCommander)
            {
                if (Input.GetMouseButton(0))
                {
                    _applyOnFrame = -1;
                }
                else
                {
                    if (_applyOnFrame < 0) _applyOnFrame = Time.frameCount + 2;
                    else if (Time.frameCount >= _applyOnFrame)
                    {
                        var ids = _pendingSelection;
                        var commander = _pendingCommander;
                        _pendingSelection = null;
                        _pendingCommander = false;
                        _applyOnFrame = -1;
                        if (commander) GoToCommander();
                        else SelectUnits(ids);
                    }
                }
            }
        }

        // ---- shared IMGUI styles ------------------------------------------

        // Only the textures are left in use: the panels, strip and rows that
        // had IMGUI styles here are all on the game's canvas now.
        private static bool _stylesReady;
        internal static Texture2D _texWhite;

        /// The game's own panel colour and accent (its front menu's
        /// near-black blue and accent blue), for anything drawn in its shape.
        internal static readonly Color PanelColour = new Color(0.098f, 0.137f, 0.176f, 0.80f);   // #19232D
        internal static readonly Color AccentColour = new Color(0.239f, 0.686f, 1f);              // #3DAFFF
        internal static readonly Color AlloyColour = new Color(0.16f, 0.75f, 0.72f, 0.92f);  // teal
        internal static readonly Color EnergyColour = new Color(0.9f, 0.68f, 0.16f, 0.92f);  // amber
        internal static readonly Color DangerColour = new Color(0.88f, 0.16f, 0.12f, 0.95f);
        internal static readonly Color GainColour = new Color(0.42f, 0.88f, 0.5f);
        internal static readonly Color LossColour = new Color(1f, 0.42f, 0.36f);
        /// In-progress work (upgrading structures) — distinct from both the
        /// alloy teal and the idle orange so the two panels never read alike.
        internal static readonly Color UpgradeColour = new Color(0.55f, 0.78f, 1f);

        /// After Generated.DestroyAll.
        internal static void ReleasedStyles() => _stylesReady = false;

        internal static void EnsureStyles()
        {
            if (_stylesReady) return;
            _stylesReady = true;

            _texWhite = MakeTex(Color.white);
        }

        private static Texture2D MakeTex(Color color)
        {
            var tex = Generated.Keep(new Texture2D(1, 1, TextureFormat.RGBA32, false));
            tex.SetPixel(0, 0, color);
            tex.Apply();
            return tex;
        }

        internal static IEnumerable<Type> GetTypesSafe(Assembly assembly) => TypeIndex.Types(assembly);

        /// A type the resolve can't go on without: missing throws, as the
        /// linear scan's First() did, naming what moved.
        private static Type NeedType(Type found, string name) => found ?? throw new TypeLoadException($"{name} not found");

        // ---- strategic icons, by name ---------------------------------------
        //
        // The idle poll reaches the icon registry the long way round, as a
        // side effect of resolving the whole ECS sweep, and reads it index to
        // name. A mod that wants to *draw* icons for units it identified
        // elsewhere needs the opposite direction and none of the sweep — so
        // this resolves the same two tables on their own.

        private static Dictionary<string, int> _iconIndexByName;
        private static float _nextIconRegistryRetry;

        /// Resolves the strategic icon registry and atlas without running the
        /// ECS poll. Icons are registered by Lua during match load, so this
        /// legitimately finds nothing on the first calls of a match and is
        /// retried, at most once a second, until it sticks.
        internal static void EnsureIconRegistry()
        {
            if (_iconIndexByName != null && _iconAtlas != null && _iconUvRects != null) return;
            if (Time.realtimeSinceStartup < _nextIconRegistryRetry) return;
            _nextIconRegistryRetry = Time.realtimeSinceStartup + 1f;

            try
            {
                if (_iconLoaderType == null)
                {
                    _iconLoaderType = TypeIndex.ByName("IconLoader");
                }
                if (_iconNamesByIndex == null) ResolveIconNames();
                if (_iconAtlas == null || _iconUvRects == null) ResolveIconAtlas();

                if (_iconNamesByIndex != null && _iconIndexByName == null)
                {
                    var byName = new Dictionary<string, int>(_iconNamesByIndex.Count, StringComparer.OrdinalIgnoreCase);
                    // Names are the registry's own keys, so this inversion is
                    // exact; a duplicate would only mean two indices drawing
                    // the same art.
                    foreach (var pair in _iconNamesByIndex) byName[pair.Value] = pair.Key;
                    _iconIndexByName = byName;
                }
            }
            catch (Exception e)
            {
                _log?.LogWarning($"Strategic icon registry unavailable ({e.Message}); callers fall back to plain marks.");
            }
        }

        /// The atlas index for a strategic icon's image name, or -1.
        ///
        /// Both spellings are in circulation: a unit template records the name
        /// with its "_normal" suffix, while StrategicIcon strips that suffix on
        /// the way in, so a caller may hold either. Try what it was given, then
        /// the other spelling.
        internal static int IconIndexByName(string name)
        {
            if (_iconIndexByName == null || string.IsNullOrEmpty(name)) return -1;
            if (_iconIndexByName.TryGetValue(name, out var index)) return index;
            var swapped = name.EndsWith("_normal", StringComparison.OrdinalIgnoreCase)
                ? name.Substring(0, name.Length - "_normal".Length)
                : name + "_normal";
            return _iconIndexByName.TryGetValue(swapped, out index) ? index : -1;
        }

        /// Dropped when a match ends: icons are registered per match, so last
        /// game's indices are not safe to carry into the next one.
        internal static void ClearIconRegistry()
        {
            _iconIndexByName = null;
            _iconNamesByIndex = null;
            _iconKinds.Clear();
            _iconAtlas = null;
            _iconUvRects = null;
            _nextIconRegistryRetry = 0f;
        }

        // ---- the game's menus over a match ------------------------------------

        /// Whether one of the game's menus is up over the match: the pause
        /// menu, or a front-end screen such as settings or the Mods page. The
        /// game's own HUD and map labels sit beneath those; IMGUI draws over
        /// everything, so a mod's panels have to step aside instead.
        /// countResult: whether the end-of-match result screen counts.
        internal static bool MenuOpen(bool countResult = true)
        {
            try
            {
                // InterfaceManager.TransitionTo turns this backdrop on for
                // every screen except None, and None is what a match runs
                // under. Since 0.0.1.20 that includes the pause menu, which
                // left the SanctuaryUI panels to become the InGameMenu screen.
                // Since game build 26880003 the end-of-match result is a
                // screen too (EndGameScreen, was the GameResult panel): it
                // counts unless countResult says not to.
                var screens = EM.UI.InterfaceManager.Instance;
                if (screens == null || screens.background == null || !screens.background.activeInHierarchy) return false;
                return countResult || !screens.IsWindowVisible(EM.UI.InterfaceManager.Window.EndGameScreen);
            }
            catch
            {
                return false;
            }
        }
    }
}
