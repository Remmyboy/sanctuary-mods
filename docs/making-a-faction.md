# Making a faction mod

This guide is for adding a new faction to Sanctuary: Shattered Sun with the
Mod Manager. That means a fourth (fifth, sixth...) entry in the lobby's
faction dropdown, with its own commander, units, art and AI. When you're
done, the whole faction is **one folder**. Players drop it into
`SanctuaryMods`, and the faction is there whenever a lobby host picks the
mod.

You don't need any C#. A faction is a `mod.json`, Lua unit templates and
(optionally) Unity AssetBundles for its art. If you've never made a mod,
do [Your first mod](your-first-mod.md) first: it takes half an hour and
covers `mod.json`, appends and testing. [Writing mods](writing-mods.md) is
the full reference; this page links into it.

Two working factions to learn from:

- [`examples/AscendantFaction`](../examples/AscendantFaction): the smallest
  complete faction. Eight units, two commanders, EDA's models, no art of its
  own.
- [Dycom](https://github.com/Killercat4444/Dycom-Mod-Source) by
  Killercat4444: a full faction with its own models, icons and AI.

## The folder

```
engine\SanctuaryMods\
  MyFaction\
    mod.json                    the faction's declaration (step 2)
    icons\
      myfaction.png             the lobby dropdown icon
    lua\                        mirrors the game's engine\lua
      common\units\unitsTemplates\
        uxl0000\uxl0000.santp   the commander
        uxl1001\uxl1001.santp   one folder per unit
        ...
      AI\mods\AI-MyFaction\     optional: the faction's own AI (step 6)
      append\...                optional: additions to the game's Lua
    Gamedata\                   optional: the faction's art (step 5)
      MyFactionArt\
        Windows\
          Windows               the bundle manifest
          units\...\*.bundle
```

That's the whole install. There's no installer, nothing goes into
`Sanctuary_Data`, and no DLL is needed.

## 1. Pick your names

Choose these once and don't change them: other players' lobbies and
replays depend on them.

| Name | Example | Rules |
| --- | --- | --- |
| Mod id | `yourname.myfaction` | Lower case, dots allowed. Unique to you. |
| Faction tag | `MYFACTION` | Capitals, digits and `_`. Not `EDA`, `CHOSEN` or `GUARD`. Every unit of the faction carries it. |
| Unit prefix | `ux` | Two small letters, not `ue`, `uc` or `ug`. Every unit id starts with it. Check that no other faction mod you know of uses it (Dycom uses `ud`, the Ascendant example `ua`). |
| Bundle name | `MyFactionArt` | The folder under `Gamedata\`. Every bundle you build is named `myfactionart/...`. Not `Sanctuary`, and unique to you. |

Unit ids follow the game's pattern: prefix, then `l` (land), `a` (air), `n`
(naval) or `s` (structure), then four digits. The game's own ids show what
the digits mean: `uel0000` is EDA's commander, `uel1001` a T1 tank and
`ues1511` a T1 land factory. Mirroring a stock unit's digits (`uxl1001` for
your T1 tank) keeps your roster easy to read.

## 2. mod.json

```json
{
  "$schema": "https://raw.githubusercontent.com/Remmyboy/sanctuary-mods/main/docs/mod.schema.json",
  "id": "yourname.myfaction",
  "name": "My Faction",
  "version": "0.1.0",
  "author": "Your name",
  "description": "A new faction: ...",
  "kind": "gameplay",
  "gameVersion": "0.0.1.22.3",
  "luaRoot": "lua",
  "apiVersion": 1,
  "factions": [
    {
      "key": "myfaction",
      "name": "My Faction",
      "tag": "MYFACTION",
      "unitPrefix": "ux",
      "icon": "icons/myfaction.png",
      "looksLike": "EDA",
      "commanders": [
        { "name": "Commander", "unit": "uxl0000" }
      ]
    }
  ]
}
```

- **`looksLike`**: whose shields, build beams, factory platforms and
  adjacency effects your units borrow: `EDA`, `CHOSEN` or `GUARD`.
- **`commanders`**: list more than one and each becomes its own dropdown
  entry ("My Faction", "My Faction (Heavy)").
- **`ai`**: leave it out for now (see step 6).

Every field is explained under
[Add a faction](writing-mods.md#add-a-faction). Open `mod.json` in VS Code
and the `$schema` line checks it as you type.

From this alone, the Mod API adds your faction to the dropdown, numbers it,
adds it to the game's `FactionsData`, lets the stock AI play it, and moves
players back to EDA if the host drops the mod. Don't do any of that
yourself.

## 3. Units

A unit is a Lua template at
`lua\common\units\unitsTemplates\<id>\<id>.santp`. The easiest start is a
copy of a stock unit's template from the game's
`engine\lua\common\units\unitsTemplates`, changed in four places:

1. **`general.tpId`** (and the folder and file name) become your id.
2. **`tags`**: replace the stock faction tag (`EDA`) with yours
   (`MYFACTION`). Keep the role tags (`LAND`, `MOBILE`, `DIRECT_FIRE`,
   `BUILDABLE_BY_T1_FACTORY`...): build lists and the AI find units by them.
3. **`canBuild`** on builders (commander, engineers, factories): put your tag
   in front so the tech tree stays inside your faction:

   ```lua
   canBuild = "Tags.MYFACTION * Tags.BUILDABLE_BY_T1_FACTORY * ((Tags.LAND * Tags.MOBILE) + Tags.LAND_FACTORY)",
   ```

4. **Upgrade links** to stock units (a structure's upgrade to the stock T2
   version, say): remove them, or point them at your own units.

Then change what makes the unit yours: `general.name`, health, speed,
weapons, costs.

**Borrowing art while you build.** Until your own models exist, give a unit
`general.modelTpId = "uel1001"` and it uses that stock unit's model,
skeleton and material. The Mod API makes the placement ghost, portrait,
wreck and capture follow. The Ascendant example is built entirely this way.
Its `tools\make-templates.ps1` generates templates from EDA's, and re-running
it after a game update picks up the developers' changes.

**Unit classes.** A template's `general.class` names Lua classes the unit
behaves with (`"unitsDefaultEDA", "EDALandUnit"`). The stock classes work
for most units. New behaviour goes in your own classes under
`lua\host\units\unitsClasses` and `lua\client\units\unitsClasses`, as Dycom's
do.

Make the commander first, then one engineer, one factory, one economy
building and one combat unit. That's enough to play a match, and every
problem shows up early.

## 4. The lobby icon

A PNG in your mod folder, named by `icon` in `mod.json`. It's shown at a
small size beside the faction name, so keep it bold and simple. 64x64 is
plenty.

## 5. Art: AssetBundles in Gamedata\

Since the November 2026 update the game loads all its art (models,
skeletons, animations, materials, textures, unit portraits) from Unity
AssetBundles. Your faction's art is your own bundles, in your mod's
`Gamedata\` folder. The [Art](writing-mods.md#art) section of the
reference has the details. In short:

- **Layout.** `Gamedata\<BundleName>\Windows\` holds exactly what a Unity
  asset bundle build writes: the manifest file named `Windows`, and the
  `.bundle` files under it. Every bundle's name starts with
  `<bundlename>/`. The game skips bundles whose names don't.
- **Paths.** Assets are found by their path under
  `Assets/Content/<BundleName>/` in your Unity project, lower-cased:
  - `units/<id>/lod0/...` for a unit's model, skeleton, animations,
    material and textures, laid out like the stock unit's
  - `ui/sprites/icons/units/<id>` for its portrait

  An asset at the same path as one of the game's replaces it, for matches
  with your mod only.
- **Building them.** Use the Unity version the game was built with (Unity
  6000.3.27f2 for game 0.0.1.22.3). Killercat4444's
  [native unit converter](https://github.com/Killercat4444/Dycom-Mod-Source/tree/main/Dycom%20Faction/Native%20Export/Converter)
  takes models made for the game's Blender tools, builds the bundles and
  checks them. Its README lists what it needs.
- **The unit shader.** Your Unity project doesn't have the game's unit
  shader, `RTS/Unit`. Units built by the converter use its placeholder shader,
  `SanctuaryStudio/NativeUnitPlaceholder`, with the material's settings in
  `<id>_material.json` beside `<id>_lod0.mat`. The Mod API puts the game's
  shader in when the unit is first drawn, keeping your three textures
  (`_MainTex`, `_NormalMap`, `_MaskMap`). A material with any other shader
  is left as it is. If the game can't draw it, the unit is invisible and
  only its icon shows.
- **Once a unit has its own art**, remove its `modelTpId`.

Don't install bundles into the game's `Sanctuary_Data\Gamedata`. The game
loads everything there into every match, and counts it in the version hash
lobbies compare. A player with your bundles there can't join anyone without
them, even in unmodded lobbies. In your mod's `Gamedata\`, they load only in
matches that picked your mod.

## 6. AI

With no `ai` in `mod.json`, the game's stock AI plays your faction. It picks
units by role tags plus your faction tag, so it plays sensibly if your units
keep the stock role tags.

To give the faction its own AI, copy the game's
`engine\lua\AI\mods\AI-Sanctuary-Rush` to `lua\AI\mods\AI-MyFaction` in your
mod, change it, and declare it:

```json
"ai": { "folder": "AI/mods/AI-MyFaction", "air": false, "naval": false }
```

`air` and `naval` say which layers it may use. The Mod API points the copy's
faction tables at the full faction list, so you don't edit those. See
[AIs](writing-mods.md#ais).

## 7. Test it

1. **The Mods page.** Open it from the main menu and find your mod. Anything
   wrong with the folder is listed under it: a commander with no template, a
   missing icon, a bundle folder without its manifest, a `Gamedata` name
   that's also in `Sanctuary_Data`. Fix those first.
2. **A skirmish.** Host a lobby, pick your mod in the lobby's **Mods** panel,
   choose your faction in your row's dropdown, add an AI and start.
3. **What to look at:**
   - your commander appears, drawn, with its portrait
   - it can build only your faction's units
   - each unit's model, animations and team colour
   - the AI on your faction builds something
4. **Logs.** `engine\BepInEx\LogOutput.log` has the Mod API's lines (search
   for `Factions:` and `Lua overlay:`). Errors from Lua and from the game's
   bundle loading (`Failed to load bundle`, `Skipped the mod`) are in
   `%USERPROFILE%\AppData\LocalLow\Enhearten Media PTY\Sanctuary\Player.log`.

Lua changes apply from the next match. To pick up rebuilt bundles, finish
the match; the next one loads the new ones.

## 8. Share it

Zip the mod folder (`mod.json`, `icons\`, `lua\`, `Gamedata\`) and leave out
your source files and tools. Players extract it into
`engine\SanctuaryMods`. Everyone in a lobby needs an identical copy. The
lobby compares every Lua file and every bundle file, and holds Start until
they all match, so bump `version` with every release.

## What a faction can't do yet

- **Sounds.** The game loads its sound banks from its own files, not from
  bundles, so your units use stock sounds (whichever their template names).
- **Linux players** need a `Gamedata\<BundleName>\Linux\` build as well.
  Without one, they get your faction without its art.

## Checklist

- [ ] Unique mod id, tag, unit prefix and bundle name
- [ ] `mod.json` validates in VS Code (the `$schema` line)
- [ ] Every unit carries your tag, and every builder's `canBuild` starts with it
- [ ] No upgrade links to stock units
- [ ] The Mods page lists no problems for the mod
- [ ] A skirmish as your faction against an AI on it plays to the end
- [ ] Nothing of yours in `Sanctuary_Data\Gamedata`
