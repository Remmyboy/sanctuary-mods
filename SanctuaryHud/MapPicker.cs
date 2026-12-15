using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using BepInEx.Configuration;
using EM.Gamedata;
using EM.UI;
using HarmonyLib;
using Michsky.UI.Beam;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using static SanctuaryHud.HudCore;
using Object = UnityEngine.Object;

namespace SanctuaryHud
{
    // Filters for the lobby settings screen's map list: player count, size,
    // and whether custom maps show. The game lists every .sanmap under Maps\
    // in one alphabetical column, which with converted and generated maps
    // installed runs to ~190 rows.
    //
    // Players is the number of ARMY_n spawn markers in the .sanmap, not the
    // game's GetMapMemberLimit (a hardcoded switch that says 8 for anything
    // it doesn't know). Size is the playable area, the rect named exactly
    // "PlayableArea" that the game fences play into, or the terrain when a map
    // has none; snapped to a power of two, since one shipped map is 1023 wide.
    //
    // Custom is any map Steam didn't install: the game's depot manifest in
    // Steam's depotcache lists every file of the build in plain text. Without
    // it (no Steam, a pruned cache) nothing can be told apart, and the custom
    // switch is left out rather than guessing.
    //
    // Generated maps are the ones named with '~' (~TEAM-2v2_Forest_512_59807),
    // the game's map generator's; 73 of them ship with the game.
    internal static class MapPicker
    {
        internal static ConfigEntry<bool> Enabled;
        private static ConfigEntry<bool> _cfgShowCustom;

        internal static void Bind(ConfigFile config)
        {
            Enabled = config.Bind("QoL", "MapListFilters", true,
                "Filters above the lobby's map list: a name search box, players, size, and a switch for custom maps (any map Steam didn't install).");
            _cfgShowCustom = config.Bind("QoL", "MapListShowsCustomMaps", true,
                "The map list's custom maps switch, remembered between launches.");
        }

        internal static void ApplyPatch(Harmony harmony)
        {
            harmony.Patch(AccessTools.Method(typeof(LobbySettingsInterface), nameof(LobbySettingsInterface.UpdateMapList)),
                postfix: new HarmonyMethod(typeof(MapPicker), nameof(UpdateMapListPostfix)));
        }

        private static readonly AccessTools.FieldRef<LobbySettingsInterface, ScrollRect> MapList =
            AccessTools.FieldRefAccess<LobbySettingsInterface, ScrollRect>("mapList");
        private static readonly AccessTools.FieldRef<LobbySettingsInterface, Michsky.UI.Beam.Dropdown> ObserversList =
            AccessTools.FieldRefAccess<LobbySettingsInterface, Michsky.UI.Beam.Dropdown>("observersList");
        private static readonly AccessTools.FieldRef<LobbySettingsInterface, InputFieldManager> LobbyName =
            AccessTools.FieldRefAccess<LobbySettingsInterface, InputFieldManager>("lobbyName");

        private sealed class MapInfo
        {
            public int Players;
            public int Size;
            public bool Custom;
        }

        private struct Row
        {
            public GameObject Go;
            public MapInfo Info;
            // For the search box: SearchName(path).
            public MapName Name;
            // Where the game put it, to put it back when the search clears.
            public int Order;
        }

        /// A map's name as the search box sees it: lower case, letters and
        /// digits only, so "drakes", "drake's" and "drake_s" all find
        /// "Drake_s_Ravine", and "stripmine" finds "Strip_Mine".
        internal sealed class MapName
        {
            // The file name squeezed ("drakesravine"), "/generated" for a
            // generated map, then each folder above it after a '/', which no
            // squeezed word can match across.
            public string Compact;
            // Whether a word of the name starts or ends at each position of
            // Compact (Length + 1 of them). Folders have none: they match,
            // but rank last.
            public bool[] WordStart, WordEnd;
        }

        // Read once per file version: (full path) -> (length, write time, info).
        private static readonly Dictionary<string, (long, DateTime, MapInfo)> _infoCache =
            new Dictionary<string, (long, DateTime, MapInfo)>(StringComparer.OrdinalIgnoreCase);
        private static HashSet<string> _stock;
        private static bool _stockRead;

        private static readonly List<Row> _rows = new List<Row>();
        private static ScrollRect _list;
        private static GameObject _bar;
        // The list's area as found, to give back.
        private static RectTransform _area;
        private static Vector2 _areaSize;
        private static LayoutElement _areaLe;
        private static VerticalLayoutGroup _vlg;
        private static bool _vlgExpand;
        private static ButtonManager _customBtn;
        private static TMP_InputField _searchBox;
        // What was typed, and its words squeezed like MapName.Compact: every
        // word must appear in the map's name. Lasts the session.
        private static string _searchText = "";
        private static string[] _search = Array.Empty<string>();
        private static readonly MultiPick _players = new MultiPick("Any players", n => n + " players", " players");
        private static readonly MultiPick _sizes = new MultiPick("Any size", n => n.ToString(System.Globalization.CultureInfo.InvariantCulture), "");
        private static void UpdateMapListPostfix(LobbySettingsInterface __instance, string[] maps)
        {
            try
            {
                var list = MapList(__instance);
                if (list == null || maps == null) return;
                if (Enabled == null || !Enabled.Value)
                {
                    if (_bar != null) Shutdown();
                    return;
                }

                // The game Destroys the old rows, which only happens at the
                // end of the frame: the new ones are the last maps.Length.
                ReadStock(Directory.GetParent(Application.dataPath)?.FullName);
                var sw = Stopwatch.StartNew();
                var content = list.content;
                var first = content.childCount - maps.Length;
                _rows.Clear();
                for (var i = 0; i < maps.Length && first + i >= 0; i++)
                {
                    var info = Info(maps[i]);
                    var go = content.GetChild(first + i).gameObject;
                    // A row's OnEnable runs UpdateUI, whose LayoutFix rebuilds
                    // the row's parent (the whole list) 25 ms later: showing
                    // 190 rows at once rebuilt the list 190 times in one frame,
                    // seconds of freeze. Apply rebuilds it once instead. The
                    // row's first OnEnable (Instantiate) has already run.
                    var button = go.GetComponent<ButtonManager>();
                    if (button != null) button.bypassUpdateOnEnable = true;
                    _rows.Add(new Row { Go = go, Info = info, Name = SearchName(maps[i]), Order = i });
                    ShowDetails(go, info);
                }
                if (sw.ElapsedMilliseconds > 50)
                    _log.LogInfo($"Map list filters: read {maps.Length} maps in {sw.ElapsedMilliseconds} ms.");

                if (_bar == null || _list != list) BuildBar(__instance, list);
                if (_bar == null) return;
                SetOptions();
                Apply();
            }
            catch (Exception e)
            {
                _log.LogWarning($"Map list filters failed: {e}");
            }
        }

        // ---- the bar --------------------------------------------------------

        private static void BuildBar(LobbySettingsInterface ui, ScrollRect list)
        {
            Shutdown();
            _list = list;
            // Scroll View / Content / Front, and Front is a vertical layout:
            // the bar goes in above the list's Content, which gives up the
            // bar's height.
            var area = (RectTransform)list.transform.parent;
            var front = area.parent;
            var vlg = front != null ? front.GetComponent<VerticalLayoutGroup>() : null;
            var observers = ObserversList(ui);
            if (vlg == null || observers == null)
            {
                _log.LogWarning("Map list filters: the lobby settings screen isn't laid out as expected; no filters.");
                return;
            }

            const float height = 40f, gap = 10f;
            _bar = new GameObject("SanctuaryHud Map Filters", typeof(RectTransform));
            var rt = (RectTransform)_bar.transform;
            rt.SetParent(front, false);
            rt.SetSiblingIndex(area.GetSiblingIndex());
            rt.sizeDelta = new Vector2(area.rect.width, height + gap);
            var le = _bar.AddComponent<LayoutElement>();
            le.minHeight = le.preferredHeight = height + gap;
            le.flexibleHeight = 0f;
            // Front force-expands its children, which would split the height
            // between the bar and the list; only the list should stretch.
            _area = area;
            _vlg = vlg;
            _areaSize = area.sizeDelta;
            _vlgExpand = vlg.childForceExpandHeight;
            vlg.childForceExpandHeight = false;
            area.sizeDelta = new Vector2(_areaSize.x, _areaSize.y - height - gap - vlg.spacing);
            if (vlg.childControlHeight && area.GetComponent<LayoutElement>() == null)
            {
                _areaLe = area.gameObject.AddComponent<LayoutElement>();
                _areaLe.flexibleHeight = 1f;
            }
            var hl = _bar.AddComponent<HorizontalLayoutGroup>();
            hl.spacing = gap;
            hl.childAlignment = TextAnchor.UpperLeft;
            hl.childControlWidth = hl.childControlHeight = false;
            hl.childForceExpandWidth = hl.childForceExpandHeight = false;

            var lobbyName = LobbyName(ui);
            if (lobbyName != null) _searchBox = CloneSearchBox(lobbyName, height);
            _players.Dropdown = CloneDropdown(observers, "Players");
            _sizes.Dropdown = CloneDropdown(observers, "Size");

            // The Maps header's Filters button, which the game hides: the
            // same chip, as the custom maps switch.
            // Front / MainContent / ListPanel.
            var listPanel = front.parent != null ? front.parent.parent : null;
            var chip = listPanel != null ? listPanel.Find("Header/Actions/Filters") : null;
            if (chip != null && _stock != null)
            {
                var go = Object.Instantiate(chip.gameObject, _bar.transform, false);
                go.name = "Custom";
                ((RectTransform)go.transform).sizeDelta = new Vector2(((RectTransform)go.transform).sizeDelta.x, height);
                go.SetActive(true);
                _customBtn = go.GetComponent<ButtonManager>();
                _customBtn.onClick.RemoveAllListeners();
                for (var i = 0; i < _customBtn.onClick.GetPersistentEventCount(); i++)
                    _customBtn.onClick.SetPersistentListenerState(i, UnityEngine.Events.UnityEventCallState.Off);
                _customBtn.useLocalization = false;
                _customBtn.Interactable(true);
                _customBtn.onClick.AddListener(() =>
                {
                    _cfgShowCustom.Value = !_cfgShowCustom.Value;
                    Apply();
                });
            }
        }

        /// The lobby name box, cloned as a search box: the game's own look,
        /// its floating label renamed. Instantiate copies only persistent
        /// listeners, and those are switched off; the game's own wiring
        /// (end-edit renames the lobby) is added at runtime and doesn't come.
        private static TMP_InputField CloneSearchBox(InputFieldManager source, float height)
        {
            var go = Object.Instantiate(source.gameObject, _bar.transform, false);
            go.name = "Search";
            var rt = (RectTransform)go.transform;
            rt.anchorMin = rt.anchorMax = new Vector2(0f, 1f);
            rt.pivot = new Vector2(0f, 1f);
            rt.sizeDelta = new Vector2(260f, Math.Max(rt.sizeDelta.y, height));
            var field = go.GetComponent<TMP_InputField>();
            if (field == null)
            {
                Object.Destroy(go);
                return null;
            }
            foreach (var ev in new UnityEngine.Events.UnityEventBase[] { field.onValueChanged, field.onEndEdit, field.onSubmit, field.onSelect, field.onDeselect })
                for (var i = 0; i < ev.GetPersistentEventCount(); i++)
                    ev.SetPersistentListenerState(i, UnityEngine.Events.UnityEventCallState.Off);
            var manager = go.GetComponent<InputFieldManager>();
            if (manager != null)
            {
                manager.processSubmit = false;
                manager.clearOnSubmit = false;
            }
            // Any character typed goes in: the lobby name's own rules (its
            // validation, or a validator) would drop some.
            field.contentType = TMP_InputField.ContentType.Standard;
            field.characterValidation = TMP_InputField.CharacterValidation.None;
            field.inputValidator = null;
            field.onValidateInput = null;
            field.lineType = TMP_InputField.LineType.SingleLine;
            field.characterLimit = 40;
            // Every label but the typed text: the placeholder and Beam's
            // floating title ("Lobby name") both say what the box is for.
            foreach (var label in go.GetComponentsInChildren<TMP_Text>(true))
            {
                if (label == field.textComponent) continue;
                foreach (var loc in label.GetComponents<MonoBehaviour>())
                    if (loc != null && loc.GetType().Name.IndexOf("Locali", StringComparison.OrdinalIgnoreCase) >= 0)
                        loc.enabled = false;
                label.text = "Search maps";
            }
            field.SetTextWithoutNotify(_searchText);
            field.onValueChanged.AddListener(text =>
            {
                _searchText = text ?? "";
                var words = new List<string>();
                foreach (var w in _searchText.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    var c = Squeeze(w);
                    // "~" alone: the generator's mark, so its maps.
                    if (c.Length == 0 && w.IndexOf('~') >= 0) c = "generated";
                    if (c.Length > 0) words.Add(c);
                }
                _search = words.ToArray();
                Apply();
            });
            go.SetActive(true);
            return field;
        }

        /// Lower case letters and digits only: "Drake's_Ravine" -> "drakesravine".
        private static string Squeeze(string s)
        {
            var sb = new System.Text.StringBuilder(s.Length);
            foreach (var ch in s)
                if (char.IsLetterOrDigit(ch)) sb.Append(char.ToLowerInvariant(ch));
            return sb.ToString();
        }

        /// "Maps/Big_Lake/Big_Lake.sanmap" -> "biglake/biglake", words "big"
        /// and "lake". The file name is what the list shows; the folders still
        /// match, so a folder of custom maps can be searched.
        internal static MapName SearchName(string mapPath)
        {
            var p = mapPath.Replace('\\', '/');
            if (p.StartsWith("Maps/", StringComparison.OrdinalIgnoreCase)) p = p.Substring(5);
            if (p.EndsWith(".sanmap", StringComparison.OrdinalIgnoreCase)) p = p.Substring(0, p.Length - 7);
            var parts = p.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            var file = parts.Length > 0 ? parts[parts.Length - 1] : p;

            var sb = new System.Text.StringBuilder(p.Length + 16);
            var starts = new HashSet<int>();
            var ends = new HashSet<int>();
            var inWord = false;
            for (var i = 0; i < file.Length; i++)
            {
                var ch = file[i];
                if (!char.IsLetterOrDigit(ch))
                {
                    if (inWord) ends.Add(sb.Length);
                    inWord = false;
                    continue;
                }
                // A new word after a separator, and at camel case: "BigLake".
                if (!inWord || (char.IsUpper(ch) && char.IsLower(file[i - 1])))
                {
                    if (inWord) ends.Add(sb.Length);
                    starts.Add(sb.Length);
                }
                inWord = true;
                sb.Append(char.ToLowerInvariant(ch));
            }
            if (inWord) ends.Add(sb.Length);
            // "generated" (or "gen", or "~") finds the generator's maps.
            if (file.StartsWith("~", StringComparison.Ordinal))
            {
                sb.Append('/');
                starts.Add(sb.Length);
                sb.Append("generated");
                ends.Add(sb.Length);
            }
            for (var i = parts.Length - 2; i >= 0; i--)
                sb.Append('/').Append(Squeeze(parts[i]));

            var n = new MapName { Compact = sb.ToString() };
            n.WordStart = new bool[n.Compact.Length + 1];
            n.WordEnd = new bool[n.Compact.Length + 1];
            foreach (var s in starts) n.WordStart[s] = true;
            foreach (var e in ends) n.WordEnd[e] = true;
            return n;
        }

        /// -1 if the name lacks a word typed. Else lower is better: each word
        /// scores 0 for a whole word of the name, 1 for the start of one, 2
        /// for inside one, and the list leads with names that start with the
        /// first word. A number counts whole where it meets a letter, and
        /// leading zeros don't count: "4" is the 4 of "4P" (not of "14P" or
        /// the seed "45657"), "3" is "Survival_03", "512" the size, not
        /// inside a seed. So "2v2" lists 2v2 maps before 2v2v2v2 ones.
        internal static int Rank(MapName name, string[] search)
        {
            if (search.Length == 0) return 0;
            if (name == null) return -1;
            var total = 0;
            foreach (var word in search)
            {
                var score = Score(name, word);
                if (score < 0) return -1;
                total += score;
            }
            var atStart = name.Compact.StartsWith(search[0], StringComparison.Ordinal);
            return total * 2 + (atStart ? 0 : 1);
        }

        private static int Score(MapName name, string word)
        {
            var c = name.Compact;
            var best = -1;
            for (var at = c.IndexOf(word, StringComparison.Ordinal); at >= 0; at = c.IndexOf(word, at + 1, StringComparison.Ordinal))
            {
                var end = at + word.Length;
                var score = !StartsHere(name, word, at) ? 2 : EndsHere(name, word, end) ? 0 : 1;
                if (best < 0 || score < best) best = score;
                if (best == 0) break;
            }
            return best;
        }

        // Only a word typed as a number gets the number rules: "2v2" is not
        // whole inside "2v2v2".
        private static bool IsNumber(string word)
        {
            foreach (var ch in word)
                if (!char.IsDigit(ch)) return false;
            return true;
        }

        private static bool StartsHere(MapName name, string word, int at)
        {
            var c = name.Compact;
            if (!IsNumber(word)) return name.WordStart[at];
            // Past leading zeros: "3" starts "03".
            while (at > 0 && c[at - 1] == '0' && !name.WordStart[at]) at--;
            return name.WordStart[at] || (at > 0 && char.IsLetter(c[at - 1]));
        }

        private static bool EndsHere(MapName name, string word, int end)
        {
            var c = name.Compact;
            return name.WordEnd[end] || (IsNumber(word) && end < c.Length && char.IsLetter(c[end]));
        }

        private static Michsky.UI.Beam.Dropdown CloneDropdown(Michsky.UI.Beam.Dropdown source, string name)
        {
            // Cloned under an inactive holder and set up before it wakes: a
            // clone's Awake would add a second Canvas to the item list, which
            // the source's own Awake already did (and the clone copied).
            var holder = new GameObject("SanctuaryHud Dropdown Holder");
            holder.SetActive(false);
            try
            {
                var dd = Object.Instantiate(source.gameObject, holder.transform, false).GetComponent<Michsky.UI.Beam.Dropdown>();
                dd.name = name;
                dd.setHighPriority = false;
                dd.saveSelected = false;
                dd.invokeOnEnable = false;
                // Its Awake would Initialize: rebuild the items with the
                // game's pick-one-and-close wiring. Awake waits for the clone
                // to first show, which is after MultiPick wired the items
                // when the bar is built with the lobby screen hidden.
                dd.initOnEnable = false;
                // The header is ours to write (a summary of the ticks), and
                // carries no item icon. Items are wired in MultiPick.
                dd.updateOnEnable = false;
                dd.enableIcon = false;
                dd.items = new List<Michsky.UI.Beam.Dropdown.Item> { new Michsky.UI.Beam.Dropdown.Item { itemName = "Any" } };
                dd.selectedItemIndex = 0;
                dd.onValueChanged = new Michsky.UI.Beam.Dropdown.DropdownEvent();
                var rt = (RectTransform)dd.transform;
                rt.sizeDelta = new Vector2(260f, rt.sizeDelta.y);
                rt.SetParent(_bar.transform, false);
                dd.gameObject.SetActive(true);
                return dd;
            }
            finally { Object.DestroyImmediate(holder); }
        }

        // The dropdowns offer only the values some installed map has.
        private static void SetOptions()
        {
            _players.SetOptions(_rows.Select(r => r.Info.Players).Where(n => n > 0).Distinct().OrderBy(n => n).ToArray());
            _sizes.SetOptions(_rows.Select(r => r.Info.Size).Where(n => n > 0).Distinct().OrderBy(n => n).ToArray());
        }

        /// A dropdown that ticks any number of values (a 2v2 might use a
        /// 4-spawn map; 256 and 512 maps both suit a quick game). None
        /// ticked shows everything. The picks last for the session.
        private sealed class MultiPick
        {
            private readonly string _any;
            private readonly Func<int, string> _label;
            private readonly string _unit;
            private readonly HashSet<int> _picked = new HashSet<int>();
            internal Michsky.UI.Beam.Dropdown Dropdown;
            internal int[] Values = Array.Empty<int>();

            internal MultiPick(string any, Func<int, string> label, string unit)
            {
                _any = any;
                _label = label;
                _unit = unit;
            }

            internal bool Shows(int value) => _picked.Count == 0 || _picked.Contains(value);

            internal void SetOptions(int[] values)
            {
                var dd = Dropdown;
                if (dd == null) return;
                _picked.IntersectWith(values);
                if (!Values.SequenceEqual(values) || dd.items.Count != values.Length + 1)
                {
                    Values = values;
                    dd.items.Clear();
                    dd.items.Add(new Michsky.UI.Beam.Dropdown.Item { itemName = _any, itemIcon = HudStyle.Icon("box") });
                    foreach (var v in values)
                        dd.items.Add(new Michsky.UI.Beam.Dropdown.Item { itemName = _label(v), itemIcon = HudStyle.Icon("box") });
                    dd.selectedItemIndex = 0;
                    dd.Initialize();
                    // A tick leaves the list open for the next one; only "Any"
                    // closes it. Initialize wired each item to pick and close.
                    for (var i = 0; i < dd.items.Count; i++)
                    {
                        var index = i;
                        var button = dd.items[i].itemButton;
                        if (button == null) continue;
                        button.onClick.RemoveAllListeners();
                        button.onClick.AddListener(() => Toggle(index));
                    }
                }
                ShowPicks();
            }

            private void Toggle(int index)
            {
                if (index <= 0 || index > Values.Length)
                {
                    _picked.Clear();
                    if (Dropdown != null && Dropdown.isOn) Dropdown.Animate();
                }
                else if (!_picked.Remove(Values[index - 1]))
                    _picked.Add(Values[index - 1]);
                ShowPicks();
                Apply();
            }

            /// Ticks on the items, and the header as a summary: "2-4, 8 players".
            private void ShowPicks()
            {
                var dd = Dropdown;
                if (dd == null) return;
                for (var i = 0; i < dd.items.Count; i++)
                {
                    var button = dd.items[i].itemButton;
                    if (button == null) continue;
                    var ticked = i == 0 ? _picked.Count == 0 : _picked.Contains(Values[i - 1]);
                    var icon = HudStyle.Icon(ticked ? "box-ticked" : "box");
                    if (button.buttonIcon == icon) continue;
                    button.buttonIcon = icon;
                    if (button.gameObject.activeInHierarchy) button.UpdateUI();
                }
                if (dd.headerText != null) dd.headerText.text = Summary();
            }

            private string Summary()
            {
                if (_picked.Count == 0) return _any;
                var picked = _picked.OrderBy(n => n).ToList();
                var parts = new List<string>();
                for (var i = 0; i < picked.Count;)
                {
                    // A run of values that are all on offer, with none missing
                    // between them, reads as a range.
                    var j = i;
                    while (j + 1 < picked.Count && Array.IndexOf(Values, picked[j + 1]) == Array.IndexOf(Values, picked[j]) + 1) j++;
                    parts.Add(j - i >= 2 ? $"{picked[i]}-{picked[j]}" : string.Join(", ", picked.Skip(i).Take(j - i + 1)));
                    i = j + 1;
                }
                return string.Join(", ", parts) + _unit;
            }
        }

        private static void Apply()
        {
            var showCustom = _stock == null || _cfgShowCustom.Value;
            var shown = false;
            var ranked = new List<(int Rank, Row Row)>(_rows.Count);
            foreach (var row in _rows)
            {
                if (row.Go == null) continue;
                var info = row.Info;
                var rank = Rank(row.Name, _search);
                var show = _players.Shows(info.Players)
                    && _sizes.Shows(info.Size)
                    && (showCustom || !info.Custom)
                    && rank >= 0;
                ranked.Add((rank, row));
                if (row.Go.activeSelf == show) continue;
                row.Go.SetActive(show);
                shown |= show;
            }
            if (Reorder(ranked) || shown) RebuildList();
            if (_customBtn != null)
            {
                _customBtn.buttonText = _cfgShowCustom.Value ? "Custom maps: on" : "Custom maps: off";
                if (_customBtn.gameObject.activeInHierarchy) _customBtn.UpdateUI();
            }
            if (_list != null) _list.verticalNormalizedPosition = 1f;
        }

        /// Best matches first, the game's order within each; the game's
        /// order again once the search is cleared. Rows only move under the
        /// list's content: each keeps its own click (the map's path). True
        /// if any row moved.
        private static bool Reorder(List<(int Rank, Row Row)> ranked)
        {
            ranked.Sort((a, b) => a.Rank != b.Rank ? a.Rank.CompareTo(b.Rank) : a.Row.Order.CompareTo(b.Row.Order));
            var inOrder = true;
            var last = -1;
            foreach (var r in ranked)
            {
                var at = r.Row.Go.transform.GetSiblingIndex();
                if (at < last) { inOrder = false; break; }
                last = at;
            }
            if (inOrder) return false;
            // The game's old rows may still be under the content until the
            // end of the frame (Destroy), so move to the end, not to an index.
            foreach (var r in ranked) r.Row.Go.transform.SetAsLastSibling();
            return true;
        }

        /// What each re-shown row's LayoutFix did, once for all of them: the
        /// rebuild walks every row under the list's content.
        private static void RebuildList()
        {
            if (_list != null && _list.content != null)
                LayoutRebuilder.ForceRebuildLayoutImmediate(_list.content);
        }

        // The row prefab carries a players column (from the lobby list's
        // rows) that the map list leaves hidden.
        private static void ShowDetails(GameObject row, MapInfo info)
        {
            var players = row.transform.Find("Content/Players");
            if (players == null || info.Players <= 0) return;
            var text = players.GetComponent<TMP_Text>();
            if (text == null) return;
            text.text = info.Size > 0 ? $"{info.Players}P  {info.Size}" : $"{info.Players}P";
            players.gameObject.SetActive(true);
            var sep = row.transform.Find("Content/Separator (3)");
            if (sep != null) sep.gameObject.SetActive(true);
        }

        /// From the plugin's OnDestroy, and when the filters are switched off:
        /// every row back, the list its full height, the bar gone.
        internal static void Shutdown()
        {
            foreach (var row in _rows)
                if (row.Go != null && !row.Go.activeSelf) row.Go.SetActive(true);
            RebuildList();
            if (_area != null) _area.sizeDelta = _areaSize;
            if (_vlg != null) _vlg.childForceExpandHeight = _vlgExpand;
            _vlg = null;
            if (_areaLe != null) Object.Destroy(_areaLe);
            if (_bar != null) Object.Destroy(_bar);
            _area = null;
            _areaLe = null;
            _bar = null;
            _list = null;
            _players.Dropdown = _sizes.Dropdown = null;
            _players.Values = _sizes.Values = Array.Empty<int>();
            _customBtn = null;
            _searchBox = null;
        }

        // ---- map facts ------------------------------------------------------

        private static readonly Regex ArmyMarker = new Regex(@"^army_\d+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        // Data.DataPath (Application.dataPath underneath), taken on the main
        // thread for the prefetch.
        private static string _dataPath;
        private static readonly object _lock = new object();

        /// From Awake: reads every installed map's header on a worker thread,
        /// so the lobby screen doesn't stall half a second on first opening
        /// (188 maps measured at ~0.5 s).
        internal static void Prefetch()
        {
            if (Enabled == null || !Enabled.Value) return;
            _dataPath = Data.DataPath;
            var engine = Directory.GetParent(Application.dataPath)?.FullName;
            System.Threading.ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    ReadStock(engine);
                    var sw = Stopwatch.StartNew();
                    var n = 0;
                    foreach (var file in Directory.EnumerateFiles(_dataPath + "Maps/", "*.sanmap", SearchOption.AllDirectories))
                    {
                        Info(file.Replace('\\', '/').Substring(_dataPath.Length));
                        n++;
                    }
                    _log.LogInfo($"Map list filters: read {n} maps in {sw.ElapsedMilliseconds} ms (in the background).");
                }
                catch (Exception e)
                {
                    _log.LogInfo($"Map list filters: background map read failed ({e.Message}); the list reads them when it opens.");
                }
            });
        }

        private static MapInfo Info(string mapPath)
        {
            lock (_lock) return InfoLocked(mapPath);
        }

        private static MapInfo InfoLocked(string mapPath)
        {
            var full = (_dataPath ?? Data.DataPath) + mapPath.Replace('\\', '/');
            var info = new MapInfo();
            try
            {
                var fi = new FileInfo(full);
                if (_infoCache.TryGetValue(full, out var hit) && hit.Item1 == fi.Length && hit.Item2 == fi.LastWriteTimeUtc)
                    info = hit.Item3;
                else
                {
                    Read(full, info);
                    _infoCache[full] = (fi.Length, fi.LastWriteTimeUtc, info);
                }
            }
            catch (Exception e)
            {
                _log.LogDebug($"Map list filters: couldn't read {mapPath}: {e.Message}");
            }
            info.Custom = _stock != null && !_stock.Contains(StockKey(mapPath));
            return info;
        }

        // A .sanmap is JSON with its props (megabytes on some maps) after the
        // markers, so the read stops as soon as it has what it needs.
        private static void Read(string full, MapInfo info)
        {
            float width = 0f, length = 0f, playable = 0f;
            bool haveAreas = false, haveMarkers = false;
            using (var reader = new JsonTextReader(new StreamReader(full)))
            {
                if (!reader.Read() || reader.TokenType != JsonToken.StartObject) return;
                while (reader.Read() && reader.TokenType == JsonToken.PropertyName)
                {
                    var name = (string)reader.Value;
                    if (!reader.Read()) break;
                    switch (name)
                    {
                        case "width": width = ToFloat(reader.Value); break;
                        case "length": length = ToFloat(reader.Value); break;
                        case "areas":
                            haveAreas = true;
                            if (JToken.ReadFrom(reader) is JObject areas && areas["PlayableArea"] is JObject pa)
                                playable = Math.Max(ToFloat((pa["width"] as JValue)?.Value), ToFloat((pa["height"] as JValue)?.Value));
                            break;
                        case "markers":
                            haveMarkers = true;
                            var armies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            CountArmies(JToken.ReadFrom(reader), armies);
                            info.Players = armies.Count;
                            break;
                        default: reader.Skip(); break;
                    }
                    if (haveAreas && haveMarkers && width > 0f && length > 0f) break;
                }
            }
            var size = playable > 0f ? playable : Math.Max(width, length);
            if (size > 0f) info.Size = (int)Math.Pow(2, Math.Round(Math.Log(size, 2)));
        }

        private static float ToFloat(object v)
        {
            try { return v == null ? 0f : Convert.ToSingle(v, System.Globalization.CultureInfo.InvariantCulture); }
            catch { return 0f; }
        }

        private static void CountArmies(JToken token, HashSet<string> armies)
        {
            if (token is JObject o)
            {
                foreach (var p in o.Properties())
                {
                    if (ArmyMarker.IsMatch(p.Name)) armies.Add(p.Name);
                    CountArmies(p.Value, armies);
                }
            }
            else if (token is JArray a)
            {
                foreach (var t in a) CountArmies(t, armies);
            }
        }

        // ---- which maps Steam installed ---------------------------------------

        private const string DefaultAppId = "4511930";
        private static readonly Regex ManifestMap = new Regex(@"Sanctuary_Data\\Maps\\([^\x00-\x1f]+?\.sanmap)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex InstalledDepot = new Regex(@"""(\d+)""\s*\{\s*""manifest""\s*""(\d+)""", RegexOptions.CultureInvariant);

        private static string StockKey(string mapPath)
        {
            var p = mapPath.Replace('\\', '/');
            if (p.StartsWith("Maps/", StringComparison.OrdinalIgnoreCase)) p = p.Substring(5);
            return p.ToLowerInvariant();
        }

        /// The maps in the installed build's depot manifests, from Steam's
        /// depotcache: the app manifest (.acf) beside the game names each
        /// installed depot's manifest id.
        private static void ReadStock(string enginePath)
        {
            lock (_lock) ReadStockLocked(enginePath);
        }

        private static void ReadStockLocked(string enginePath)
        {
            if (_stockRead || enginePath == null) return;
            _stockRead = true;
            try
            {
                // ...\steamapps\common\<game>\engine
                var engine = new DirectoryInfo(enginePath);
                var steamapps = engine.Parent?.Parent?.Parent;
                if (steamapps == null) return;
                var appIdFile = Path.Combine(engine.FullName, "steam_appid.txt");
                // Digits only: the game's file has been seen ending "\n\0",
                // and a NUL in the path throws "Illegal characters in path".
                var appId = File.Exists(appIdFile) ? Regex.Match(File.ReadAllText(appIdFile), @"\d+").Value : "";
                if (appId.Length == 0) appId = DefaultAppId;
                var acf = Path.Combine(steamapps.FullName, $"appmanifest_{appId}.acf");
                if (!File.Exists(acf))
                {
                    _log.LogInfo($"Map list filters: no {Path.GetFileName(acf)}, so custom maps can't be told apart.");
                    return;
                }
                var caches = new List<string> { Path.Combine(steamapps.Parent.FullName, "depotcache") };
                if (Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) is string steam)
                    caches.Add(Path.Combine(steam, "depotcache"));

                var stock = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var found = 0;
                foreach (Match m in InstalledDepot.Matches(File.ReadAllText(acf)))
                {
                    var file = caches.Select(c => Path.Combine(c, $"{m.Groups[1].Value}_{m.Groups[2].Value}.manifest")).FirstOrDefault(File.Exists);
                    if (file == null) continue;
                    found++;
                    // Binary protobuf with the paths in plain text: one char
                    // per byte keeps them intact for the regex.
                    var bytes = File.ReadAllBytes(file);
                    var chars = new char[bytes.Length];
                    for (var i = 0; i < bytes.Length; i++) chars[i] = (char)bytes[i];
                    var text = new string(chars);
                    foreach (Match map in ManifestMap.Matches(text)) stock.Add(StockKey(map.Groups[1].Value));
                }
                if (found == 0 || stock.Count == 0)
                {
                    _log.LogInfo("Map list filters: Steam's depot manifests for the game weren't found, so custom maps can't be told apart.");
                    return;
                }
                _stock = stock;
                _log.LogInfo($"Map list filters: {stock.Count} maps came with the game (Steam depot manifest).");
            }
            catch (Exception e)
            {
                _log.LogInfo($"Map list filters: couldn't read Steam's depot manifests ({e.Message}), so custom maps can't be told apart.");
            }
        }
    }
}
