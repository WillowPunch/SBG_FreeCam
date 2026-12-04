using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.Rendering;

namespace LightGreen.Core
{
    /// <summary>
    /// Material changes that can be undone. The first time a keyword or property of a material is read
    /// or set through this class, its stock value is remembered; Restore puts every one back. Values
    /// are always computed from the stock ones, so applying again never compounds.
    /// </summary>
    internal sealed class MaterialEdits
    {
        private sealed class Stock
        {
            internal readonly Dictionary<string, bool> Keywords = new Dictionary<string, bool>();
            internal readonly Dictionary<int, float> Floats = new Dictionary<int, float>();
            internal readonly Dictionary<int, Color> Colors = new Dictionary<int, Color>();
            internal readonly Dictionary<int, Vector4> Vectors = new Dictionary<int, Vector4>();
        }

        private static readonly Dictionary<string, int> PropertyIds = new Dictionary<string, int>(StringComparer.Ordinal);
        private static readonly Dictionary<(int ShaderId, int PropertyId), bool> IntegerProperties = new Dictionary<(int, int), bool>();

        private static int PropId(string property)
        {
            if (!PropertyIds.TryGetValue(property, out int id))
                PropertyIds[property] = id = Shader.PropertyToID(property);
            return id;
        }

        private readonly Dictionary<Material, Stock> _stock = new Dictionary<Material, Stock>();

        // The game copies materials at runtime (cosmetics are instanced from their asset), and a copy of an edited
        // material starts out with LightGreen's values; these let the copy be recognised and given its real stock
        // values. First by name: a copy is called "<original> (Instance)", and the original's own stock value is
        // exact. Failing that, by value (instanced copies only): which stock value each value LightGreen wrote replaced.
        private readonly Dictionary<string, Material> _byName = new Dictionary<string, Material>();
        private readonly Dictionary<int, Origins<Color>> _colorOrigins = new Dictionary<int, Origins<Color>>();
        private readonly Dictionary<int, Origins<Vector4>> _vectorOrigins = new Dictionary<int, Origins<Vector4>>();
        private readonly Dictionary<int, Origins<float>> _floatOrigins = new Dictionary<int, Origins<float>>();

        /// <summary>
        /// The stock value behind each value LightGreen wrote to one property. A value written over two different
        /// stock values says nothing about which one a copy had, so it's marked and never used.
        /// </summary>
        internal sealed class Origins<T>
        {
            private readonly Dictionary<T, T> _stock = new Dictionary<T, T>();
            private readonly HashSet<T> _ambiguous = new HashSet<T>();

            // Values change every frame during a time-of-day blend; keep the lookup from growing without end.
            internal void Remember(T value, T stock)
            {
                if (_stock.Count > 4096)
                {
                    _stock.Clear();
                    _ambiguous.Clear();
                }
                if (_ambiguous.Contains(value)) return;
                if (_stock.TryGetValue(value, out T known) && !EqualityComparer<T>.Default.Equals(known, stock))
                {
                    _stock.Remove(value);
                    _ambiguous.Add(value);
                    return;
                }
                _stock[value] = stock;
            }

            internal bool TryGet(T value, out T stock) => _stock.TryGetValue(value, out stock);
        }

        internal int Count => _stock.Count;

        private Stock For(Material m)
        {
            if (!_stock.TryGetValue(m, out Stock s))
            {
                _stock[m] = s = new Stock();
                string name = m.name;
                if (!name.EndsWith(InstanceSuffix, StringComparison.Ordinal) && (!_byName.TryGetValue(name, out Material known) || known == null))
                    _byName[name] = m;
            }
            return s;
        }

        private const string InstanceSuffix = " (Instance)";

        /// <summary>The tracked material a copy was made from, by its name, if there is one.</summary>
        private Material OriginalMaterialOf(Material copy)
        {
            string name = copy.name;
            if (!name.EndsWith(InstanceSuffix, StringComparison.Ordinal)) return null;
            while (name.EndsWith(InstanceSuffix, StringComparison.Ordinal)) name = name.Substring(0, name.Length - InstanceSuffix.Length);
            if (!_byName.TryGetValue(name, out Material original) || original == null || original == copy) return null;
            return _stock.ContainsKey(original) ? original : null;
        }

        internal bool StockKeyword(Material m, string keyword)
        {
            Stock s = For(m);
            if (!s.Keywords.TryGetValue(keyword, out bool on)) s.Keywords[keyword] = on = m.IsKeywordEnabled(keyword);
            return on;
        }

        /// <summary>
        /// True if the material's shader declares the property as an integer (Int), such as the toon
        /// shader's _FresnelEnable and _SnowEnable toggles. Cached per (shader, propertyId) so FindPropertyIndex
        /// doesn't scan the shader's property list on every write.
        /// </summary>
        private static bool IsInteger(Material m, int id)
        {
            Shader shader = m.shader;
            if (shader == null) return false;
            var key = (shader.GetInstanceID(), id);
            if (!IntegerProperties.TryGetValue(key, out bool isInt))
            {
                int index = shader.FindPropertyIndex(NameOf(id));
                isInt = index >= 0 && shader.GetPropertyType(index) == ShaderPropertyType.Int;
                if (IntegerProperties.Count > 512) IntegerProperties.Clear();
                IntegerProperties[key] = isInt;
            }
            return isInt;
        }

        private static string NameOf(int id)
        {
            foreach (KeyValuePair<string, int> pair in PropertyIds)
                if (pair.Value == id) return pair.Key;
            return "";
        }

        private static float ReadFloat(Material m, int id) =>
            IsInteger(m, id) ? m.GetInteger(id) : m.GetFloat(id);

        private static void WriteFloat(Material m, int id, float value)
        {
            if (IsInteger(m, id)) m.SetInteger(id, Mathf.RoundToInt(value));
            else m.SetFloat(id, value);
        }

        internal float StockFloat(Material m, string property)
        {
            int id = PropId(property);
            Stock s = For(m);
            if (!s.Floats.TryGetValue(id, out float v)) s.Floats[id] = v = ReadFloat(m, id);
            return v;
        }

        internal Color StockColor(Material m, string property)
        {
            int id = PropId(property);
            Stock s = For(m);
            if (!s.Colors.TryGetValue(id, out Color v)) s.Colors[id] = v = m.GetColor(id);
            return v;
        }

        internal Vector4 StockVector(Material m, string property)
        {
            int id = PropId(property);
            Stock s = For(m);
            if (!s.Vectors.TryGetValue(id, out Vector4 v)) s.Vectors[id] = v = m.GetVector(id);
            return v;
        }

        internal void SetKeyword(Material m, string keyword, bool on)
        {
            StockKeyword(m, keyword);
            if (m.IsKeywordEnabled(keyword) == on) return;
            if (on) m.EnableKeyword(keyword);
            else m.DisableKeyword(keyword);
        }

        internal void SetFloat(Material m, string property, float value)
        {
            int id = PropId(property);
            if (!m.HasProperty(id)) return;
            Stock s = For(m);
            if (!s.Floats.TryGetValue(id, out float stock)) s.Floats[id] = stock = ReadFloat(m, id);
            if (value != stock) Remember(_floatOrigins, id, value, stock);
            WriteFloat(m, id, value);
        }

        internal void SetColor(Material m, string property, Color value)
        {
            int id = PropId(property);
            if (!m.HasProperty(id)) return;
            Stock s = For(m);
            if (!s.Colors.TryGetValue(id, out Color stock)) s.Colors[id] = stock = m.GetColor(id);
            if (value != stock) Remember(_colorOrigins, id, value, stock);
            m.SetColor(id, value);
        }

        internal void SetVector(Material m, string property, Vector4 value)
        {
            int id = PropId(property);
            if (!m.HasProperty(id)) return;
            Stock s = For(m);
            if (!s.Vectors.TryGetValue(id, out Vector4 stock)) s.Vectors[id] = stock = m.GetVector(id);
            if (value != stock) Remember(_vectorOrigins, id, value, stock);
            m.SetVector(id, value);
        }

        private static void Remember<T>(Dictionary<int, Origins<T>> origins, int id, T value, T stock)
        {
            if (!origins.TryGetValue(id, out Origins<T> byValue)) origins[id] = byValue = new Origins<T>();
            byValue.Remember(value, stock);
        }

        /// <summary>
        /// The stock value of a copy's property: the original's (found by name) when the copy holds what LightGreen
        /// set on it, else the one LightGreen's value replaced, if only one did.
        /// </summary>
        private static bool Origin<T>(Dictionary<int, Origins<T>> origins, Dictionary<int, T> originalStock,
            int id, T value, T originalValue, out T stock)
        {
            if (originalStock != null && originalStock.TryGetValue(id, out stock) &&
                EqualityComparer<T>.Default.Equals(value, originalValue))
                return true;
            stock = default;
            return origins.TryGetValue(id, out Origins<T> byValue) && byValue.TryGet(value, out stock);
        }

        internal bool IsTracked(Material m) => _stock.ContainsKey(m);

        private static bool IsInstanceCopy(Material m) => m.name.EndsWith(InstanceSuffix, StringComparison.Ordinal);

        /// <summary>
        /// For a runtime-copied material seen for the first time: if this property holds a value LightGreen wrote to
        /// another material, record the value it replaced as stock. Only runs on "(Instance)" copies so fresh,
        /// untouched map materials can never be falsely adopted.
        /// </summary>
        internal bool AdoptColor(Material m, string property)
        {
            if (!IsInstanceCopy(m)) return false;
            int id = PropId(property);
            if (!m.HasProperty(id)) return false;
            Stock s = For(m);
            if (s.Colors.ContainsKey(id)) return false;
            Material original = OriginalMaterialOf(m);
            Color originalValue = original != null && original.HasProperty(id) ? original.GetColor(id) : default;
            if (!Origin(_colorOrigins, original != null ? _stock[original].Colors : null, id,
                    m.GetColor(id), originalValue, out Color stock)) return false;
            s.Colors[id] = stock;
            return true;
        }

        internal bool AdoptVector(Material m, string property)
        {
            if (!IsInstanceCopy(m)) return false;
            int id = PropId(property);
            if (!m.HasProperty(id)) return false;
            Stock s = For(m);
            if (s.Vectors.ContainsKey(id)) return false;
            Material original = OriginalMaterialOf(m);
            Vector4 originalValue = original != null && original.HasProperty(id) ? original.GetVector(id) : default;
            if (!Origin(_vectorOrigins, original != null ? _stock[original].Vectors : null, id,
                    m.GetVector(id), originalValue, out Vector4 stock)) return false;
            s.Vectors[id] = stock;
            return true;
        }

        internal bool AdoptFloat(Material m, string property)
        {
            if (!IsInstanceCopy(m)) return false;
            int id = PropId(property);
            if (!m.HasProperty(id)) return false;
            Stock s = For(m);
            if (s.Floats.ContainsKey(id)) return false;
            Material original = OriginalMaterialOf(m);
            float originalValue = original != null && original.HasProperty(id) ? ReadFloat(original, id) : 0f;
            if (!Origin(_floatOrigins, original != null ? _stock[original].Floats : null, id,
                    ReadFloat(m, id), originalValue, out float stock)) return false;
            s.Floats[id] = stock;
            return true;
        }

        /// <summary>Records a keyword's stock state when it's known to differ from the current one.</summary>
        internal void AdoptKeyword(Material m, string keyword, bool stock)
        {
            Stock s = For(m);
            if (!s.Keywords.ContainsKey(keyword)) s.Keywords[keyword] = stock;
        }

        /// <summary>Forgets materials that were destroyed with their scene.</summary>
        internal void ForgetDestroyed()
        {
            foreach (Material dead in _stock.Keys.Where(m => m == null).ToList())
                _stock.Remove(dead);
            foreach (string name in _byName.Where(pair => pair.Value == null).Select(pair => pair.Key).ToList())
                _byName.Remove(name);
        }

        internal void Restore()
        {
            foreach (KeyValuePair<Material, Stock> pair in _stock)
            {
                Material m = pair.Key;
                if (m == null) continue;
                Stock s = pair.Value;
                foreach (KeyValuePair<int, float> f in s.Floats) WriteFloat(m, f.Key, f.Value);
                foreach (KeyValuePair<int, Color> c in s.Colors) m.SetColor(c.Key, c.Value);
                foreach (KeyValuePair<int, Vector4> v in s.Vectors) m.SetVector(v.Key, v.Value);
                foreach (KeyValuePair<string, bool> k in s.Keywords)
                {
                    if (m.IsKeywordEnabled(k.Key) == k.Value) continue;
                    if (k.Value) m.EnableKeyword(k.Key);
                    else m.DisableKeyword(k.Key);
                }
            }
            _stock.Clear();
            _byName.Clear();
            _colorOrigins.Clear();
            _vectorOrigins.Clear();
            _floatOrigins.Clear();
        }
    }
}
