using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using UnityEngine;
using static SanctuaryHud.HudCore;

namespace SanctuaryHud
{
    // Build Spacing's keys, here beside every other key, and only while Build
    // Spacing runs: with it off (or not installed) the section is gone from
    // the Mods page and nothing of it is bound.
    //
    // Build Spacing steps the gap on modifier + scroll (Shift by default).
    // This moves that modifier (__BldSpcWheel, read by Build Spacing at each
    // scroll) and adds a key for a tile more and one for a tile less, which
    // call Build Spacing's __BldSpc.Step. A keyboard key goes into the
    // Construction group like the build roles, and falls through to what it
    // did before outside build mode. The mouse's side buttons never reach the
    // game's Lua (InputManager.OnInputEvent passes only left, right and
    // middle), so they are read here from the Input System and sent in.
    public partial class BuildHotkeysPlugin
    {
        private const string SpacingGuid = "com.sanctuarydb.buildspacing";
        /// The first Build Spacing with __BldSpc.Step and __BldSpcWheel.
        private static readonly Version SpacingMinVersion = new Version(0, 3, 0);
        private const string SpacingSection = "BuildSpacing";
        private static readonly string[] WheelModifiers = { "Shift", "Ctrl", "Alt", "Off" };

        /// The side buttons, by the names the Input System's Mouse gives them.
        private static readonly HashSet<string> SideButtons =
            new HashSet<string>(StringComparer.Ordinal) { "ForwardButton", "BackButton" };

        private ConfigEntry<string> _cfgSpacingMore;
        private ConfigEntry<string> _cfgSpacingLess;
        private ConfigEntry<string> _cfgSpacingWheel;
        private bool _spacingRunning;
        private float _spacingPoll = 1f;

        /// A side button bound to a step: the modifiers named must be held,
        /// and Shift and Alt may be held on top, as for a keyboard key here.
        private sealed class SideKey
        {
            internal bool Forward;
            internal bool Ctrl, Shift, Alt;
            internal int Step;
        }

        private List<SideKey> _sideKeys = new List<SideKey>();
        private bool _forwardWas, _backWas;
        private bool _sideBroken;

        private const string StepUpChunk = "if __BldSpc and __BldSpc.Step then __BldSpc.Step(1) end";
        private const string StepDownChunk = "if __BldSpc and __BldSpc.Step then __BldSpc.Step(-1) end";

        /// Once a second: whether Build Spacing is running, and the section
        /// bound or unbound to match. Then, every frame, the side buttons.
        private void TickSpacing()
        {
            _spacingPoll += Time.unscaledDeltaTime;
            if (_spacingPoll >= 1f)
            {
                _spacingPoll = 0f;
                var running = SpacingRunning();
                if (running != _spacingRunning)
                {
                    _spacingRunning = running;
                    if (running) BindSpacing(); else UnbindSpacing();
                    _chunkDirty = true;
                }
            }

            if (!_spacingRunning || _sideKeys.Count == 0 || _sideBroken) return;
            // Its own call, so an Input System this build lacks fails here,
            // once, and not every frame.
            try { PollSideButtons(); }
            catch (Exception e)
            {
                _sideBroken = true;
                Logger.LogWarning($"Build hotkeys: can't read the mouse's side buttons ({e.GetType().Name}: {e.Message}); " +
                                  "Build spacing keys on them are off until the game restarts.");
            }
        }

        /// Build Spacing's plugin among the loader's (they share its object),
        /// switched on and new enough for the keys to have something to call.
        private bool SpacingRunning()
        {
            foreach (var plugin in GetComponents<BaseUnityPlugin>())
            {
                if (plugin == null || plugin == this || !plugin.enabled) continue;
                var meta = plugin.GetType().GetCustomAttributes(typeof(BepInPlugin), false).OfType<BepInPlugin>().FirstOrDefault();
                if (meta != null && meta.GUID == SpacingGuid) return meta.Version >= SpacingMinVersion;
            }
            return false;
        }

        private void BindSpacing()
        {
            _cfgSpacingWheel = Config.Bind(SpacingSection, "WheelModifier", "Shift",
                new ConfigDescription(
                    "What to hold while scrolling, with a building picked to place, to space out the line instead of zooming: " +
                    "Shift, Ctrl or Alt. Off leaves the wheel to zoom and the spacing to the two keys.",
                    new AcceptableValueList<string>(WheelModifiers)));
            _cfgSpacingMore = Config.Bind(SpacingSection, "MoreSpacingKey", "ForwardButton",
                "With a building picked to place, leaves one more empty tile between buildings dragged in a line. " +
                "Hotkey in the game's own format, e.g. Ctrl-Equals, or ForwardButton / BackButton for the mouse's side " +
                "buttons. Outside build mode the key does whatever it did before. Blank to unbind.");
            _cfgSpacingLess = Config.Bind(SpacingSection, "LessSpacingKey", "BackButton",
                "With a building picked to place, takes one empty tile away between buildings dragged in a line. " +
                "Hotkey in the game's own format, e.g. Ctrl-Minus, or ForwardButton / BackButton for the mouse's side " +
                "buttons. Outside build mode the key does whatever it did before. Blank to unbind.");
            Logger.LogInfo("Build hotkeys: Build Spacing is running; its keys are in the Build spacing section.");
        }

        /// Takes the section off the Mods page. The values go back to the
        /// file's unbound entries, so they are saved as they were and the next
        /// bind picks them up; where that can't be reached, the settings stay
        /// listed rather than lose what was set.
        private void UnbindSpacing()
        {
            var entries = new ConfigEntryBase[] { _cfgSpacingWheel, _cfgSpacingMore, _cfgSpacingLess };
            _sideKeys = new List<SideKey>();
            if (entries.Any(e => e == null)) return;
            var orphans = typeof(ConfigFile)
                .GetProperty("OrphanedEntries", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)?
                .GetValue(Config) as Dictionary<ConfigDefinition, string>;
            if (orphans == null) return;
            foreach (var e in entries)
            {
                orphans[e.Definition] = e.GetSerializedValue();
                Config.Remove(e.Definition);
            }
            _cfgSpacingWheel = _cfgSpacingMore = _cfgSpacingLess = null;
            Logger.LogInfo("Build hotkeys: Build Spacing stopped; its keys are off.");
        }

        /// The keyboard bindings for the install chunk ("{hk=..,step=..}"
        /// entries), the wheel modifier as a Lua value, and the side buttons
        /// for PollSideButtons. Nothing while Build Spacing isn't running.
        private void SpacingForChunk(out List<string> entries, out string wheel)
        {
            entries = new List<string>();
            wheel = "nil";
            var side = new List<SideKey>();
            _sideKeys = side;
            if (!_spacingRunning || _cfgSpacingMore == null) return;

            var mod = (_cfgSpacingWheel.Value ?? "").Trim();
            wheel = Quote(WheelModifiers.Contains(mod) ? mod : "Shift");
            if (mod != "Shift") _installLog.Add($"{mod}-scroll -> build spacing (wheel)");

            var taken = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (cfg, name, step) in new[] { (_cfgSpacingMore, "MoreSpacingKey", 1), (_cfgSpacingLess, "LessSpacingKey", -1) })
            {
                if (string.IsNullOrWhiteSpace(cfg.Value)) continue;
                if (!TryBindings(cfg.Value, name, out var key, out var bindings, side: true)) continue;
                if (!taken.Add(key))
                {
                    Logger.LogWarning($"Build hotkeys: {name} = '{cfg.Value}' is also the other spacing key. Ignored.");
                    continue;
                }
                var baseKey = key.Substring(key.LastIndexOf('-') + 1);
                if (SideButtons.Contains(baseKey))
                {
                    side.Add(new SideKey
                    {
                        Forward = baseKey == "ForwardButton",
                        Ctrl = key.Contains("Ctrl-"), Shift = key.Contains("Shift-"), Alt = key.Contains("Alt-"),
                        Step = step,
                    });
                }
                else
                {
                    foreach (var b in bindings)
                        entries.Add("{hk=" + Quote(b.Hotkey) + ",step=" + step + "}");
                }
                _installLog.Add($"{key} -> build spacing {(step > 0 ? "+1" : "-1")}");
            }
        }

        /// A side button going down, sent in as a step. The press is tracked
        /// here rather than with wasPressedThisFrame, which depends on when
        /// the game has the Input System update.
        private void PollSideButtons()
        {
            var mouse = UnityEngine.InputSystem.Mouse.current;
            if (mouse == null) return;
            var forward = mouse.forwardButton.isPressed;
            var back = mouse.backButton.isPressed;
            var forwardDown = forward && !_forwardWas;
            var backDown = back && !_backWas;
            _forwardWas = forward;
            _backWas = back;
            if (!forwardDown && !backDown) return;
            if (!LuaReady || MenuOpen(countResult: false)) return;

            var ctrl = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
            var shift = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);
            var alt = Input.GetKey(KeyCode.LeftAlt) || Input.GetKey(KeyCode.RightAlt) || Input.GetKey(KeyCode.AltGr);
            foreach (var k in _sideKeys)
            {
                if (!(k.Forward ? forwardDown : backDown)) continue;
                if (k.Ctrl != ctrl || (k.Shift && !shift) || (k.Alt && !alt)) continue;
                RunLua(k.Step > 0 ? StepUpChunk : StepDownChunk);
                return;
            }
        }
    }
}
