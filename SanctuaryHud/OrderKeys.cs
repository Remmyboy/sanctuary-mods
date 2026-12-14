using System.Collections.Generic;
using UnityEngine;
using static SanctuaryHud.HudCore;

namespace SanctuaryHud
{
    // The hotkey on each order button in the orders row. Read from the
    // input system's live map (LoadedActionMap) rather than the defaults in
    // inputActions.lua, so a key Build Hotkeys moved shows where it is now.
    // LoadedActionMap holds a shallow copy of an action's defaultActions under
    // each of its keys, so a key belongs to an action when they share the
    // press function. Of an action's keys the one with the fewest modifiers
    // is shown: H, not Shift-H (the append variant); Alt-P, not Alt-Shift-P.
    internal static class OrderKeys
    {
        private const string Global = "__HudOrderKeys";

        private const string Chunk =
            "local ok, res = pcall(function() " +
            "  local IS = Import('client/input/inputSystem.lua') " +
            "  local IA = Import('client/input/inputActions.lua').InputActions " +
            "  local lam = IS.LoadedActionMap and IS.LoadedActionMap.Orders " +
            "  local ia = IA and IA.Orders " +
            "  if type(lam) ~= 'table' or type(ia) ~= 'table' then return '' end " +
            "  local out = {} " +
            "  for name, data in pairs(ia) do " +
            "    local da = type(data) == 'table' and data.defaultActions " +
            "    if type(da) == 'table' and da.press then " +
            "      local best, bestN " +
            "      for hk, entry in pairs(lam) do " +
            "        if type(entry) == 'table' and entry.press == da.press then " +
            "          local _, n = string.gsub(hk, '%-', '') " +
            "          if not best or n < bestN or (n == bestN and #hk < #best) then best, bestN = hk, n end " +
            "        end " +
            "      end " +
            "      if best then out[#out + 1] = name .. '=' .. best end " +
            "    end " +
            "  end " +
            "  return table.concat(out, ';') " +
            "end) " +
            "_G." + Global + " = ok and res or ''";

        /// The orders row names a button by its icon; this is the action in
        /// the Orders input group that does the same. Move and harvest have no
        /// key of their own (move is the right-click).
        private static readonly Dictionary<string, string> ActionByOrder = new Dictionary<string, string>
        {
            ["stop"] = "OrderStop",
            ["attack"] = "OrderAttack",
            ["attack_move"] = "OrderAttackMove",
            ["repair"] = "OrderRepair",
            ["assist"] = "OrderAssist",
            ["capture"] = "OrderCapture",
            ["patrol"] = "OrderPatrol",
            ["dock"] = "OrderLoad",
            ["transport"] = "OrderUnload",
            ["pause"] = "TogglePause",
            ["surface_dive"] = "ToggleSurfaceDive",
        };

        private static readonly Dictionary<string, string> _byAction = new Dictionary<string, string>();
        private static string _raw;
        private static float _next;

        /// From the row's tick, while it stands in for the panel: re-reads the
        /// map every couple of seconds (a new match, or keys moved meanwhile).
        internal static void Poll()
        {
            if (Time.unscaledTime < _next) return;
            _next = Time.unscaledTime + 2f;
            if (!RunLua(Chunk)) return;
            var raw = GetLuaGlobal(Global);
            if (raw == null || raw == _raw) return;
            _raw = raw;
            _byAction.Clear();
            foreach (var pair in raw.Split(';'))
            {
                var eq = pair.IndexOf('=');
                if (eq > 0) _byAction[pair.Substring(0, eq)] = Display(pair.Substring(eq + 1));
            }
        }

        /// The key to show on an order's button, or null for none.
        internal static string For(string orderKey)
        {
            if (orderKey == null || !ActionByOrder.TryGetValue(orderKey, out var action)) return null;
            return _byAction.TryGetValue(action, out var key) ? key : null;
        }

        /// "Alt-P" as "Alt+P", "Digit1" as "1".
        private static string Display(string hotkey)
        {
            var parts = hotkey.Split('-');
            for (var i = 0; i < parts.Length; i++)
            {
                var p = parts[i];
                if (p.StartsWith("Digit") && p.Length > 5) parts[i] = p.Substring(5);
            }
            return string.Join("+", parts);
        }
    }
}
