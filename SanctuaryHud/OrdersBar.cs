using System;
using System.Collections.Generic;
using System.Linq;
using BepInEx.Configuration;
using SanctuaryUI;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using static SanctuaryHud.HudCore;

namespace SanctuaryHud
{
    // The orders panel, bottom left. The game draws all twenty-one order
    // buttons for any selection and dims the ones that don't apply. Since
    // 0.0.1.22 move, attack, patrol, assist, repair, capture and unload
    // enter an order mode (the next click on the map issues it); harvest
    // only warns, and Load and Stop are broken in the game's Lua
    // (OrderButtons fixes both). The toggles flip as before.
    //
    // With this on, the game's panel is made invisible (PanelConceal) and a
    // compact row stands in its place on the HUD canvas: only the orders the
    // selection can take, each a clone of the game's own button (OrderTile)
    // wearing its icon, colour and glow, mirroring the concealed one and
    // passing it every click so whatever Lua hung on it runs unchanged.
    internal static class OrdersBar
    {
        internal static ConfigEntry<bool> Enabled, HideInert, ShowKeys;

        internal static void Bind(ConfigFile config)
        {
            Enabled = config.Bind("BottomPanels", "OrdersRow", true,
                "Replace the game's orders panel (bottom left) with a compact row showing only the orders the selected units can take, " +
                "using the game's own icons. The game's panel comes back whenever the overlay is hidden or the mod is unloaded.");
            HideInert = config.Bind("BottomPanels", "HideUnwiredOrders", true,
                "Keep the row short: leave out move, attack, attack move, assist, repair, capture and harvest, which are " +
                "right-clicks and hotkeys anyway (harvest does nothing yet). Stop, patrol, load, unload and the toggles — submerge, " +
                "pause, repeat build, shield, intel, production — stay.");
            ShowKeys = config.Bind("BottomPanels", "OrderHotkeys", true,
                "Show each order's hotkey in the corner of its button in the orders row. Read from the game's live key bindings, " +
                "so a key moved with Build Hotkeys shows where it is now.");
        }

        // ---- the game's panel -------------------------------------------------

        private static readonly PanelConceal _conceal = new PanelConceal();

        private static OrdersPanelUI FindPanel()
        {
            try
            {
                var ui = SanctuaryUIManager.Instance;
                if (ui == null) return null;
                return ui.TryGetPanel(UIPanelType.Orders, out var panel) ? panel as OrdersPanelUI : null;
            }
            catch
            {
                return null;
            }
        }

        /// From Update. Conceals the game's panel while the row is standing
        /// in for it, and gives it back otherwise.
        private static OrdersPanelUI _described;

        internal static void Tick(bool hudShowing)
        {
            var want = hudShowing && InMatch && Enabled.Value && !PanelConceal.Unavailable;
            var panel = InMatch ? FindPanel() : null;
            // Once per panel (a new match brings a new one), whether or not
            // the row is standing in for it: what the game's panel holds.
            if (panel != null && panel != _described)
            {
                _described = panel;
                Describe(panel);
            }
            _conceal.Apply(want ? panel : null);
            if (want && panel != null && ShowKeys.Value) OrderKeys.Poll();
            try
            {
                SyncRow(want ? panel : null);
            }
            catch (Exception e)
            {
                if (!_syncLogged)
                {
                    _syncLogged = true;
                    _log?.LogWarning($"Orders row could not be laid out (logged once): {e}");
                }
                _bar?.Show(false);
            }
        }

        internal static void Shutdown()
        {
            _conceal.Release();
            _bar?.Destroy();
            _bar = null;
            _nameBySprite.Clear();
            OrderTile.ReleaseGlyphs();
        }

        // ---- the buttons -------------------------------------------------------

        // The Lua's element table, in order (client/ui/ordersPanel.lua): the
        // fallback for naming a button whose icon sprite carries no name.
        private static readonly string[] ByIndex =
        {
            "shield", "alloys", "spr", "stealth", "surface_dive", "dock", "transport",
            "manual_fire_01", "manual_fire_02", "harvest", "capture", "repair", "pause", "repeat_build",
            "target_priority", "move", "attack_move", "attack", "patrol", "assist", "stop",
        };

        /// The buttons the row shows with HideUnwiredOrders on: the ones with
        /// no right-click or hotkey doing the same. Keyed by icon, so "dock"
        /// is Load and "transport" is Unload. Patrol has no right-click,
        /// only Alt-P (build 26907462 made it work).
        private static readonly HashSet<string> Wired = new HashSet<string>
        {
            "stop", "patrol", "repeat_build", "pause", "shield", "spr", "alloys", "stealth", "surface_dive", "dock", "transport",
        };

        private static readonly Dictionary<string, string> Labels = new Dictionary<string, string>
        {
            ["spr"] = "INTEL",
            ["alloys"] = "PRODUCTION",
            ["stealth"] = "COUNTER INTEL",
            ["surface_dive"] = "SUBMERGE",
            ["dock"] = "LOAD",
            ["transport"] = "UNLOAD",
            ["manual_fire_01"] = "MANUAL FIRE 1",
            ["manual_fire_02"] = "MANUAL FIRE 2",
        };

        /// One button on show this frame. A struct, so reading the panel
        /// every frame allocates nothing.
        private struct OrderButton
        {
            public OrderButtonElement Element;
            public OrderName Name;
            public bool Active;
        }

        /// An order's key and how the row names it, made once per key.
        private sealed class OrderName
        {
            public string Key, Label, LabelOn;
        }

        private static readonly List<OrderButton> _row = new List<OrderButton>();
        private static readonly PanelChildren<OrderButtonElement, Button> _children = new PanelChildren<OrderButtonElement, Button>();
        private static readonly Dictionary<Sprite, OrderName> _nameBySprite = new Dictionary<Sprite, OrderName>();
        private static readonly Dictionary<string, OrderName> _nameByKey = new Dictionary<string, OrderName>();

        /// The order a sprite names ("icon_order_stop" is "stop"), or null
        /// when its name says nothing.
        private static string KeyFromSprite(Sprite sprite)
        {
            var name = sprite != null ? sprite.name ?? "" : "";
            const string prefix = "icon_order_";
            var at = name.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
            if (at < 0) return null;
            var key = name.Substring(at + prefix.Length).ToLowerInvariant();
            var dot = key.IndexOf('.');
            if (dot >= 0) key = key.Substring(0, dot);
            if (key.EndsWith("(clone)")) key = key.Substring(0, key.Length - 7).Trim();
            return key.Length > 0 ? key : null;
        }

        private static string KeyByIndex(int index) => index < ByIndex.Length ? ByIndex[index] : "order" + index;

        private static string KeyOf(OrderButtonElement element, int index) =>
            KeyFromSprite(element.icon != null ? element.icon.sprite : null) ?? KeyByIndex(index);

        private static string LabelOf(string key) =>
            Labels.TryGetValue(key, out var label) ? label : key.Replace('_', ' ').ToUpperInvariant();

        private static OrderName NameFor(string key)
        {
            if (!_nameByKey.TryGetValue(key, out var name))
            {
                var label = LabelOf(key);
                _nameByKey[key] = name = new OrderName { Key = key, Label = label, LabelOn = label + "  ·  ON" };
            }
            return name;
        }

        /// The order's name, worked out once per icon sprite; a sprite whose
        /// name says nothing is remembered as such, and the button's place
        /// in the panel names it.
        private static OrderName NameOf(OrderButtonElement element, int index)
        {
            var sprite = element.icon != null ? element.icon.sprite : null;
            if (sprite == null) return NameFor(KeyByIndex(index));
            if (!_nameBySprite.TryGetValue(sprite, out var name))
            {
                var key = KeyFromSprite(sprite);
                _nameBySprite[sprite] = name = key != null ? NameFor(key) : null;
            }
            return name ?? NameFor(KeyByIndex(index));
        }

        /// Reads the game's panel: every button that is on and enabled for
        /// the current selection, in the panel's order.
        private static void Collect(OrdersPanelUI panel, bool hideInert)
        {
            _row.Clear();
            var container = panel.elementContainer;
            if (container == null) return;
            var index = 0;
            for (var i = 0; i < container.childCount; i++)
            {
                var child = container.GetChild(i);
                var (element, button) = _children.Get(container, child);
                if (element == null) continue;
                var at = index++;
                // The panel pools buttons it isn't using by scaling them to
                // nothing; the game dims the rest by making them non-interactable.
                if (!child.gameObject.activeInHierarchy || child.localScale.x < 0.5f) continue;
                if (button == null || !button.interactable) continue;
                var name = NameOf(element, at);
                if (hideInert && !Wired.Contains(name.Key)) continue;
                _row.Add(new OrderButton
                {
                    Element = element,
                    Name = name,
                    // SetColorTint gives the frame an alpha of 1/255 at rest
                    // and 1 while the toggle is on; SetActive swaps between them.
                    Active = button.colors.normalColor.a > 0.5f,
                });
            }
        }

        // ---- the row ----------------------------------------------------------------

        private const float Gap = 8f;

        private static OrderRow _bar;
        private static bool _syncLogged;

        /// From Update, after the conceal. Builds the row on the HUD canvas
        /// the first time, fills it from the game's panel, and puts it where
        /// the game's panel sits.
        private static void SyncRow(OrdersPanelUI panel)
        {
            if (panel == null || !panel.IsVisible)
            {
                _bar?.Show(false);
                return;
            }
            var root = HudCanvas.Ensure(panel);
            if (root == null) return;
            if (_bar == null || !_bar.Alive) _bar = OrderRow.Create(root, "Orders row");

            Collect(panel, HideInert.Value);
            if (_row.Count == 0)
            {
                _bar.Show(false);
                return;
            }

            var s = BottomDock.Scale;
            _bar.Show(true);
            _bar.Sync(panel, _row, s);
            // The bottom of the left column; the card stands on it.
            _bar.Place(BottomDock.Origin);
            BottomDock.Column(_bar.Width, _bar.Height);
        }

        /// After the card has placed itself: the row takes the column's
        /// width, and the dock its rectangle.
        internal static void FitColumn()
        {
            if (_bar == null || !_bar.Showing) return;
            _bar.SetWidth(BottomDock.ColumnWidth);
            BottomDock.Add(new Rect(BottomDock.Origin.x, BottomDock.Origin.y, _bar.Width, _bar.Height), _bar.Rect);
        }

        /// The order buttons (OrderTile) on a plate, one line.
        private sealed class OrderRow
        {
            private RectTransform _rect;
            private SanctuaryPanelUI _panel;
            private readonly List<OrderTile> _tiles = new List<OrderTile>();
            private readonly List<OrderButtonElement> _shown = new List<OrderButtonElement>();
            /// How many of the tiles are standing for buttons, from the first.
            private int _used;
            private bool _dirty = true;
            private float _scale = -1f;
            private float _cloneFailedAt = -1f;

            internal bool Alive => _rect != null;
            internal RectTransform Rect => _rect;
            internal bool Showing => _rect != null && _rect.gameObject.activeSelf;
            internal float Width => _rect != null ? _rect.rect.width * _rect.localScale.x : 0f;
            internal float Height => _rect != null ? _rect.rect.height * _rect.localScale.y : 0f;

            /// The column is never narrower than the game's own panels.
            private const float MinWidth = 528f;

            internal static OrderRow Create(RectTransform root, string name)
            {
                var rt = HudCanvas.Plate(root, name);
                var group = rt.gameObject.AddComponent<HorizontalLayoutGroup>();
                group.padding = new RectOffset((int)TileRow.Pad, (int)TileRow.Pad, (int)TileRow.Pad, (int)TileRow.Pad);
                group.spacing = Gap;
                group.childAlignment = TextAnchor.MiddleLeft;
                group.childControlWidth = true;
                group.childControlHeight = true;
                group.childForceExpandWidth = false;
                group.childForceExpandHeight = false;
                // Sized here, not to its contents: a row's height, the column's width.
                rt.sizeDelta = new Vector2(MinWidth, BottomDock.RowHeight);
                rt.gameObject.SetActive(false);
                return new OrderRow { _rect = rt };
            }

            internal void Show(bool showing)
            {
                if (_rect == null || _rect.gameObject.activeSelf == showing) return;
                _rect.gameObject.SetActive(showing);
                if (showing) _dirty = true;
            }

            internal void Place(Vector2 bottomLeft)
            {
                if (_rect != null) _rect.anchoredPosition = bottomLeft;
            }

            /// The plate's width on the canvas (its scale included), never
            /// less than its buttons need.
            internal void SetWidth(float width)
            {
                if (_rect == null) return;
                var unscaled = Mathf.Max(width / Mathf.Max(_rect.localScale.x, 0.01f), LayoutUtility.GetPreferredWidth(_rect), MinWidth);
                if (Mathf.Abs(_rect.sizeDelta.x - unscaled) > 0.5f) _rect.sizeDelta = new Vector2(unscaled, BottomDock.RowHeight);
            }

            internal void Destroy()
            {
                if (_rect != null) UnityEngine.Object.Destroy(_rect.gameObject);
                _rect = null;
                _tiles.Clear();
                _shown.Clear();
                _used = 0;
            }

            internal void Sync(SanctuaryPanelUI panel, List<OrderButton> buttons, float scale)
            {
                if (_rect == null) return;
                if (panel != _panel)
                {
                    _panel = panel;
                    foreach (var tile in _tiles) if (tile != null) UnityEngine.Object.Destroy(tile.gameObject);
                    _tiles.Clear();
                    _shown.Clear();
                    _used = 0;
                    _cloneFailedAt = -1f;
                    _dirty = true;
                }
                if (scale != _scale)
                {
                    _scale = scale;
                    _rect.localScale = new Vector3(scale, scale, 1f);
                    _dirty = true;
                }
                if (_dirty) HudCanvas.PlateStyle(_rect, false);

                var same = buttons.Count == _shown.Count;
                for (var i = 0; same && i < buttons.Count; i++) same = buttons[i].Element == _shown[i];
                // A button that would not clone is tried again after a
                // pause, not every frame.
                if (same && _cloneFailedAt >= 0f && Time.unscaledTime >= _cloneFailedAt + 5f) same = false;
                if (!same)
                {
                    _dirty = true;
                    _cloneFailedAt = -1f;
                    // What was asked for, whether or not every tile cloned:
                    // tile i stands for button i, up to the first that failed.
                    _shown.Clear();
                    foreach (var button in buttons) _shown.Add(button.Element);
                    foreach (var tile in _tiles) if (tile != null && tile.gameObject.activeSelf) tile.gameObject.SetActive(false);
                    _used = 0;
                    var sibling = 1;   // after the hairline
                    for (var i = 0; i < buttons.Count; i++)
                    {
                        while (_used < _tiles.Count && _tiles[_used] == null) _tiles.RemoveAt(_used);
                        OrderTile tile;
                        if (_used < _tiles.Count) tile = _tiles[_used];
                        else
                        {
                            tile = OrderTile.Create(panel, _rect);
                            if (tile == null)
                            {
                                _cloneFailedAt = Time.unscaledTime;
                                break;
                            }
                            _tiles.Add(tile);
                        }
                        _used++;
                        tile.transform.SetSiblingIndex(sibling++);
                        if (!tile.gameObject.activeSelf) tile.gameObject.SetActive(true);
                    }
                }
                for (var i = 0; i < _used && i < _tiles.Count && i < buttons.Count; i++)
                {
                    var button = buttons[i];
                    if (_tiles[i] != null)
                        _tiles[i].Mirror(button.Element, button.Active ? button.Name.LabelOn : button.Name.Label,
                            ShowKeys.Value ? OrderKeys.For(button.Name.Key) : null);
                }
                if (_dirty)
                {
                    LayoutRebuilder.ForceRebuildLayoutImmediate(_rect);
                    _dirty = false;
                }
                SetWidth(0f);
            }
        }

        // ---- diagnostics ------------------------------------------------------

        /// Once per panel, into the log: what the game's panel holds, so the
        /// next tweak has something to go on.
        /// What an icon Image carries, for the log: the sprite, its texture
        /// and whether its rectangle can be read (a packed sprite's cannot).
        private static string SpriteInfo(Image icon)
        {
            if (icon == null) return "no image";
            var sprite = icon.overrideSprite;
            if (sprite == null) return "no sprite" + (icon.sprite != null ? " (override null, sprite set)" : "");
            var tex = sprite.texture;
            string rect;
            try { var r = sprite.textureRect; rect = FormattableString.Invariant($"{r.x:0},{r.y:0} {r.width:0}x{r.height:0}"); }
            catch (Exception e) { rect = "unreadable: " + e.GetType().Name; }
            return $"sprite '{sprite.name}' packed={sprite.packed} tex={(tex != null ? $"'{tex.name}' {tex.width}x{tex.height}" : "none")} rect={rect} colour={icon.color}";
        }

        private static void Describe(OrdersPanelUI panel)
        {
            try
            {
                var found = new List<string>();
                var container = panel.elementContainer;
                if (container != null)
                {
                    var index = 0;
                    for (var i = 0; i < container.childCount; i++)
                    {
                        var element = container.GetChild(i).GetComponent<OrderButtonElement>();
                        if (element == null) continue;
                        found.Add($"{index}:{KeyOf(element, index)} icon {SpriteInfo(element.icon)}; background {SpriteInfo(element.background)}; frame {SpriteInfo(element.frame)}");
                        index++;
                    }
                }
                _log?.LogDebug($"Orders panel found; {found.Count} button(s): {string.Join(" | ", found)}.");
                PanelConceal.DumpSubtree(panel.transform, 0, _log, 1);
                if (panel.buttonPrefab != null)
                {
                    _log?.LogDebug("...and its button prefab:");
                    PanelConceal.DumpSubtree(panel.buttonPrefab.transform, 0, _log, 3);
                }
            }
            catch (Exception e)
            {
                _log?.LogInfo($"Orders panel: could not describe it ({e.Message}).");
            }
        }
    }
}
