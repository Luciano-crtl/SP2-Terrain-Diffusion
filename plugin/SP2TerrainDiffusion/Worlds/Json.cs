using System.Collections;
using System.Globalization;
using System.Text;

namespace SP2TerrainDiffusion.Worlds
{
    /// <summary>
    /// Minimal JSON writer for plain values, IDictionary and IEnumerable. Unity's JsonUtility cannot serialise
    /// classes from runtime-loaded mod assemblies, so dumps are built from dictionaries and lists instead.
    /// </summary>
    internal static class Json
    {
        public static string Write(object value)
        {
            var sb = new StringBuilder();
            WriteValue(sb, value, 0);
            return sb.ToString();
        }

        private static void Indent(StringBuilder sb, int depth)
        {
            sb.Append('\n').Append(' ', depth * 2);
        }

        private static void WriteValue(StringBuilder sb, object value, int depth)
        {
            switch (value)
            {
                case null:
                    sb.Append("null");
                    break;
                case string s:
                    WriteString(sb, s);
                    break;
                case bool b:
                    sb.Append(b ? "true" : "false");
                    break;
                case float f:
                    sb.Append(f.ToString("R", CultureInfo.InvariantCulture));
                    break;
                case double d:
                    sb.Append(d.ToString("R", CultureInfo.InvariantCulture));
                    break;
                case int or long or short or uint:
                    sb.Append(System.Convert.ToString(value, CultureInfo.InvariantCulture));
                    break;
                case IDictionary dict:
                {
                    sb.Append('{');
                    bool first = true;
                    foreach (DictionaryEntry e in dict)
                    {
                        if (!first)
                        {
                            sb.Append(',');
                        }
                        first = false;
                        Indent(sb, depth + 1);
                        WriteString(sb, e.Key.ToString());
                        sb.Append(": ");
                        WriteValue(sb, e.Value, depth + 1);
                    }
                    if (!first)
                    {
                        Indent(sb, depth);
                    }
                    sb.Append('}');
                    break;
                }
                case IEnumerable list:
                {
                    sb.Append('[');
                    bool first = true;
                    foreach (object item in list)
                    {
                        if (!first)
                        {
                            sb.Append(',');
                        }
                        first = false;
                        Indent(sb, depth + 1);
                        WriteValue(sb, item, depth + 1);
                    }
                    if (!first)
                    {
                        Indent(sb, depth);
                    }
                    sb.Append(']');
                    break;
                }
                default:
                    WriteString(sb, value.ToString());
                    break;
            }
        }

        private static void WriteString(StringBuilder sb, string s)
        {
            sb.Append('"');
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20)
                        {
                            sb.Append("\\u").Append(((int)c).ToString("x4"));
                        }
                        else
                        {
                            sb.Append(c);
                        }
                        break;
                }
            }
            sb.Append('"');
        }
    }
}
