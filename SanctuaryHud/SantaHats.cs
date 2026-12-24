using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using BepInEx.Configuration;
using EM.Components;
using EM.Content;
using EM.Controls.Cameras;
using EM.Core;
using EM.Engine;
using UnityEngine;
using UnityEngine.Rendering;
using static SanctuaryHud.HudCore;

namespace SanctuaryHud
{
    // A Santa hat on every unit, for Christmas.
    //
    // The hats are drawn by this mod each frame (instanced), on this client
    // only. They are not game prefabs: prefab ids are handed out in lockstep
    // by host and clients, so a mod adding one would desync the match.
    //
    // Lua is polled for the list: which render entity a hat sits on (a head or
    // turret bone where the unit has one) and which unit it belongs to.
    // Position and visibility are read from the game's render world every
    // frame, after it has moved everything: a hat shows exactly when the game
    // draws the unit's own model, so it never gives away a unit in the fog.
    internal static class SantaHats
    {
        private static ConfigEntry<bool> _enabled;

        internal static void Bind(ConfigFile config)
        {
            _enabled = config.Bind("Festive", "SantaHats", true,
                "Put a Santa hat on every unit you can see. Only on your screen; nothing in the match changes.");
        }

        // ---- the list, from Lua ----------------------------------------------

        private struct Hat
        {
            public LocalID Unit;
            public LocalID Parent;
            public LocalTransform Local;
        }

        private struct Placement
        {
            public string Bone;     // null = the unit's root
            public LocalTransform Local;
        }

        private const float PollEvery = 0.25f;

        private static readonly List<Hat> _hats = new List<Hat>();
        private static Dictionary<string, Placement> _placements;
        private static LuaHook _hook;
        private static float _nextPoll;
        private static string _lastRaw;
        private static string _lastError;

        // Per unit, the line for C#: "unit id,version,parent id,version,seed,template"
        // and, for a unit with no baked placement (or without its bone), the
        // top of its collision box and a size to go with it. It never changes,
        // so it is made once per unit object and kept in a weak table.
        private const string HookBody =
            "local lines = setmetatable({}, { __mode = 'k' }) " +
            "local function Line(u) " +
            "  local parent, bone = u.localId, Bones[u.tpId] " +
            "  local baked = bone ~= nil " +
            "  if bone and bone ~= '' then " +
            "    local id = u:GetBoneId(bone) " +
            "    if id and Engine.IsValidLocalID(id) then parent = id else baked = false end " +
            "  end " +
            "  local s = string.format('%d,%d,%d,%d,%d,%s', u.localId.index, u.localId.version, " +
            "    parent.index, parent.version, u.id.index, u.tpId) " +
            "  if baked then return s end " +
            "  local ci = u.tp.collisionInfo or {} " +
            "  local c, size = ci.centerOffset or {}, ci.collisionSize or {} " +
            "  local x, y, z = size.x or 1, size.y or 1, size.z or 1 " +
            "  local width, length = math.min(x, z), math.max(x, z) " +
            "  local across = width * 0.7 + math.min(length, width * 2) * 0.3 " +
            "  local structure = Tags.STRUCTURE and Tags.STRUCTURE[u.tpId] " +
            "  local scale = structure and math.max(0.16, math.min(across * 0.38, 8)) " +
            "    or math.max(0.14, math.min(across * 0.48, 9)) " +
            "  return s .. string.format(',%.3f,%.3f,%.3f,%.3f', c.x or 0, (c.y or 0) + y * 0.5 - 0.05 * scale, c.z or 0, scale) " +
            "end " +
            "__SdbHats = { Poll = function() " +
            "  __SdbHatsErr = '' " +
            "  local ok, err = pcall(function() " +
            "    local out, n = {}, 0 " +
            "    for _, u in pairs(__Entities.Units or {}) do " +
            // Not on placement ghosts, a half-built upgrade (it stands inside
            // the unit it replaces) or cargo in a transport.
            "      if not u.dead and not u.deleted and u.localId and u.id and (u.progress or 0) > 0 " +
            "         and not u.upgrader and not u.isLifted then " +
            "        local line = lines[u] " +
            "        if not line then line = Line(u) lines[u] = line end " +
            "        n = n + 1 out[n] = line " +
            "      end " +
            "    end " +
            "    __SdbHatsList = table.concat(out, ';') " +
            "  end) " +
            "  if not ok then __SdbHatsErr = tostring(err) end " +
            "end }";

        private static LuaHook MakeHook()
        {
            var bones = new StringBuilder("local Bones = {");
            foreach (var kv in _placements)
                bones.Append(kv.Key).Append("='").Append(kv.Value.Bone ?? "").Append("',");
            bones.Append("} ");
            return new LuaHook("__SdbHats", "Santa hats", bones + HookBody,
                "__SdbHats = nil __SdbHatsList = nil __SdbHatsErr = nil");
        }

        /// From Update: keeps the list of hats current, a few times a second.
        internal static void Tick()
        {
            var wanted = _enabled != null && _enabled.Value && InMatch && LuaReady;
            if (!wanted)
            {
                _hats.Clear();
                _lastRaw = null;
                _hook?.Tick(false);
                return;
            }
            _placements ??= ReadPlacements();
            _hook ??= MakeHook();
            _hook.Tick();
            if (Time.unscaledTime < _nextPoll) return;
            _nextPoll = Time.unscaledTime + PollEvery;
            if (!_hook.Call("__SdbHats.Poll()")) return;

            var err = GetLuaGlobal("__SdbHatsErr");
            if (!string.IsNullOrEmpty(err))
            {
                if (err != _lastError) _log?.LogWarning($"Santa hats: Lua query failed: {err}");
                _lastError = err;
                return;
            }
            var raw = GetLuaGlobal("__SdbHatsList");
            if (raw == null || raw == _lastRaw) return;
            _lastRaw = raw;
            ReadList(raw);
        }

        private static void ReadList(string raw)
        {
            _hats.Clear();
            foreach (var entry in raw.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var f = entry.Split(',');
                if (f.Length < 6) continue;
                var seed = int.Parse(f[4], CultureInfo.InvariantCulture);
                Placement place;
                if (f.Length >= 10)
                {
                    place = new Placement
                    {
                        Local = new LocalTransform
                        {
                            position = new Unity.Mathematics.float3(Float(f[6]), Float(f[7]), Float(f[8])),
                            rotation = Unity.Mathematics.quaternion.identity,
                            scale = Float(f[9]),
                        },
                    };
                }
                else if (!_placements.TryGetValue(f[5], out place)) continue;

                place.Local.rotation = Unity.Mathematics.math.mul(place.Local.rotation, Tilt(f[5], seed));
                _hats.Add(new Hat
                {
                    Unit = new LocalID(UInt(f[0]), UInt(f[1])),
                    Parent = new LocalID(UInt(f[2]), UInt(f[3])),
                    Local = place.Local,
                });
            }
        }

        private static float Float(string s) => float.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture);
        private static uint UInt(string s) => uint.Parse(s, CultureInfo.InvariantCulture);

        /// How the hat sits: a little different on each unit, so a row of
        /// tanks doesn't look cloned; the commanders' are set by hand.
        private static Unity.Mathematics.quaternion Tilt(string unit, int seed)
        {
            float pitch = -7 + seed % 5;
            float yaw = seed * 37L % 40 - 20;
            float roll = (seed % 2 == 0 ? 6 : -6) + (seed % 3 - 1) * 2;
            switch (unit)
            {
                case "uel0000": pitch = -6; roll = 8; break;
                case "ucl0000": pitch = -5; roll = 7; break;
                case "ugl0000": pitch = -6; roll = -7; break;
            }
            return Quaternion.AngleAxis(yaw, Vector3.up) *
                   Quaternion.AngleAxis(pitch, Vector3.right) *
                   Quaternion.AngleAxis(roll, Vector3.forward);
        }

        // ---- drawing ---------------------------------------------------------

        // Below about three pixels across at 1080p a hat isn't worth drawing.
        private const float DistancePerSize = 300f;
        private const int BatchSize = 500;
        private static readonly int BaseColorMap = Shader.PropertyToID("_BaseColorMap");
        private static readonly int MaskMap = Shader.PropertyToID("_MaskMap");
        private static readonly int NormalMap = Shader.PropertyToID("_NormalMap");

        private static readonly Matrix4x4[] _matrices = new Matrix4x4[BatchSize];
        private static readonly Plane[] _planes = new Plane[4];
        private static Mesh _mesh;
        private static Material _material;
        private static float _nextMaterialTry;
        private static bool _loggedNoMaterial;
        private static bool _drawFailed;

        /// From LateUpdate, once the game has moved this frame's units.
        internal static void Draw()
        {
            if (_drawFailed || _hats.Count == 0) return;
            try
            {
                DrawHats();
            }
            catch (Exception e)
            {
                _drawFailed = true;
                _log?.LogWarning($"Santa hats: drawing failed, off until the mod reloads: {e}");
            }
        }

        private static void DrawHats()
        {
            var cameraTransform = MainCamera.CameraTransform;
            if (cameraTransform == null || !EnsureAssets()) return;
            var eye = cameraTransform.position;
            ReadViewPlanes(MainCamera.TransformMatrix);

            var draw = new RenderParams(_material)
            {
                worldBounds = new Bounds(Vector3.zero, new Vector3(8192f, 1000f, 8192f)),
                shadowCastingMode = ShadowCastingMode.On,
                receiveShadows = true,
            };
            var n = 0;
            foreach (var hat in _hats)
            {
                // The unit's own model: off in the fog and on radar, and culled
                // once it is too far away to draw.
                if (!ClientEngine.TryGetLocalComponent<RenderComponent>(hat.Unit, out var renderer) || renderer.Culled) continue;
                if (!ClientEngine.TryGetLocalComponent<WorldTransform>(hat.Parent, out var parent)) continue;
                var at = parent.Compose(hat.Local);
                Vector3 position = at.position;
                var size = at.scale.x;
                if ((position - eye).sqrMagnitude > size * size * DistancePerSize * DistancePerSize) continue;
                if (!InView(position, size * 2f)) continue;

                _matrices[n++] = at.Matrix;
                if (n < BatchSize) continue;
                Graphics.RenderMeshInstanced(draw, _mesh, 0, _matrices, n);
                n = 0;
            }
            if (n > 0) Graphics.RenderMeshInstanced(draw, _mesh, 0, _matrices, n);
        }

        /// The sides of the view, facing in. (GeometryUtility does this, but its
        /// overloads need netstandard 2.1, which the mods can't compile against.)
        private static void ReadViewPlanes(Matrix4x4 viewProjection)
        {
            var w = viewProjection.GetRow(3);
            for (var i = 0; i < 4; i++)
            {
                var side = viewProjection.GetRow(i / 2);
                var p = i % 2 == 0 ? w + side : w - side;
                var length = new Vector3(p.x, p.y, p.z).magnitude;
                _planes[i] = new Plane(new Vector3(p.x, p.y, p.z) / length, p.w / length);
            }
        }

        private static bool InView(Vector3 position, float radius)
        {
            foreach (var plane in _planes)
                if (plane.GetDistanceToPoint(position) < -radius) return false;
            return true;
        }

        private static bool EnsureAssets()
        {
            if (_mesh == null) _mesh = ReadMesh();
            // The shader comes out of the game's bundles, which go with the match.
            if (_material != null && _material.shader != null && _material.shader.name == _shaderName) return true;
            // Empty while a match is being torn down (InMatch outlives it a little).
            if (AssetBundleLoader.pathToFile.Count == 0 || Time.unscaledTime < _nextMaterialTry) return false;
            _nextMaterialTry = Time.unscaledTime + 5f;
            var source = FindPropMaterial();
            if (source == null)
            {
                if (!_loggedNoMaterial) _log?.LogWarning("Santa hats: the game's prop material wasn't found, so there is nothing to draw them with.");
                _loggedNoMaterial = true;
                return false;
            }
            if (_material != null) UnityEngine.Object.Destroy(_material);
            _shaderName = source.shader.name;
            _material = Generated.Keep(new Material(source) { name = "SdbSantaHat", enableInstancing = true });
            if (_albedo == null) _albedo = ReadTexture("santa_hat_albedo.png", false);
            if (_mask == null) _mask = ReadTexture("santa_hat_mask.png", true);
            if (_normal == null) _normal = ReadTexture("santa_hat_normal.png", true);
            _material.SetTexture(BaseColorMap, _albedo);
            _material.SetTexture(MaskMap, _mask);
            _material.SetTexture(NormalMap, _normal);
            _log?.LogInfo($"Santa hats: drawing with {_shaderName} (from {source.name}).");
            return true;
        }

        private static string _shaderName;
        private static Texture2D _albedo, _mask, _normal;

        /// A material on the game's plain prop shader, to copy: a lit surface
        /// with the texture slots the hat was made for. (Trees and grass are on
        /// a foliage shader that sways.) The rocks named first use it; should a
        /// patch drop them, a few others are tried.
        private static Material FindPropMaterial()
        {
            const string Folder = "Environment/01_Highlands/Props/";
            var paths = AssetBundleLoader.pathToFile.Keys
                .Where(p => p.StartsWith(Folder, StringComparison.OrdinalIgnoreCase) && p.EndsWith("_lod0.mat", StringComparison.OrdinalIgnoreCase))
                .OrderBy(p => p.IndexOf("/edml", StringComparison.OrdinalIgnoreCase) >= 0 ? 0 : p.IndexOf("/edmm", StringComparison.OrdinalIgnoreCase) >= 0 ? 1 : 2)
                .ThenBy(p => p, StringComparer.OrdinalIgnoreCase)
                .Take(8);
            foreach (var path in paths)
            {
                var material = AssetBundleLoader.Load<Material>(path);
                if (material != null && material.shader != null && material.shader.name.EndsWith("Props/Default", StringComparison.OrdinalIgnoreCase)) return material;
            }
            return null;
        }

        internal static void Shutdown()
        {
            _hats.Clear();
            _hook?.Remove();
        }

        // ---- embedded files (SanctuaryHud\hats) --------------------------------

        private static byte[] ReadBytes(string name)
        {
            using var stream = typeof(SantaHats).Assembly.GetManifestResourceStream("hats." + name)
                ?? throw new FileNotFoundException("embedded resource hats." + name);
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            return copy.ToArray();
        }

        private static string[] ReadLines(string name) =>
            Encoding.UTF8.GetString(ReadBytes(name)).Split(new[] { '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries);

        private static Dictionary<string, Placement> ReadPlacements()
        {
            var all = new Dictionary<string, Placement>();
            foreach (var line in ReadLines("placements.txt"))
            {
                if (line[0] == '#') continue;
                var f = line.Split(' ');
                all[f[0]] = new Placement
                {
                    Bone = f[1] == "-" ? null : f[1],
                    Local = new LocalTransform
                    {
                        position = new Unity.Mathematics.float3(Float(f[2]), Float(f[3]), Float(f[4])),
                        scale = Float(f[5]),
                        rotation = new Unity.Mathematics.quaternion(Float(f[6]), Float(f[7]), Float(f[8]), Float(f[9])),
                    },
                };
            }
            return all;
        }

        /// Colour is sRGB; the mask and normal maps are plain numbers.
        private static Texture2D ReadTexture(string name, bool linear)
        {
            var texture = Generated.Keep(new Texture2D(2, 2, TextureFormat.RGBA32, true, linear) { name = name });
            Generated.LoadImage(texture, ReadBytes(name), markNonReadable: true);
            return texture;
        }

        /// The hat's .obj: every corner uses the same index for position, uv
        /// and normal. X is flipped and the winding turned round, as Unity's
        /// own importer does for the format.
        private static Mesh ReadMesh()
        {
            var vertices = new List<Vector3>();
            var normals = new List<Vector3>();
            var uvs = new List<Vector2>();
            var triangles = new List<int>();
            foreach (var line in ReadLines("santa_hat.obj"))
            {
                var f = line.Split(' ');
                switch (f[0])
                {
                    case "v": vertices.Add(new Vector3(-Float(f[1]), Float(f[2]), Float(f[3]))); break;
                    case "vn": normals.Add(new Vector3(-Float(f[1]), Float(f[2]), Float(f[3]))); break;
                    case "vt": uvs.Add(new Vector2(Float(f[1]), Float(f[2]))); break;
                    case "f":
                        for (var i = 3; i >= 1; i--)
                            triangles.Add(int.Parse(f[i].Substring(0, f[i].IndexOf('/')), CultureInfo.InvariantCulture) - 1);
                        break;
                }
            }
            var mesh = Generated.Keep(new Mesh { name = "SdbSantaHat" });
            mesh.vertices = vertices.ToArray();
            mesh.normals = normals.ToArray();
            mesh.uv = uvs.ToArray();
            mesh.triangles = triangles.ToArray();
            mesh.RecalculateTangents();
            mesh.RecalculateBounds();
            return mesh;
        }
    }
}
