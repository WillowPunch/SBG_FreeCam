using System;
using System.Collections.Generic;
using LightGreen.Core;
using LightGreen.Presets;
using UnityEngine;

namespace LightGreen.Systems
{
    /// <summary>
    /// Reversible changes to the game's own materials, with the game's own shaders: shadow tint on toon materials
    /// (Effects.ShadowTint), sun highlights and time-of-day colour on water (Effects.WaterTuning), and glints on
    /// snow terrain (Effects.IceGlints). Every value is computed from the material's stock value, so applying again
    /// never compounds, and Restore puts every material back as the game had it.
    ///
    /// Only materials on renderers in the world are tuned, and all of them are let go at every map change
    /// (<see cref="Forget"/>). The game makes a copy of a player's materials on each hole and never destroys it;
    /// LightGreen used to look through every material in memory and keep each one it found, so over a long session
    /// it held tens of thousands, which also kept Unity from freeing them. Its look every 20 s then hitched (50-80 ms
    /// after two hours), and while the weather or the time of day changed, re-tuning them all took ~30 ms a frame.
    /// </summary>
    internal sealed class MaterialTuner : IFeature, IMapAware
    {
        private const string ToonShader = "Custom/ToonShader";
        private const string WaterShader = "Water 2.0";

        private readonly EnvironmentController _env;
        private readonly MaterialEdits _edits = new MaterialEdits();
        private readonly List<Material> _toon = new List<Material>();
        private readonly List<Material> _water = new List<Material>();
        private readonly List<Material> _terrain = new List<Material>();
        private readonly HashSet<Material> _known = new HashSet<Material>();
        private readonly List<Material> _shared = new List<Material>();
        private readonly ObjectSweep<Renderer> _sweep = new ObjectSweep<Renderer>();
        private int _sweepToon, _sweepWater;
        private float _nextScan;
        private float _nextApply;
        private bool _slowScanLogged;
        private int _scansSinceRescan;
        private bool _announce;
        private bool _forceApply = true;
        private Values _applied;
        private float _lastSweepEnd = -100f;

        /// <summary>True while a renderer sweep is actively running across frames.</summary>
        internal bool Sweeping => _sweep.Running;
        /// <summary>True while a renderer sweep is in progress or one completed recently for the current map.</summary>
        internal bool HasSharedSweep => _sweep.Running || (_lastSweepEnd >= 0f && Time.unscaledTime - _lastSweepEnd < 16f);
        /// <summary>Materials already discovered by the current map's sweeps.</summary>
        internal IReadOnlyCollection<Material> KnownMaterials => _known;
        /// <summary>Raised for each new material seen during a sweep so CityNight can reuse this sweep without a second one.</summary>
        internal Action<Material> OnMaterialSeen;

        internal MaterialTuner(EnvironmentController env) => _env = env;

        public string Name => "Materials";

        /// <summary>Everything the materials depend on; materials are only touched when this changes.</summary>
        private struct Values
        {
            internal Color ShadeTint;
            internal float ShadeStrength;
            internal Color Specular;
            internal Color WaterTint;
            internal Color WaterFresnel;
            internal float WaterBlend;
            internal float Glints;

            internal bool Same(Values o) =>
                Close(ShadeTint, o.ShadeTint) && Mathf.Abs(ShadeStrength - o.ShadeStrength) < 1e-3f &&
                Close(Specular, o.Specular) && Close(WaterTint, o.WaterTint) && Close(WaterFresnel, o.WaterFresnel) &&
                Mathf.Abs(WaterBlend - o.WaterBlend) < 1e-3f && Mathf.Abs(Glints - o.Glints) < 1e-3f;

            private static bool Close(Color a, Color b) =>
                Mathf.Abs(a.r - b.r) + Mathf.Abs(a.g - b.g) + Mathf.Abs(a.b - b.b) + Mathf.Abs(a.a - b.a) < 2e-3f;
        }

        /// <summary>
        /// At a map change: every material back as the game had it, and all of them let go, so the ones the old
        /// map's objects used can be freed. The new map's are found again by the scans that follow.
        /// </summary>
        internal void Forget()
        {
            Restore();
            _slowScanLogged = false;
        }

        /// <summary>A new map: let go of the old map's materials, then find the new ones (and log their counts once).</summary>
        public void OnBiomeChanged()
        {
            Forget();
            Rescan(announce: true);
        }

        /// <summary>A new hole: its objects and players' cosmetics load; look for their materials soon.</summary>
        public void OnHoleChanged() => Rescan();

        /// <summary>
        /// Looks for new materials soon (a hole or cosmetics loaded). With announce, the next scan that finds
        /// materials logs the counts (once per biome change, not on hole changes or the ToggleKey).
        /// </summary>
        internal void Rescan(bool announce = false)
        {
            _lastSweepEnd = -100f;
            _nextScan = 0f;
            _scansSinceRescan = 0;
            _announce |= announce;
        }

        public void Apply()
        {
            if (!GameEvents.InHole)
            {
                Restore();
                return;
            }
            long t = WorkTiming.Now;
            if (_sweep.Running || Time.unscaledTime >= _nextScan) Scan();
            WorkTiming.Lap(FindStep, t);

            BiomePreset biome = PresetStore.ForBiome(GameEvents.CurrentBiome);
            TimePreset time = _env.Current;
            float tint = Settings.ShadowTint.Value;
            float water = Settings.WaterTuning.Value;
            float glints = Settings.IceGlints.Value * biome.glints * (Vr.IsRunning ? 0.5f : 1f);

            Color sun = _env.SunColor;
            float sunMax = Mathf.Max(0.001f, Mathf.Max(sun.r, Mathf.Max(sun.g, sun.b)));
            Color sunHue = new Color(sun.r / sunMax, sun.g / sunMax, sun.b / sunMax, 1f);

            var v = new Values
            {
                ShadeTint = biome.shadeTint,
                ShadeStrength = Mathf.Clamp01(biome.shadeTintStrength * tint),
                Specular = sunHue * (biome.waterSpecular * water),
                WaterTint = sunHue,
                WaterFresnel = _env.HorizonColor,
                WaterBlend = Mathf.Clamp01(time.waterTint * water),
                Glints = glints,
            };
            if (!_forceApply && v.Same(_applied)) return;
            // While the weather or the time of day blends, the values change every frame; ten times a second is
            // smooth enough for shade colours and saves re-setting every material each frame.
            if (!_forceApply && Time.unscaledTime < _nextApply) return;
            _nextApply = Time.unscaledTime + 0.1f;
            _forceApply = false;
            _applied = v;

            t = WorkTiming.Now;
            foreach (Material m in _toon) if (m != null) ApplyToon(m, v);
            foreach (Material m in _water) if (m != null) ApplyWater(m, v);
            foreach (Material m in _terrain) if (m != null) ApplyTerrain(m, v);
            WorkTiming.Lap(TuneStep, t);
        }

        // Steps of the Materials part in the timing log: looking for materials, and setting them.
        private static readonly int FindStep = WorkTiming.Step("Materials: find");
        private static readonly int TuneStep = WorkTiming.Step("Materials: tune");

        // ---- Finding materials --------------------------------------------------------------------

        /// <summary>
        /// Looks for new materials on the renderers in the world (inactive ones too, so pooled objects are ready
        /// when shown), not every material in memory: copies the game left behind with destroyed objects aren't
        /// drawn. The renderers are gone through a few frames at a time (<see cref="ObjectSweep{T}"/>), so no
        /// frame carries the whole 3-5 ms; what's found is tuned when the sweep ends.
        /// </summary>
        private void Scan()
        {
            if (!_sweep.Running)
            {
                // Often while a hole loads in (first ~12 s for players/cosmetics), then every 10 s for later swaps.
                _nextScan = Time.unscaledTime + (_scansSinceRescan++ < 4 ? 3f : 10f);
                _edits.ForgetDestroyed();
                _known.RemoveWhere(m => m == null);
                _toon.RemoveAll(m => m == null);
                _water.RemoveAll(m => m == null);
                _terrain.RemoveAll(m => m == null);
                _sweepToon = 0;
                _sweepWater = 0;
                _sweep.Start(FindObjectsInactive.Include);
            }

            _sweep.BeginFrame();
            while (_sweep.Next(out Renderer r))
            {
                r.GetSharedMaterials(_shared);
                foreach (Material m in _shared)
                {
                    if (m == null || !_known.Add(m)) continue;
                    OnMaterialSeen?.Invoke(m);
                    Shader s = m.shader;
                    if (s == null) continue;
                    string shader = s.name;
                    if (shader == ToonShader)
                    {
                        if (!IsPlayerMaterial(m))
                        {
                            AdoptToon(m);
                            _toon.Add(m);
                            _sweepToon++;
                        }
                    }
                    else if (shader == WaterShader)
                    {
                        AdoptWater(m);
                        _water.Add(m);
                        _sweepWater++;
                    }
                }
            }
            _shared.Clear();
            if (!_sweep.EndFrame()) return;
            _lastSweepEnd = Time.unscaledTime;

            bool found = false;

            foreach (Terrain t in Terrain.activeTerrains)
            {
                Material m = t != null ? t.materialTemplate : null;
                if (m == null || _terrain.Contains(m) || !m.HasProperty("_GlitterStrength")) continue;
                if (!_edits.IsTracked(m)) _edits.AdoptFloat(m, "_GlitterStrength");
                _terrain.Add(m);
                found = true;
            }

            if (_sweepToon + _sweepWater > 0)
            {
                found = true;
                if (_announce)
                {
                    _announce = false;
                    Plugin.Log.LogInfo($"Materials tuned: {_toon.Count} toon, {_water.Count} water, {_terrain.Count} terrain " +
                                       $"(looked through {_sweep.Count} renderers in {_sweep.TotalMs:0.0} ms over {_sweep.Frames} frames).");
                }
            }
            if (found) _forceApply = true;
            // Each frame's share is capped; a sweep that took this long in all means the finding call itself
            // is slow (it can't be split).
            if (!_slowScanLogged && _sweep.TotalMs > 8.0)
            {
                _slowScanLogged = true;
                Plugin.Log.LogWarning($"Materials: looking for new materials took {_sweep.TotalMs:0.0} ms over {_sweep.Frames} frames " +
                                      $"({_sweep.Count} renderers, {_known.Count} materials). Logged once per map.");
            }
        }

        /// <summary>
        /// A toon material copied from one LightGreen already edited (cosmetics are instanced at runtime) starts
        /// with LightGreen's values; record the values they replaced as its stock.
        /// </summary>
        private void AdoptToon(Material m)
        {
            if (_edits.IsTracked(m)) return;
            _edits.AdoptColor(m, "_1st_ShadeColor");
            _edits.AdoptColor(m, "_2nd_ShadeColor");
        }

        private void AdoptWater(Material m)
        {
            if (_edits.IsTracked(m)) return;
            _edits.AdoptColor(m, "_SpecularColor");
            _edits.AdoptColor(m, "_Color");
            _edits.AdoptColor(m, "_FresnelColor");
        }

        // ---- Toon: shadow tint --------------------------------------------------------------------

        private void ApplyToon(Material m, Values v)
        {
            TintShade(m, "_1st_ShadeColor", v);
            TintShade(m, "_2nd_ShadeColor", v);
        }

        /// <summary>
        /// Players, their cosmetics and held items fade out near the camera (_CAMERAFADE_ON) and aren't cut-out
        /// foliage. Checked once at Scan time so player materials are skipped from tuning altogether.
        /// </summary>
        private static bool IsPlayerMaterial(Material m)
        {
            if (!m.IsKeywordEnabled("_CAMERAFADE_ON")) return false;
            if (!m.IsKeywordEnabled("_ALPHACUTOFFENABLE_ON")) return true;
            // Cut-out with camera fade is mostly foliage, except the face parts.
            string name = m.name;
            return name.StartsWith("Eyes", StringComparison.Ordinal) || name.StartsWith("Eyebrows", StringComparison.Ordinal) ||
                   name.StartsWith("Mouth", StringComparison.Ordinal) || name.StartsWith("Cheeks", StringComparison.Ordinal);
        }

        /// <summary>Moves a shade colour's hue toward the tint while keeping the material's own brightness.</summary>
        private void TintShade(Material m, string property, Values v)
        {
            if (!m.HasProperty(property)) return;
            Color stock = _edits.StockColor(m, property);
            if (v.ShadeStrength <= 0f)
            {
                _edits.SetColor(m, property, stock);
                return;
            }
            float stockLum = Luminance(stock);
            float tintLum = Mathf.Max(0.001f, Luminance(v.ShadeTint));
            Color target = v.ShadeTint * (stockLum / tintLum);
            Color result = Color.Lerp(stock, target, v.ShadeStrength);
            result.a = stock.a;
            _edits.SetColor(m, property, result);
        }

        // ---- Water ---------------------------------------------------------------------------------

        private void ApplyWater(Material m, Values v)
        {
            if (m.HasProperty("_SpecularColor"))
            {
                Color stock = _edits.StockColor(m, "_SpecularColor");
                Color spec = stock + v.Specular;
                spec.a = stock.a;
                _edits.SetColor(m, "_SpecularColor", spec);
            }
            if (m.HasProperty("_Color"))
            {
                Color stock = _edits.StockColor(m, "_Color");
                Color tinted = Color.Lerp(stock, stock * v.WaterTint, v.WaterBlend);
                tinted.a = stock.a;
                _edits.SetColor(m, "_Color", tinted);
            }
            if (m.HasProperty("_FresnelColor"))
            {
                Color stock = _edits.StockColor(m, "_FresnelColor");
                Color fresnel = Color.Lerp(stock, v.WaterFresnel, v.WaterBlend * 0.5f);
                fresnel.a = stock.a;
                _edits.SetColor(m, "_FresnelColor", fresnel);
            }
        }

        // ---- Terrain glints ------------------------------------------------------------------------

        private void ApplyTerrain(Material m, Values v)
        {
            float stock = _edits.StockFloat(m, "_GlitterStrength");
            _edits.SetFloat(m, "_GlitterStrength", v.Glints > 0f ? Mathf.Max(stock, stock * (1f + v.Glints)) : stock);
        }

        private static float Luminance(Color c) => 0.2126f * c.r + 0.7152f * c.g + 0.0722f * c.b;

        /// <summary>Puts every material back as the game had it.</summary>
        public void Restore()
        {
            bool sweeping = _sweep.Running;
            _sweep.Stop();
            // Nothing changed and nothing held: the quick way out (this runs every frame off a hole). A sweep cut
            // short still starts again soon rather than at the next timed scan.
            if (_edits.Count == 0 && _toon.Count == 0 && _water.Count == 0 && _terrain.Count == 0 && _known.Count == 0)
            {
                if (sweeping) Rescan();
                return;
            }
            _edits.Restore();
            _toon.Clear();
            _water.Clear();
            _terrain.Clear();
            _known.Clear();
            _applied = default;
            _forceApply = true;
            Rescan();
        }
    }
}
