using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Web.Script.Serialization;

namespace FluxDown.Core
{
    public static class JsonHelper
    {
        private static JavaScriptSerializer CreateSerializer()
        {
            return new JavaScriptSerializer { MaxJsonLength = int.MaxValue, RecursionLimit = 64 };
        }

        public static string Serialize(object obj)
        {
            return CreateSerializer().Serialize(obj);
        }

        public static string SerializeIndented(object obj, int indent = 0)
        {
            string pad = new string(' ', indent * 2);
            string padInner = new string(' ', (indent + 1) * 2);

            if (obj == null) return "null";
            if (obj is bool) return ((bool)obj) ? "true" : "false";
            if (obj is string) return CreateSerializer().Serialize(obj);
            if (obj is int || obj is long || obj is double || obj is float || obj is decimal)
                return Convert.ToString(obj, CultureInfo.InvariantCulture);

            var dict = obj as IDictionary;
            if (dict != null)
            {
                if (dict.Count == 0) return "{}";
                var sb = new StringBuilder("{\n");
                int idx = 0;
                foreach (DictionaryEntry de in dict)
                {
                    if (idx++ > 0) sb.Append(",\n");
                    sb.Append(padInner)
                      .Append(CreateSerializer().Serialize(de.Key.ToString()))
                      .Append(": ")
                      .Append(SerializeIndented(de.Value, indent + 1));
                }
                sb.Append("\n").Append(pad).Append("}");
                return sb.ToString();
            }

            var list = obj as IEnumerable;
            if (list != null)
            {
                var items = new List<string>();
                foreach (object item in list)
                    items.Add(SerializeIndented(item, indent + 1));
                if (items.Count == 0) return "[]";
                return "[\n" + padInner + string.Join(",\n" + padInner, items.ToArray()) + "\n" + pad + "]";
            }

            return CreateSerializer().Serialize(obj);
        }

        public static Dictionary<string, object> ParseObject(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
                return new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            var raw = CreateSerializer().DeserializeObject(json) as Dictionary<string, object>;
            if (raw == null)
                return new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            return new Dictionary<string, object>(raw, StringComparer.OrdinalIgnoreCase);
        }

        public static string GetString(IDictionary<string, object> d, string key, string defVal = null)
        {
            if (d == null) return defVal;
            object v;
            if (!d.TryGetValue(key, out v) || v == null) return defVal;
            return v.ToString();
        }

        public static int GetInt(IDictionary<string, object> d, string key, int defVal = 0)
        {
            if (d == null) return defVal;
            object v;
            if (!d.TryGetValue(key, out v) || v == null) return defVal;
            int r;
            if (v is int) return (int)v;
            if (int.TryParse(v.ToString(), out r)) return r;
            return defVal;
        }

        public static long GetLong(IDictionary<string, object> d, string key, long defVal = 0L)
        {
            if (d == null) return defVal;
            object v;
            if (!d.TryGetValue(key, out v) || v == null) return defVal;
            long r;
            if (v is long) return (long)v;
            if (v is int) return (int)v;
            if (long.TryParse(v.ToString(), out r)) return r;
            return defVal;
        }

        public static bool GetBool(IDictionary<string, object> d, string key, bool defVal = false)
        {
            if (d == null) return defVal;
            object v;
            if (!d.TryGetValue(key, out v) || v == null) return defVal;
            if (v is bool) return (bool)v;
            bool r;
            if (bool.TryParse(v.ToString(), out r)) return r;
            if (v.ToString() == "1") return true;
            if (v.ToString() == "0") return false;
            return defVal;
        }

        public static Dictionary<string, string> GetStringMap(IDictionary<string, object> d, string key)
        {
            var res = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (d == null) return res;
            object v;
            if (!d.TryGetValue(key, out v) || v == null) return res;
            var sub = v as IDictionary<string, object>;
            if (sub != null)
            {
                foreach (var kv in sub)
                {
                    if (kv.Value != null)
                        res[kv.Key] = kv.Value.ToString();
                }
            }
            return res;
        }
    }
}
