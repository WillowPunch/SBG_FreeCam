using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using LightGreen.Core;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace LightGreen.Systems
{
    /// <summary>
    /// The City at night. The game has two night City holes of its own (Causeway, Sky Lane): they use
    /// copies of the building materials with the windows switched on (the same window texture, with the
    /// emissive keyword on) and lampposts that carry spot lights. On the other City holes, made dark by
    /// LightGreen's time of day, the windows stay dark and the lampposts unlit. This does what the game's
    /// own night holes do, scaled by how dark it is:
    /// <list type="bullet">
    /// <item>Buildings' windows and vehicles' lights glow (not bus stops): materials that already
    /// have an emissive texture get the emissive keyword, as the game's night copies do. Only combinations
    /// the toon shader was built with, so nothing falls back to a variant missing a feature. Traffic lights
    /// are left alone (switching them on would light red, amber and green at once).</item>
    /// <item>Lampposts without lights of their own get a spot light from the light pool just under the lamp
    /// head, pointing down as the game's own night lampposts' do, so the head itself isn't lit. The nearest
    /// cast shadows when the pool has a shadow to spare.</item>
    /// </list>
    /// Bloom for the glow is the volume layer's (it lowers the bloom threshold on City holes at night).
    /// </summary>
    internal sealed class CityNight : IFeature, IMapAware
    {
        private readonly LightPool _pool;
        private readonly EnvironmentController _environment;
        private readonly MaterialTuner _materials;

        internal CityNight(LightPool pool, EnvironmentController environment, MaterialTuner materials = null)
        {
            _pool = pool;
            _environment = environment;
            _materials = materials;
            if (_materials != null) _materials.OnMaterialSeen += OnSharedMaterial;
        }

        public string Name => "City night";

        public void Apply()
        {
            if (_sharedFailure != null)
            {
                Exception e = _sharedFailure;
                _sharedFailure = null;
                throw new InvalidOperationException("City night failed while inspecting a shared material.", e);
            }
            if (!GameEvents.InHole)
            {
                Restore();
                return;
            }
            Update(_pool, _environment, Settings.CityNight.Value);
        }

        private const string Emissive = "_EMISSIVEENABLE_ON";
        private const string EmissiveToggle = "_EmissiveEnable";
        private const string EmissiveColor = "_EmissiveColor";
        private const string EmissiveTex = "_EmissiveTex";

        /// <summary>Materials that glow at night, by name: buildings (windows) and vehicles.</summary>
        private static readonly string[] GlowPrefixes = { "M_Buildings_", "Bus ", "SmallCar", "Van", "Police Car" };

        /// <summary>Never glow: bus stops (their whole roof and sign light up, which the game's night holes don't do).</summary>
        private static readonly string[] NoGlow = { "Bus Station" };

        /// <summary>Emissive colour at full night, times the material's own (the game's night copies use 1).
        /// A little over 1 so the windows reach the bloom.</summary>
        private const float Glow = 1.5f;

        /// <summary>Lamppost light: the game's own night lampposts' colour and cone; brightness on the road
        /// below. The first try (1.6, about the game's own) was far too bright as a point light at the head;
        /// halved, and a spot now.</summary>
        private static readonly Color LampColor = new Color(1f, 0.95f, 0.85f);
        private const float LampGroundBrightness = 0.8f;
        private const float LampSpotAngle = 117f;

        private struct Lamp
        {
            internal Vector3 Position;
            internal float Intensity;
            internal float Range;
        }

        private readonly MaterialEdits _edits = new MaterialEdits();
        private readonly List<Material> _glowing = new List<Material>();
        private readonly HashSet<Material> _checked = new HashSet<Material>();
        private readonly List<Lamp> _lamps = new List<Lamp>();
        private readonly List<Material> _shared = new List<Material>();
        private readonly ObjectSweep<Renderer> _sweep = new ObjectSweep<Renderer>();
        private readonly Stack<Transform> _lampStack = new Stack<Transform>(256);
        private readonly List<GameObject> _sceneRoots = new List<GameObject>(64);
        private readonly List<Renderer> _lampRenderers = new List<Renderer>(16);
        private readonly List<Lamp> _foundLamps = new List<Lamp>();
        private bool _lampWalking;
        private bool _lampsReady;
        private int _lampWalkCount, _lampWalkFrames;
        private static readonly long LampBudget = (long)(ObjectSweep<Renderer>.BudgetMs * Stopwatch.Frequency / 1000.0);
        private bool _sweepFirst;
        private int _added;
        private float _nextScan;
        private bool _scanned;
        private float _appliedLevel = -1f;
        private bool _logged;
        private int _skipped;
        private Exception _sharedFailure;

        public void OnBiomeChanged()
        {
            Restore();
            Rescan();
        }

        public void OnHoleChanged() => Rescan();

        /// <summary>Called on a new hole: look for lampposts and materials again.</summary>
        internal void Rescan()
        {
            _sweep.Stop();
            StopLampWalk();
            _lampsReady = false;
            _sharedFailure = null;
            _scanned = false;
            _logged = false;
            _skipped = 0;
        }

        /// <summary>Called by MaterialTuner as it sweeps the world, avoiding a duplicate renderer sweep on City nights.</summary>
        private void OnSharedMaterial(Material m)
        {
            if (_sharedFailure != null || m == null || GameEvents.CurrentBiome != Biome.City || !_scanned) return;
            try
            {
                if (!_checked.Add(m) || !ShouldGlow(m)) return;
                _glowing.Add(m);
                _appliedLevel = -1f;
            }
            catch (Exception e)
            {
                // Isolate failures from MaterialTuner.Apply(); rethrown in CityNight.Apply() so FeatureHost disables only CityNight.
                _sharedFailure = e;
            }
        }

        private void Update(LightPool pool, EnvironmentController environment, float strength)
        {
            bool city = GameEvents.CurrentBiome == Biome.City;
            float level = city ? Mathf.Clamp01(environment.Darkness) * strength : 0f;
            if (level <= 0.01f)
            {
                if (_glowing.Count > 0 || _scanned) Restore();
                return;
            }

            if (!_scanned || _sweep.Running || Time.unscaledTime >= _nextScan) Scan();
            if (_lampWalking) FindLamps();
            if (!_logged && _lampsReady && !_lampWalking && !_sweep.Running && (_materials == null || !_materials.Sweeping))
            {
                _logged = true;
                _glowing.RemoveAll(m => m == null);
                Plugin.Log.LogInfo($"City night: {_glowing.Count} materials glow ({string.Join(", ", _glowing.Take(8).Select(m => m.name))}" +
                                   $"{(_glowing.Count > 8 ? ", …" : "")}); {_lamps.Count} lampposts lit" +
                                   (_skipped > 0 ? $"; {_skipped} left dark (no glowing variant in the game's toon shader)." : ".") +
                                   $" Looked through {_lampWalkCount} objects in {_lampWalkFrames} frames.");
            }
            ApplyGlow(level);

            foreach (Lamp lamp in _lamps)
            {
                pool.Request(new LightRequest
                {
                    Position = lamp.Position,
                    Color = LampColor,
                    Intensity = lamp.Intensity * level,
                    Range = lamp.Range,
                    Shadows = true,
                    Priority = 1.5f,   // below explosions and lightning, above other balls' glow
                    SpotAngle = LampSpotAngle,
                });
            }
        }

        /// <summary>
        /// Reuses MaterialTuner's discovered materials when available (avoiding a second full renderer sweep on City
        /// nights), falling back to its own incremental <see cref="ObjectSweep{T}"/> if MaterialTuner hasn't swept.
        /// </summary>
        private void Scan()
        {
            bool sharedReady = _materials != null && _materials.HasSharedSweep;
            if (!_sweep.Running && sharedReady)
            {
                bool first = !_scanned;
                _scanned = true;
                _nextScan = Time.unscaledTime + 15f;
                _edits.ForgetDestroyed();
                _glowing.RemoveAll(m => m == null);
                int added = 0;
                foreach (Material m in _materials.KnownMaterials)
                {
                    if (m == null || !_checked.Add(m) || !ShouldGlow(m)) continue;
                    _glowing.Add(m);
                    added++;
                }
                if (added > 0) _appliedLevel = -1f;
                if (first) StartLampWalk();
                return;
            }

            if (!_sweep.Running)
            {
                _sweepFirst = !_scanned;
                _scanned = true;
                _nextScan = Time.unscaledTime + 15f;   // vehicles and props can appear after the hole loads
                _edits.ForgetDestroyed();
                _glowing.RemoveAll(m => m == null);
                _added = 0;
                _sweep.Start(FindObjectsInactive.Exclude);
            }

            _sweep.BeginFrame();
            while (_sweep.Next(out Renderer r))
            {
                r.GetSharedMaterials(_shared);
                foreach (Material m in _shared)
                {
                    if (m == null || !_checked.Add(m)) continue;
                    if (!ShouldGlow(m)) continue;
                    _glowing.Add(m);
                    _added++;
                }
            }
            _shared.Clear();
            if (!_sweep.EndFrame()) return;
            if (_added > 0) _appliedLevel = -1f;

            if (_sweepFirst) StartLampWalk();
        }

        private void StartLampWalk()
        {
            _foundLamps.Clear();
            _lampStack.Clear();
            _lampWalkCount = 0;
            _lampWalkFrames = 0;
            int scenes = SceneManager.sceneCount;
            for (int s = 0; s < scenes; s++)
            {
                Scene scene = SceneManager.GetSceneAt(s);
                if (!scene.isLoaded) continue;
                _sceneRoots.Clear();
                scene.GetRootGameObjects(_sceneRoots);
                for (int i = 0; i < _sceneRoots.Count; i++)
                {
                    GameObject root = _sceneRoots[i];
                    if (root != null && root.activeSelf) _lampStack.Push(root.transform);
                }
            }
            _sceneRoots.Clear();
            _lampWalking = true;
        }

        private void StopLampWalk()
        {
            _lampWalking = false;
            _lampStack.Clear();
            _foundLamps.Clear();
        }

        private bool ShouldGlow(Material m)
        {
            string name = m.name.Replace(" (Instance)", "");
            if (!StartsWithAny(name, GlowPrefixes) || StartsWithAny(name, NoGlow)) return false;
            if (!m.HasProperty(EmissiveTex) || m.GetTexture(EmissiveTex) == null || !m.HasProperty(EmissiveColor)) return false;
            if (m.IsKeywordEnabled(Emissive)) return false;   // already glowing: the game's own night copies
            if (!ToonEmissive.HasVariant(m)) { _skipped++; return false; }
            return true;
        }

        private void ApplyGlow(float level)
        {
            if (Mathf.Abs(level - _appliedLevel) < 0.01f) return;
            _appliedLevel = level;
            foreach (Material m in _glowing)
            {
                if (m == null) continue;
                _edits.SetKeyword(m, Emissive, true);
                if (m.HasProperty(EmissiveToggle)) _edits.SetFloat(m, EmissiveToggle, 1f);
                Color stock = _edits.StockColor(m, EmissiveColor);
                float k = Glow * level;
                _edits.SetColor(m, EmissiveColor, new Color(stock.r * k, stock.g * k, stock.b * k, stock.a));
            }
        }

        /// <summary>
        /// Lampposts (objects named "Lamppost…" or "Lampost…") that don't carry a light of their own. The light
        /// goes just under the lamp head: the post stands at the object's origin and the arm reaches out to the
        /// head, so the head is about twice as far out as the middle of the whole lamppost (for a post with an
        /// arm each side the middle is the post, and the light goes on top of it). Brightness follows height.
        /// </summary>
        private void FindLamps()
        {
            long deadline = Stopwatch.GetTimestamp() + LampBudget;
            _lampWalkFrames++;
            int visitedThisFrame = 0;
            while (_lampStack.Count > 0)
            {
                if ((visitedThisFrame & 15) == 0 && visitedThisFrame > 0 && Stopwatch.GetTimestamp() > deadline)
                    return;
                Transform t = _lampStack.Pop();
                if (t == null || !t.gameObject.activeInHierarchy) continue;
                visitedThisFrame++;
                _lampWalkCount++;

                if (IsLamppost(t))
                {
                    if (t.GetComponentInChildren<Light>(true) == null)
                    {
                        _lampRenderers.Clear();
                        t.GetComponentsInChildren(false, _lampRenderers);
                        if (_lampRenderers.Count > 0)
                        {
                            Bounds b = _lampRenderers[0].bounds;
                            for (int i = 1; i < _lampRenderers.Count; i++) b.Encapsulate(_lampRenderers[i].bounds);
                            float height = b.size.y;
                            if (height >= 2f && height <= 30f)
                            {
                                Vector3 post = t.position;
                                Vector3 reach = new Vector3(b.center.x - post.x, 0f, b.center.z - post.z) * 2f;
                                if (reach.magnitude > 5f) reach = Vector3.zero;
                                Vector3 head = new Vector3(post.x, b.max.y - 0.8f, post.z) + reach;
                                if (reach == Vector3.zero) head = new Vector3(b.center.x, b.max.y - 0.8f, b.center.z);
                                float drop = Mathf.Max(2f, head.y - b.min.y);

                                _foundLamps.Add(new Lamp
                                {
                                    Position = head,
                                    Intensity = Mathf.Clamp(LampGroundBrightness * drop * drop, 5f, 200f),
                                    Range = Mathf.Clamp(drop * 1.8f, 8f, 30f),
                                });
                            }
                        }
                        _lampRenderers.Clear();
                    }
                    // Lamppost root already processed: don't descend into child lamppost parts.
                    continue;
                }

                for (int c = 0; c < t.childCount; c++)
                {
                    Transform child = t.GetChild(c);
                    if (child != null && child.gameObject.activeSelf) _lampStack.Push(child);
                }
            }

            _lampWalking = false;
            _lampsReady = true;
            // Swapped in whole, so the lamps of the last look stay lit until this one is done.
            _lamps.Clear();
            _lamps.AddRange(_foundLamps);
            _foundLamps.Clear();
        }

        private static bool IsLamppost(Transform t)
        {
            string name = t.name;
            return name.StartsWith("Lamppost", StringComparison.Ordinal) || name.StartsWith("Lampost", StringComparison.Ordinal);
        }

        private static bool StartsWithAny(string name, string[] prefixes)
        {
            foreach (string prefix in prefixes)
                if (name.StartsWith(prefix, StringComparison.Ordinal)) return true;
            return false;
        }

        public void Restore()
        {
            _sweep.Stop();
            StopLampWalk();
            _lampsReady = false;
            _sharedFailure = null;
            if (_glowing.Count == 0 && !_scanned && _checked.Count == 0) return;
            _edits.Restore();
            _glowing.Clear();
            _checked.Clear();
            _lamps.Clear();
            _scanned = false;
            _skipped = 0;
            _appliedLevel = -1f;
        }
    }
}
