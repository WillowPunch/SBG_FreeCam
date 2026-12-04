using System.Collections.Generic;
using LightGreen.Core;
using UnityEngine;

namespace LightGreen.Systems
{
    /// <summary>One light someone wants this frame.</summary>
    internal struct LightRequest
    {
        internal Vector3 Position;
        internal Color Color;
        internal float Intensity;
        internal float Range;
        /// <summary>Asks for a shadow; only the most important few get one.</summary>
        internal bool Shadows;
        /// <summary>How much it matters, before distance: higher wins a light when there are too many.</summary>
        internal float Priority;
        /// <summary>0 for a point light; otherwise a spot light this wide (degrees), pointing straight down.</summary>
        internal float SpotAngle;
        /// <summary>Set by the pool before it sorts: how much this light wins (see LightPool.Score).</summary>
        internal float Rank;
    }

    /// <summary>
    /// A fixed set of URP lights (point, or spot pointing down) that LightGreen hands out each frame: explosions,
    /// muzzle flashes, rocket trails, lightning and City lampposts ask for one during the frame, and
    /// this feature, run after all of them, gives the lights to the most important (by priority, then nearness to
    /// the camera and brightness). The few most important that ask for it cast shadows through URP's extra-light
    /// shadow atlas. Lights nobody asked for are switched off. The game's own lights are never touched.
    ///
    /// URP only draws these with the game's Dynamic Lighting setting on (its other pipeline assets have no extra
    /// lights); with it off they cost nothing and show nothing.
    /// </summary>
    internal sealed class LightPool : IFeature
    {
        /// <summary>Lights at most at once, and shadowed lights at most (each point-light shadow costs six atlas slices).</summary>
        private const int Size = 24;
        private const int MaxShadows = 2;
        private const int MaxRequests = 512;
        private const float ShadowStrength = 0.85f;
        private static readonly Quaternion DownRotation = Quaternion.LookRotation(Vector3.down, Vector3.forward);

        private struct SlotState
        {
            internal bool Active;
            internal Vector3 Position;
            internal LightType Type;
            internal float SpotAngle;
            internal Color Color;
            internal float Intensity;
            internal float Range;
            internal LightShadows Shadows;
        }

        private readonly List<LightRequest> _requests = new List<LightRequest>();
        private readonly Light[] _lights = new Light[Size];
        private readonly SlotState[] _slots = new SlotState[Size];
        private GameObject _root;
        private bool _anyOn;
        private bool _broken;

        public string Name => "Light pool";

        /// <summary>Asks for a light this frame. Ignored outside a hole, with LightGreen off, or if the pool failed.</summary>
        internal void Request(LightRequest request)
        {
            if (_broken || !GameEvents.InHole || _requests.Count >= MaxRequests) return;
            if (request.Intensity > 0.001f && request.Range > 0.01f) _requests.Add(request);
        }

        public void Apply()
        {
            if (!GameEvents.InHole)
            {
                Restore();
                return;
            }
            if (_requests.Count == 0 && !_anyOn) return;
            try
            {
                EnsureLights();

            Camera camera = GameManager.Camera;
            Vector3 eye = camera != null ? camera.transform.position : Vector3.zero;
            // Most important first: priority, then how near and how bright. Each scored once, then sorted without garbage.
            for (int i = 0; i < _requests.Count; i++)
            {
                LightRequest request = _requests[i];
                request.Rank = Score(request, eye);
                _requests[i] = request;
            }
            _requests.Sort(ByRank);

            int shadows = 0;
            bool anyOn = false;
            for (int i = 0; i < Size; i++)
            {
                Light light = _lights[i];
                if (light == null) continue;
                ref SlotState s = ref _slots[i];
                if (i >= _requests.Count)
                {
                    if (s.Active || light.enabled)
                    {
                        light.enabled = false;
                        s.Active = false;
                    }
                    continue;
                }
                LightRequest r = _requests[i];
                LightType type = r.SpotAngle > 0f ? LightType.Spot : LightType.Point;
                bool shadowed = r.Shadows && shadows < MaxShadows;
                if (shadowed) shadows++;
                LightShadows wanted = shadowed ? LightShadows.Soft : LightShadows.None;

                if (!s.Active || s.Position != r.Position)
                {
                    light.transform.position = r.Position;
                    s.Position = r.Position;
                }
                if (!s.Active || s.Type != type)
                {
                    light.type = type;
                    if (type == LightType.Spot) light.transform.rotation = DownRotation;
                    s.Type = type;
                }
                if (type == LightType.Spot && (!s.Active || !Mathf.Approximately(s.SpotAngle, r.SpotAngle)))
                {
                    light.spotAngle = r.SpotAngle;
                    light.innerSpotAngle = r.SpotAngle * 0.6f;
                    s.SpotAngle = r.SpotAngle;
                }
                if (!s.Active || s.Color != r.Color)
                {
                    light.color = r.Color;
                    s.Color = r.Color;
                }
                if (!s.Active || !Mathf.Approximately(s.Intensity, r.Intensity))
                {
                    light.intensity = r.Intensity;
                    s.Intensity = r.Intensity;
                }
                if (!s.Active || !Mathf.Approximately(s.Range, r.Range))
                {
                    light.range = r.Range;
                    s.Range = r.Range;
                }
                if (!s.Active || s.Shadows != wanted)
                {
                    light.shadows = wanted;
                    s.Shadows = wanted;
                }
                if (!s.Active || !light.enabled)
                {
                    light.enabled = true;
                    s.Active = true;
                }
                anyOn = true;
            }
            _anyOn = anyOn;
            _requests.Clear();
            }
            catch
            {
                _broken = true;
                _anyOn = true;   // force Restore() to sweep and disable every slot after a mid-loop failure
                throw;
            }
        }

        private static readonly System.Comparison<LightRequest> ByRank = (a, b) => b.Rank.CompareTo(a.Rank);

        private static float Score(LightRequest r, Vector3 eye) =>
            r.Priority * 1000f + r.Intensity * r.Range / (1f + Vector3.Distance(r.Position, eye) / 30f);

        private void EnsureLights()
        {
            if (_root != null) return;
            _root = new GameObject("LightGreen lights") { hideFlags = HideFlags.DontSave };
            Object.DontDestroyOnLoad(_root);
            for (int i = 0; i < Size; i++)
            {
                var go = new GameObject($"LightGreen light {i}") { hideFlags = HideFlags.DontSave };
                go.transform.SetParent(_root.transform, false);
                Light light = go.AddComponent<Light>();
                light.type = LightType.Point;
                light.shadows = LightShadows.None;
                light.shadowStrength = ShadowStrength;
                light.renderMode = LightRenderMode.ForcePixel;
                light.enabled = false;
                _lights[i] = light;
            }
        }

        /// <summary>Every pooled light off.</summary>
        public void Restore()
        {
            _requests.Clear();
            if (!_anyOn) return;
            _anyOn = false;
            for (int i = 0; i < Size; i++)
            {
                if (_lights[i] != null) _lights[i].enabled = false;
                _slots[i].Active = false;
            }
        }

        internal void Destroy()
        {
            if (_root != null) Object.Destroy(_root);
            _root = null;
        }
    }
}
