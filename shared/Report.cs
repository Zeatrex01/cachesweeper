// ============================================================================
//  REPORT - the windowless mode every app in the suite shares.
//
//    <App>.exe --report [--out <file>] [app arguments]
//
//  runs the app's own read-only scan without a window and writes the result
//  as JSON. A scan made in the window is saved the same way, so the last
//  result can always be read back. Default place:
//
//    results\<App>-latest.json   next to the exe
//
//  A report only measures and lists. No app deletes, moves or changes
//  anything in this mode; every destructive action stays in the window,
//  behind the user's own confirmation.
// ============================================================================

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows.Forms;

namespace DevSuite
{
    public static class Report
    {
        public const int Format = 1;

        // Options that take a value; everything else starting with "--" is a flag.
        static readonly string[] ValueOptions = { "--out", "--efu" };

        public static bool Requested(string[] args)
        {
            return args != null && Array.IndexOf(args, "--report") >= 0;
        }

        /// <summary>The value after an option, or null.</summary>
        public static string Option(string[] args, string name)
        {
            if (args == null) return null;
            for (int i = 0; i < args.Length - 1; i++)
                if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase)) return args[i + 1];
            return null;
        }

        /// <summary>The arguments that are not options: folders and files.</summary>
        public static List<string> Operands(string[] args)
        {
            var list = new List<string>();
            if (args == null) return list;
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (a.StartsWith("--"))
                {
                    if (Array.IndexOf(ValueOptions, a.ToLowerInvariant()) >= 0) i++;
                    continue;
                }
                list.Add(a);
            }
            return list;
        }

        public static string DefaultPath(string app)
        {
            return Path.Combine(Path.Combine(Application.StartupPath, "results"), app + "-latest.json");
        }

        public static string OutPath(string[] args, string app)
        {
            return Option(args, "--out") ?? DefaultPath(app);
        }

        /// <summary>Writes the report atomically. Never throws: returns the error text, or null.</summary>
        public static string Write(string app, object data, string path)
        {
            try
            {
                var env = new Dictionary<string, object>
                {
                    { "app", app },
                    { "format", Format },
                    { "version", Application.ProductVersion },
                    { "made", DateTime.Now },
                    { "readOnly", true },
                    { "data", data }
                };
                string full = Path.GetFullPath(path);
                Directory.CreateDirectory(Path.GetDirectoryName(full));
                string tmp = full + ".tmp";
                File.WriteAllText(tmp, Json(env), new UTF8Encoding(false));
                if (File.Exists(full)) File.Replace(tmp, full, null);
                else File.Move(tmp, full);
                return null;
            }
            catch (Exception ex) { return ex.Message; }
        }

        /// <summary>Small JSON writer for dictionaries, lists, strings, numbers, booleans and dates.</summary>
        public static string Json(object v)
        {
            var sb = new StringBuilder();
            Emit(sb, v, 0);
            sb.Append('\n');
            return sb.ToString();
        }

        static void Emit(StringBuilder sb, object v, int depth)
        {
            if (v == null) { sb.Append("null"); return; }
            if (v is string) { Str(sb, (string)v); return; }
            if (v is bool) { sb.Append((bool)v ? "true" : "false"); return; }
            if (v is DateTime)
            {
                var d = (DateTime)v;
                if (d == DateTime.MinValue) sb.Append("null");
                else Str(sb, d.ToString("yyyy-MM-ddTHH:mm:ssK", CultureInfo.InvariantCulture));
                return;
            }
            if (v is int || v is long || v is short || v is byte || v is uint || v is ulong)
            { sb.Append(Convert.ToString(v, CultureInfo.InvariantCulture)); return; }
            if (v is double || v is float || v is decimal)
            {
                double x = Convert.ToDouble(v, CultureInfo.InvariantCulture);
                sb.Append(double.IsNaN(x) || double.IsInfinity(x) ? "null" : x.ToString("R", CultureInfo.InvariantCulture));
                return;
            }
            string pad = new string(' ', (depth + 1) * 2), end = new string(' ', depth * 2);
            var map = v as IDictionary;
            if (map != null)
            {
                if (map.Count == 0) { sb.Append("{}"); return; }
                sb.Append("{\n");
                bool first = true;
                foreach (DictionaryEntry kv in map)
                {
                    if (!first) sb.Append(",\n");
                    first = false;
                    sb.Append(pad); Str(sb, Convert.ToString(kv.Key, CultureInfo.InvariantCulture)); sb.Append(": ");
                    Emit(sb, kv.Value, depth + 1);
                }
                sb.Append('\n').Append(end).Append('}');
                return;
            }
            var seq = v as IEnumerable;
            if (seq != null)
            {
                var items = new List<object>();
                foreach (var x in seq) items.Add(x);
                if (items.Count == 0) { sb.Append("[]"); return; }
                sb.Append("[\n");
                for (int i = 0; i < items.Count; i++)
                {
                    if (i > 0) sb.Append(",\n");
                    sb.Append(pad);
                    Emit(sb, items[i], depth + 1);
                }
                sb.Append('\n').Append(end).Append(']');
                return;
            }
            Str(sb, v.ToString());
        }

        static void Str(StringBuilder sb, string s)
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
                        if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                        else sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
        }
    }
}
