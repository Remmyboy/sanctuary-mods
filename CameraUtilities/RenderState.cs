using System.Globalization;
using static SanctuaryHud.HudCore;

namespace SanctuaryHud.CameraUtils
{
    /// What to do with strategic icons.
    internal enum IconMode
    {
        /// Leave them to the game.
        Show = 0,
        /// Hide them while the camera is closer to the ground than
        /// `HideIconsBelow` — the rule the game's own rendering.lua has a
        /// TODO for, and the one that matters for cinematics.
        HideWhenClose = 1,
        /// Never draw them.
        Hide = 2,
    }

    // The whole mod bar the panel: a small agent installed into the client's
    // own Lua VM, plus the C# state it mirrors.
    //
    // Everything here is presentation-side. Icons, range rings, progress bars
    // and the UI HUD are client-only rendering flags with engine setters the
    // client's Lua already calls; no simulation state is touched and no hashed
    // file changes, so a client running this stays lobby-compatible.
    //
    // Why an agent rather than a chunk per frame: the flags have to be
    // re-asserted (the game rewrites the icon flag every render update, and
    // units spawn with their rings on), and pushing a chunk across the FFI at
    // frame rate to do that would be silly. So one chunk installs a wrapper
    // around the client's `rendering.RenderUpdate`, and C# only pushes the
    // wanted state when it actually changes.
    internal static class RenderState
    {
        // ---- wanted state, driven by the config entries and the panel ----
        internal static IconMode Icons;
        internal static float HideIconsBelow = 100f;
        internal static bool HideIntel;
        internal static bool HideAttack;
        internal static bool HideBuild;
        internal static bool HideOrderLines;
        internal static bool HidePlannedBuildings;
        internal static bool HideAlloySpots;
        internal static bool HideHealthBars;
        internal static bool HideGameUi;

        /// Camera height read back out of Lua, so the panel can show what the
        /// icon threshold is being compared against. -1 until one arrives.
        internal static float CameraHeight = -1f;

        /// True while the agent is live in the client VM — so, in a match or a
        /// replay. The panel hides when it isn't.
        internal static bool Active => _live;

        // Every match brings a fresh Lua state, so the agent has to go back
        // in; the hook also catches a VM swapped between two checks, and its
        // marker is a hash of the chunk, so a hot reload with edited Lua
        // replaces the last build's agent rather than leaving it running.
        private static readonly LuaHook Hook = new LuaHook(AgentGlobal, "Camera Utilities render agent", InstallChunk,
            "pcall(function() if " + AgentGlobal + " then " + AgentGlobal + ".restore() end end) " + AgentGlobal + " = nil")
        {
            // A fresh agent starts with everything shown: push the state again.
            Installed = () => _pushed = null,
        };

        private static bool _live;
        private static string _pushed;
        private static float _accum;
        private static string _lastErr;

        /// Whether a state with the health bars hidden has gone in and not been
        /// taken back since: the scale it zeroes is engine-wide and outlives the
        /// VM, so unloading outside a match has to put it back from here.
        private static bool _hidBars;

        // The state chunk, rebuilt only when one of its inputs moves rather
        // than formatted and compared every frame.
        private static string _stateChunk;
        private static int _stateFlags = -1;
        private static float _stateHeight, _stateBarScale;

        internal static void Reset()
        {
            _live = false;
            _pushed = null;
            CameraHeight = -1f;
            // The next match rebuilds its render prefabs from scratch, so
            // whatever draw distance this one was given is gone with it.
            DrawDistance.Forget();
        }

        internal static void Poll(float dt, BepInEx.Logging.ManualLogSource log)
        {
            EnsureLuaBridge();
            // No client VM: the menu, loading, or a finished match. Calling
            // into Lua here would dereference a null state natively.
            if (!LuaReady)
            {
                ShowGameUi();
                if (_live) Reset();
                return;
            }

            // Reading back is on a quarter second; a change of state is not,
            // so a click in the panel reads as instant.
            _accum += dt;
            var due = _accum >= 0.25f;
            if (due) _accum = 0f;

            Hook.Tick();
            _live = Hook.Live;
            if (!_live)
            {
                ShowGameUi();
                return;
            }
            SetGameUiHidden(HideGameUi);

            var want = StateChunk();
            if (!ReferenceEquals(want, _pushed) && RunLua(want))
            {
                _pushed = want;
                _hidBars = HideHealthBars;
            }

            if (!due) return;

            var height = GetLuaGlobal(HeightGlobal);
            if (height != null && float.TryParse(height, NumberStyles.Float, CultureInfo.InvariantCulture, out var h))
            {
                CameraHeight = h;
            }

            var scale = GetLuaGlobal(BarScaleGlobal);
            if (scale != null && float.TryParse(scale, NumberStyles.Float, CultureInfo.InvariantCulture, out var s) && s > 0f)
            {
                _barScale = s;
            }

            var err = GetLuaGlobal(ErrorGlobal);
            if (!string.IsNullOrEmpty(err) && err != _lastErr)
            {
                _lastErr = err;
                log?.LogWarning($"Camera Utilities: the Lua agent reports: {err}");
            }
        }

        /// Puts every flag back and takes the wrapper off `RenderUpdate`, so
        /// unloading the mod (or switching it off on the Mods page) leaves the
        /// client exactly as the game had it.
        internal static void Uninstall()
        {
            Hook.Remove();
            RestoreBarScale();
            ShowGameUi();
            Reset();
        }

        // ---- the game's UI -------------------------------------------------

        // The game's whole UI is SanctuaryUIManager's GameObject, and hiding
        // it (Engine.ToggleUIHUD / SetUIHUDEnabled) is SetActive on it. That
        // object outlives the match. A match that loads while it is inactive
        // builds its order buttons with no Awake run, and the game's own
        // ordersPanel.lua then crashes the client in
        // OrderButtonElement.SetColorTint (null button). So it is only ever
        // hidden while the agent is live, and put back whenever it is not:
        // the match ending, the mod unloading, and before any client Lua load
        // (the patch below, for a restart that never leaves the VM).
        private static bool _hidUi;
        private static bool _uiFailed;

        private static void SetGameUiHidden(bool hide)
        {
            if (!hide && !_hidUi) return;   // never shown by us unless we hid it
            if (_uiFailed) return;
            try
            {
                if (SetUiActive(!hide)) _hidUi = hide;
            }
            catch (System.Exception e)
            {
                _uiFailed = true;
                _log?.LogWarning($"Camera Utilities: could not switch the game's UI ({e.Message}); the GAME UI switch does nothing this session.");
            }
        }

        internal static void ShowGameUi() => SetGameUiHidden(false);

        /// False when there is no UI manager to switch.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static bool SetUiActive(bool active)
        {
            var manager = SanctuaryUI.SanctuaryUIManager.Instance;
            if (manager == null) return false;
            var go = manager.gameObject;
            if (go.activeSelf != active) go.SetActive(active);
            return true;
        }

        internal static void ApplyLoadPatch(HarmonyLib.Harmony harmony)
        {
            harmony.Patch(
                HarmonyLib.AccessTools.Method(typeof(EM.Lua.Client.ClientLuaInterface), nameof(EM.Lua.Client.ClientLuaInterface.Load)),
                prefix: new HarmonyLib.HarmonyMethod(typeof(RenderState), nameof(LoadPrefix)));
        }

        private static void LoadPrefix()
        {
            try { ShowGameUi(); }
            catch { /* never stop the game's own load */ }
        }

        /// The bar scale is an engine global that outlives the match, so a mod
        /// switched off or unloaded on the menu with HideHealthBars on would
        /// leave every later match without bars. With no VM to ask, set it the
        /// way the game's own setter does. In a match the agent's restore has
        /// already put it back and this finds it non-zero.
        private static void RestoreBarScale()
        {
            if (!_hidBars) return;
            _hidBars = false;
            try
            {
                // Moved off DebugManager.data.rendering in build 27277067.
                ref var local = ref EM.Engine.ClientEngine.Data.localEngineData;
                if (local.progressBarScaling <= 0f) local.progressBarScaling = _barScale > 0f ? _barScale : 1f;
            }
            catch (System.Exception e)
            {
                _log?.LogWarning($"Camera Utilities: could not put the health bar scale back ({e.Message}); bars stay hidden until the game resets it.");
            }
        }

        // ---- the Lua side --------------------------------------------------

        private const string AgentGlobal = "__CameraUtils";
        private const string HeightGlobal = "__CameraUtilsHeight";
        private const string ErrorGlobal = "__CameraUtilsErr";
        private const string BarScaleGlobal = "__CameraUtilsBarScale";

        /// The game's own progress bar scale, kept here because the Lua state
        /// it was read from does not survive into the next match but the
        /// engine-side scale it describes does.
        private static float _barScale;

        private static string Lua(bool value) => value ? "true" : "false";

        private static string StateChunk()
        {
            var flags = (int)Icons | (HideIntel ? 1 << 2 : 0) | (HideAttack ? 1 << 3 : 0) | (HideBuild ? 1 << 4 : 0) |
                        (HideOrderLines ? 1 << 5 : 0) | (HidePlannedBuildings ? 1 << 6 : 0) | (HideAlloySpots ? 1 << 7 : 0) |
                        (HideHealthBars ? 1 << 8 : 0);
            if (_stateChunk != null && flags == _stateFlags && HideIconsBelow == _stateHeight && _barScale == _stateBarScale)
                return _stateChunk;
            _stateFlags = flags;
            _stateHeight = HideIconsBelow;
            _stateBarScale = _barScale;

            var inv = CultureInfo.InvariantCulture;
            return _stateChunk = "if __CameraUtils then local S = __CameraUtils " +
                   // Seed the fresh match's agent with the scale we learned in
                   // an earlier one, so a match that starts with bars already
                   // hidden still knows what to put back.
                   (_barScale > 0f ? $"S.barScale = {_barScale.ToString("0.###", inv)} " : "") +
                   $"S.icons = {(int)Icons} S.height = {HideIconsBelow.ToString("0.##", inv)} " +
                   $"S.intel = {Lua(HideIntel)} S.attack = {Lua(HideAttack)} S.build = {Lua(HideBuild)} " +
                   $"S.orders = {Lua(HideOrderLines)} S.ghosts = {Lua(HidePlannedBuildings)} " +
                   $"S.spots = {Lua(HideAlloySpots)} " +
                   $"S.bars = {Lua(HideHealthBars)} " +
                   // Apply straight away rather than waiting for the next
                   // sweep, so a click in the panel reads as instant.
                   "pcall(S.sweep) end"; // lua-check: ok
        }

        // Installed once per VM. `S` is the shared state C# writes into,
        // and the wrapper around rendering.RenderUpdate re-asserts it.
        //
        // - Icons: rendering.UpdateIcons calls Engine.SetIconsRenderingEnabled
        //   every render update from two flags of its own, one of which the
        //   camera controller drives while you hold rotate — so the only
        //   stable place to override it is after that call, hence the wrapper
        //   rather than a flag of theirs we could set.
        // - Range rings: every unit carries one ring per style. The game
        //   writes the per-ring enable only for vision, radar, sonar and
        //   water vision, from sim commands; everything else moves the
        //   per-unit master, which ANDs with it. So the sweep only has to
        //   catch units as they appear, skips any unit already at the wanted
        //   mask, and puts back only the rings it hid. A radar or sonar ring
        //   the game switches on while hidden shows until the next toggle.
        // - Health bars: the per-unit master is rewritten every tick by
        //   ClientUnit:UpdateProgressBars, so the global scale — where 0 means
        //   "do not render" — is the one that sticks.
        // - Game UI: switched from C#, not here (see "the game's UI" above).
        // - Order lines and planned buildings: see the two blocks below.
        private const string InstallChunk =
            "local ok, err = pcall(function() " +
            "  local S = _G.__CameraUtils " +
            "  if not S then " +
            "    S = { icons = 0, height = 100, intel = false, attack = false, build = false, " +
            "          orders = false, ghosts = false, spots = false, bars = false } " +
            "    _G.__CameraUtils = S " +
            "  end " +
            // A unit's rings are keyed by their style name (common/
            // rangeRingStyles.lua) since build 27277067, which dropped the
            // RangeRingMaterial enum they were keyed by before. Vision and
            // WaterVision are left alone: they now draw the fog of war
            // itself, and the game's own SetRangeRingsVisibility keeps them.
            "  local INTEL = { Radar = 1, Sonar = 1, IntelOmni = 1, IntelCounter = 1 } " +
            "  local ATTACK = { DirectFire = 1, IndirectFire = 1, AntiAir = 1, AntiNaval = 1, AttackCounter = 1 } " +
            "  local BUILD = { Build = 1, Engineering = 1 } " +
            "  local EMPTY = {} " +
            // Weak keys, so a dead unit takes its entry with it.
            "  S.applied = S.applied or setmetatable({}, { __mode = 'k' }) " +
            "  S.hidRings = S.hidRings or setmetatable({}, { __mode = 'k' }) " +
            "  S.hiddenGhosts = S.hiddenGhosts or setmetatable({}, { __mode = 'k' }) " +
            // The marker on an undeveloped alloy deposit. The table is created
            // once per match and mutated in place as spots are registered, so
            // holding it is enough to see every spot that ever appears.
            "  local resourceSpots = Import('common/resourceSpot.lua').resourceSpots " +
            "  S.sweep = function() " +
            "    local mask = (S.intel and 1 or 0) + (S.attack and 2 or 0) + (S.build and 4 or 0) " +
            // Nothing hidden and nothing left to put back: skip the ghost test
            // entirely rather than asking every unit its build progress.
            "    local ghostSweep = S.ghosts or next(S.hiddenGhosts) ~= nil " +
            "    local focus = ghostSweep and GetFocusArmy() or nil " +
            // Nothing hidden now and nothing at the last full walk either: no
            // unit needs a ring written, so the walk is skipped. A unit that
            // appears meanwhile stays unmarked, which the next walk with
            // something hidden treats as untouched — the same as marked 0.
            "    local walk = ghostSweep or mask ~= 0 or S.sweptMask ~= 0 " +
            "    if walk then S.sweptMask = mask end " +
            "    for _, u in pairs(walk and __Entities.Units or EMPTY) do " +
            "      local rings = u.rangeRings " +
            "      local was = S.applied[u] " +
            "      if rings and was ~= mask then " +
            // Nothing to hide and never touched: leave the unit alone rather
            // than writing back the state it already has.
            "        if mask ~= 0 or was ~= nil then " +
            // Only rings in the three sets, only one that is on now is hidden,
            // and only one hidden here is put back: the game switches rings
            // off itself (vision, radar, sonar and water vision follow sim
            // commands), and writing one of those back on would draw it.
            "          for style, ring in pairs(rings) do " +
            "            if ring.SetEnabled and ring.GetEnabled and (INTEL[style] or ATTACK[style] or BUILD[style]) then " +
            "              local hide = (INTEL[style] and S.intel) or (ATTACK[style] and S.attack) " +
            "                        or (BUILD[style] and S.build) " +
            "              if hide and not S.hidRings[ring] then " +
            "                if ring:GetEnabled() then ring:SetEnabled(false) S.hidRings[ring] = true end " +
            "              elseif not hide and S.hidRings[ring] then " +
            "                ring:SetEnabled(true) S.hidRings[ring] = nil " +
            "              end " +
            "            end " +
            "          end " +
            "        end " +
            "        S.applied[u] = mask " +
            "      end " +
            // A building that is queued but not started is a real client unit
            // with no build progress — a placement ghost — so hiding its
            // renderer takes the outline off the map. Only ever hide one that
            // is ours (or everything, when observing) and is on screen now,
            // and only ever re-show one we hid ourselves: writing the renderer
            // back on for a unit the game had hidden would reveal it.
            "      if ghostSweep then " +
            "        local isGhost = u.IsPlacementGhost and u:IsPlacementGhost() " +
            "        if S.ghosts then " +
            "          if isGhost and not S.hiddenGhosts[u] and (focus == -1 or IsFocused(u.armyId)) then " +
            "            local _, on = Engine.GetRendererEnabled(u.localId) " +
            "            if on then Engine.SetRendererEnabled(u.localId, false) S.hiddenGhosts[u] = true end " +
            "          end " +
            "        elseif S.hiddenGhosts[u] then " +
            // Once it starts building the game takes the renderer back itself
            // (OnPromoteToUnit), so only a still-queued one needs putting back.
            "          if isGhost then Engine.SetRendererEnabled(u.localId, true) end " +
            "          S.hiddenGhosts[u] = nil " +
            "        end " +
            "      end " +
            "    end " +
            // The bar scale is the one thing here that is an engine global
            // rather than per-match state: it survives into the next match,
            // while this table does not. So reconcile against the live value
            // every sweep instead of trusting a remembered "already hidden",
            // and never take 0 for the game's own scale — a match that starts
            // with it still zeroed would otherwise record 0 as the value to
            // restore, and Lua counts 0 as true, so `or 1` does not catch it.
            // Hiding goes through the spot's own setter, which no-ops once it
            // is already off, so re-asserting each sweep costs nothing and
            // catches spots registered later. Showing hands the decision back
            // to the game's own RecalculateRendering rather than forcing them
            // on, because a spot with an extractor built on it stays hidden.
            "    if S.spots or S.spotsHidden then " +
            "      for _, spot in pairs(resourceSpots) do " +
            "        if spot.SetVisualMarkerEnabled then " +
            "          if S.spots then spot:SetVisualMarkerEnabled(false) " +
            "          else spot:RecalculateRendering() end " +
            "        end " +
            "      end " +
            "      S.spotsHidden = S.spots " +
            "    end " +
            "    local _, barScale = Engine.GetProgressBarScaling() " +
            "    if barScale then " +
            "      if barScale > 0 then " +
            // Any non-zero scale is a real one, whoever set it, so adopt it as
            // the thing to put back rather than pinning whatever we remember.
            "        S.barScale = barScale " +
            "        if S.bars then Engine.SetProgressBarScaling(0) end " +
            "      elseif not S.bars then " +
            // Zeroed without us asking, so it is ours to undo — including a
            // match that inherited the zero from the last one, which is why
            // the live 0 is never read back as the scale to restore.
            "        Engine.SetProgressBarScaling(S.barScale and S.barScale > 0 and S.barScale or 1) " +
            "      end " +
            "      _G." + BarScaleGlobal + " = tostring(S.barScale or '') " +
            "    end " +
                        "    _G." + HeightGlobal + " = string.format('%.0f', Engine.GetCameraWorldSpaceHeight()) " +
            "  end " +
            "  local tick = function() " +
            "    if S.icons == 2 then " +
            "      Engine.SetIconsRenderingEnabled(false) " +
            "    elseif S.icons == 1 then " +
            "      Engine.SetIconsRenderingEnabled(Engine.GetCameraWorldSpaceHeight() >= S.height) " +
            "    end " +
            // The sweep walks every unit, so it runs on a quarter second of
            // real time, whatever the frame rate; the icon check above is per
            // frame because it is two engine calls and has to follow the
            // camera without lagging it.
            "    local now = Engine.GetCurrentRealtimeInSeconds() " +
            "    if now >= (S.nextSweep or 0) then S.nextSweep = now + 0.25 S.sweep() end " +
            "  end " +
            "  local rendering = Import('client/rendering/rendering.lua') " +
            "  S.origRenderUpdate = S.origRenderUpdate or rendering.RenderUpdate " +
            "  local orig = S.origRenderUpdate " +
            "  rendering.RenderUpdate = function(...) " +
            "    orig(...) " +
            "    local ok2, err2 = pcall(tick) " +
            "    if not ok2 then _G." + ErrorGlobal + " = tostring(err2) end " +
            "  end " +
            // Order lines and markers: the manager redraws them from scratch
            // every tick in UpdateOrderDraw, which clears the last tick's prefabs
            // first and then draws either every army's orders (while the
            // append key is held) or the selected units' own. So the way to
            // draw none without leaving the last tick's behind is to let its
            // own draw run with the all-armies view off and nothing selected —
            // it clears, finds nothing to draw, and stops. SetOrderDraw is
            // wrapped only to remember what the append key last asked for, so
            // it can be handed straight back.
            "  local orders = Import('client/managers/orders/clientOrderManager.lua') " +
            "  local selection = Import('client/input/selectionSystem.lua') " +
            "  S.ordersWanted = S.ordersWanted or false " +
            "  S.origUpdateOrderDraw = S.origUpdateOrderDraw or orders.UpdateOrderDraw " +
            "  S.origSetOrderDraw = S.origSetOrderDraw or orders.SetOrderDraw " +
            "  local nothingSelected = function() return {} end " +
            "  orders.SetOrderDraw = function(v) S.ordersWanted = v and true or false S.origSetOrderDraw(v) end " +
            "  orders.UpdateOrderDraw = function(...) " +
            "    if not S.orders then return S.origUpdateOrderDraw(...) end " +
            "    S.origSetOrderDraw(false) " +
            "    local origSelected = selection.GetSelectedUnits " +
            "    selection.GetSelectedUnits = nothingSelected " +
            "    local ok2, err2 = pcall(S.origUpdateOrderDraw, ...) " +
            "    selection.GetSelectedUnits = origSelected " +
            "    S.origSetOrderDraw(S.ordersWanted) " +
            "    if not ok2 then _G." + ErrorGlobal + " = tostring(err2) end " +
            "  end " +
            "  S.restore = function() " +
            "    pcall(function() Import('client/rendering/rendering.lua').RenderUpdate = S.origRenderUpdate end) " + // lua-check: ok
            "    pcall(function() " + // lua-check: ok
            "      local om = Import('client/managers/orders/clientOrderManager.lua') " +
            "      om.UpdateOrderDraw = S.origUpdateOrderDraw " +
            "      om.SetOrderDraw = S.origSetOrderDraw " +
            "      S.origSetOrderDraw(S.ordersWanted) " +
            "    end) " +
            "    S.icons = 0 S.intel = false S.attack = false S.build = false " +
            "    S.orders = false S.ghosts = false S.spots = false S.bars = false " +
            "    pcall(S.sweep) " + // lua-check: ok
            "    _G.__CameraUtils = nil " +
            "  end " +
            "  _G." + ErrorGlobal + " = '' " +
            "end) " +
            // Raised rather than only logged, so the hook sees the failure and
            // retries on its back-off instead of marking it installed.
            "if not ok then error('CameraUtilities: agent install failed: ' .. tostring(err)) end";
    }
}
