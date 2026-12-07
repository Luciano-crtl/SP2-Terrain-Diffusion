using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace SP2TerrainDiffusion.Worlds
{
    /// <summary>
    /// Small JSON reader: objects become Dictionary&lt;string, object&gt;, arrays List&lt;object&gt;, numbers double,
    /// plus string/bool/null. Enough for mapgen's manifest.json and assets.json (Unity's JsonUtility cannot read
    /// mod-assembly classes reliably).
    /// </summary>
    internal static class MiniJson
    {
        public static object Parse(string json)
        {
            int i = 0;
            object v = Value(json, ref i);
            Skip(json, ref i);
            if (i != json.Length)
            {
                throw new FormatException($"JSON: trailing data at {i}");
            }
            return v;
        }

        public static Dictionary<string, object> Obj(object o, string key)
        {
            return (o as Dictionary<string, object>) != null && ((Dictionary<string, object>)o).TryGetValue(key, out object v)
                ? v as Dictionary<string, object>
                : null;
        }

        public static List<object> Arr(object o, string key)
        {
            return o is Dictionary<string, object> d && d.TryGetValue(key, out object v) ? v as List<object> : null;
        }

        public static string Str(object o, string key, string fallback = "")
        {
            return o is Dictionary<string, object> d && d.TryGetValue(key, out object v) && v is string s ? s : fallback;
        }

        public static double Num(object o, string key, double fallback = 0)
        {
            return o is Dictionary<string, object> d && d.TryGetValue(key, out object v) && v is double x ? x : fallback;
        }

        public static bool Bool(object o, string key, bool fallback = false)
        {
            return o is Dictionary<string, object> d && d.TryGetValue(key, out object v) && v is bool b ? b : fallback;
        }

        private static void Skip(string s, ref int i)
        {
            while (i < s.Length && char.IsWhiteSpace(s[i]))
            {
                i++;
            }
        }

        private static object Value(string s, ref int i)
        {
            Skip(s, ref i);
            if (i >= s.Length)
            {
                throw new FormatException("JSON: unexpected end");
            }
            char c = s[i];
            switch (c)
            {
                case '{':
                {
                    var d = new Dictionary<string, object>();
                    i++;
                    Skip(s, ref i);
                    if (s[i] == '}')
                    {
                        i++;
                        return d;
                    }
                    while (true)
                    {
                        Skip(s, ref i);
                        string key = String(s, ref i);
                        Skip(s, ref i);
                        Expect(s, ref i, ':');
                        d[key] = Value(s, ref i);
                        Skip(s, ref i);
                        if (s[i] == ',')
                        {
                            i++;
                            continue;
                        }
                        Expect(s, ref i, '}');
                        return d;
                    }
                }
                case '[':
                {
                    var l = new List<object>();
                    i++;
                    Skip(s, ref i);
                    if (s[i] == ']')
                    {
                        i++;
                        return l;
                    }
                    while (true)
                    {
                        l.Add(Value(s, ref i));
                        Skip(s, ref i);
                        if (s[i] == ',')
                        {
                            i++;
                            continue;
                        }
                        Expect(s, ref i, ']');
                        return l;
                    }
                }
                case '"':
                    return String(s, ref i);
                case 't':
                    i += 4;
                    return true;
                case 'f':
                    i += 5;
                    return false;
                case 'n':
                    i += 4;
                    return null;
                default:
                {
                    int start = i;
                    while (i < s.Length && "+-0123456789.eE".IndexOf(s[i]) >= 0)
                    {
                        i++;
                    }
                    string num = s.Substring(start, i - start);
                    if (num.Length == 0)
                    {
                        throw new FormatException($"JSON: unexpected '{c}' at {i}");
                    }
                    return double.Parse(num, NumberStyles.Float, CultureInfo.InvariantCulture);
                }
            }
        }

        private static void Expect(string s, ref int i, char c)
        {
            if (i >= s.Length || s[i] != c)
            {
                throw new FormatException($"JSON: expected '{c}' at {i}");
            }
            i++;
        }

        private static string String(string s, ref int i)
        {
            Expect(s, ref i, '"');
            var sb = new StringBuilder();
            while (i < s.Length)
            {
                char c = s[i++];
                if (c == '"')
                {
                    return sb.ToString();
                }
                if (c != '\\')
                {
                    sb.Append(c);
                    continue;
                }
                char e = s[i++];
                switch (e)
                {
                    case 'n': sb.Append('\n'); break;
                    case 't': sb.Append('\t'); break;
                    case 'r': sb.Append('\r'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'u':
                        sb.Append((char)Convert.ToInt32(s.Substring(i, 4), 16));
                        i += 4;
                        break;
                    default: sb.Append(e); break;
                }
            }
            throw new FormatException("JSON: unterminated string");
        }
    }
}
