using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
namespace CityPerformance.TraceReport
{
    // A trace export that cannot be read or combined safely. The message is shown to the user as is.
    public sealed class TraceException : Exception { public TraceException(string message) : base(message) { } }

    // One CSV as columns by header name, so exports from older versions with fewer columns still load.
    public sealed class Table
    {
        private readonly Dictionary<string, double[]> columns = new Dictionary<string, double[]>(StringComparer.Ordinal);
        public int Rows { get; private set; }
        public bool Has(string name) => columns.ContainsKey(name);
        // NaN for a missing column or an NA cell: unavailable is never zero cost.
        public double Get(string name, int row) => columns.TryGetValue(name, out var values) ? values[row] : double.NaN;
        public static Table Read(TextReader reader, string source)
        {
            string header = reader.ReadLine();
            if (string.IsNullOrWhiteSpace(header)) throw new TraceException(source + ": empty file");
            string[] names = header.Split(',');
            var cells = names.Select(_ => new List<double>()).ToArray();
            int line = 1;
            for (string text = reader.ReadLine(); text != null; text = reader.ReadLine())
            {
                line++;
                if (text.Length == 0) continue;
                string[] parts = text.Split(',');
                if (parts.Length != names.Length)
                    throw new TraceException($"{source}: line {line} has {parts.Length} fields, expected {names.Length} (incomplete export?)");
                for (int i = 0; i < parts.Length; i++)
                {
                    double value = double.NaN;
                    if (parts[i] != "NA" && !double.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out value))
                        throw new TraceException($"{source}: line {line}, column {names[i]}: '{parts[i]}' is not a number");
                    cells[i].Add(value);
                }
            }
            var table = new Table { Rows = cells[0].Count };
            for (int i = 0; i < names.Length; i++) table.columns[names[i]] = cells[i].ToArray();
            return table;
        }
    }

    public sealed class MethodCounter { public string Name; public long Calls, Exceptions; public double TotalMs, MaxMs; }
    public sealed class Autosave { public string Mode, Error; public double MainCallMs; }

    // The -capabilities.txt file: "key=value; key=value" lines plus method, assembly and AUTOSAVE records.
    public sealed class Metadata
    {
        public readonly Dictionary<string, string> Values = new Dictionary<string, string>(StringComparer.Ordinal);
        public readonly SortedDictionary<string, string> Assemblies = new SortedDictionary<string, string>(StringComparer.Ordinal);
        public readonly List<MethodCounter> Methods = new List<MethodCounter>();
        public readonly List<Autosave> Autosaves = new List<Autosave>();
        public readonly Dictionary<int, string> MethodNames = new Dictionary<int, string>();
        public string this[string key] => Values.TryGetValue(key, out var value) ? value : null;
        public double Number(string key) => ParseNumber(this[key]);
        private static double ParseNumber(string text) =>
            double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : double.NaN;

        public static Metadata Read(IEnumerable<string> lines)
        {
            var result = new Metadata();
            foreach (string line in lines)
            {
                if (line.StartsWith("assembly=", StringComparison.Ordinal)) { result.AddAssembly(line.Substring(9)); continue; }
                if (line.StartsWith("recorder: ", StringComparison.Ordinal) || line.StartsWith("camera_id=", StringComparison.Ordinal)) continue;
                if (line.StartsWith("AUTOSAVE ", StringComparison.Ordinal))
                {
                    var save = Fields(line.Substring(9));
                    result.Autosaves.Add(new Autosave { Mode = Value(save, "mode") ?? "unknown", Error = Value(save, "error") ?? "none", MainCallMs = ParseNumber(Value(save, "main_call_ms")) });
                    continue;
                }
                if (line.StartsWith("method_id=", StringComparison.Ordinal)) { result.AddMethod(Fields(line)); continue; }
                result.AddValues(line);
            }
            return result;
        }
        private void AddAssembly(string fullName)
        {
            string[] parts = fullName.Split(new[] { ", " }, StringSplitOptions.None);
            string version = parts.FirstOrDefault(p => p.StartsWith("Version=", StringComparison.Ordinal));
            Assemblies[parts[0]] = version == null ? "?" : version.Substring(8);
        }
        private void AddMethod(List<KeyValuePair<string, string>> fields)
        {
            string name = Value(fields, "name") ?? "?";
            if (int.TryParse(Value(fields, "method_id"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int id)) MethodNames[id] = name;
            double calls = ParseNumber(Value(fields, "calls")), errors = ParseNumber(Value(fields, "exceptions"));
            Methods.Add(new MethodCounter { Name = name, Calls = double.IsNaN(calls) ? 0 : (long)calls, Exceptions = double.IsNaN(errors) ? 0 : (long)errors,
                TotalMs = ParseNumber(Value(fields, "inclusive_ms")), MaxMs = ParseNumber(Value(fields, "max_ms")) });
        }
        // Several lines reuse bare keys such as "installed" and "faulted"; those take the name of the feature that
        // starts the line ("alerts_opt_requested=True; installed=True" gives alerts_opt_installed).
        private void AddValues(string line)
        {
            string feature = null;
            bool prefixAll = false;
            if (line.StartsWith("TREE ", StringComparison.Ordinal)) { feature = "trees"; prefixAll = true; line = line.Substring(5); }
            else if (line.StartsWith("cinematic ", StringComparison.Ordinal)) { feature = "cinematic"; prefixAll = true; line = line.Substring(10); }
            foreach (var field in Fields(line))
            {
                string key = field.Key;
                if (feature == null && key.EndsWith("_requested", StringComparison.Ordinal)) feature = key.Substring(0, key.Length - 10);
                if (feature != null && (prefixAll || key == "installed" || key == "faulted")) key = feature + "_" + key;
                if (!Values.ContainsKey(key)) Values[key] = field.Value;
            }
        }
        private static List<KeyValuePair<string, string>> Fields(string line)
        {
            var result = new List<KeyValuePair<string, string>>();
            foreach (string part in line.Split(new[] { "; " }, StringSplitOptions.None))
            {
                int equals = part.IndexOf('=');
                if (equals > 0 && part.IndexOf(' ', 0, equals) < 0) result.Add(new KeyValuePair<string, string>(part.Substring(0, equals), part.Substring(equals + 1)));
            }
            return result;
        }
        private static string Value(List<KeyValuePair<string, string>> fields, string key) => fields.FirstOrDefault(f => f.Key == key).Value;
    }

    public sealed class TraceFile
    {
        public string Name, FullPath;
        public Table Frames, Hitches, Methods;
        public Metadata Meta;
        public bool HasMetadata;
        public string Session => Meta["session_started_utc"];
        // The export's own version= line said 0.4.2 long after 0.4.2; the assembly identity is the real version.
        public string ModVersion => Meta.Assemblies.TryGetValue("CityPerformance", out var version) ? version : "?";

        private const string CsvEnd = ".csv", HitchEnd = "-hitches.csv", MethodEnd = "-methods.csv", MetaEnd = "-capabilities.txt";
        private static readonly string[] Ends = { HitchEnd, MethodEnd, MetaEnd, CsvEnd }; // CsvEnd last: it also ends two others.
        private static string Stem(string path)
        {
            string end = Ends.FirstOrDefault(e => path.EndsWith(e, StringComparison.OrdinalIgnoreCase));
            return end == null ? path : path.Substring(0, path.Length - end.Length);
        }
        public static TraceFile Load(string path)
        {
            string stem = Stem(path);
            if (!File.Exists(stem + CsvEnd)) throw new TraceException("No trace at " + stem + CsvEnd);
            bool hasMetadata = File.Exists(stem + MetaEnd);
            return new TraceFile
            {
                Name = Path.GetFileName(stem), FullPath = Path.GetFullPath(stem + CsvEnd),
                Frames = Csv(stem + CsvEnd, "frame", "focused", "monotonic_seconds", "wall_ms"),
                Hitches = File.Exists(stem + HitchEnd) ? Csv(stem + HitchEnd, "frame", "monotonic_seconds", "wall_ms") : null,
                Methods = File.Exists(stem + MethodEnd) ? Csv(stem + MethodEnd, "method_id", "frame", "inclusive_ms") : null,
                Meta = Metadata.Read(hasMetadata ? File.ReadAllLines(stem + MetaEnd) : new string[0]), HasMetadata = hasMetadata
            };
        }
        // True for a path whose file name belongs to an export: one of the inputs, or anything named like a trace.
        // Names rather than full paths, so another spelling of the same folder cannot slip through.
        public static bool IsExport(string path, IEnumerable<string> inputs)
        {
            string name = Path.GetFileName(path);
            bool Same(string other) => string.Equals(name, other, StringComparison.OrdinalIgnoreCase);
            return name.StartsWith("trace-", StringComparison.OrdinalIgnoreCase) && Ends.Any(e => name.EndsWith(e, StringComparison.OrdinalIgnoreCase)) ||
                inputs.Any(i => Same(Path.GetFileName(i)) || Ends.Any(e => Same(Path.GetFileName(Stem(i)) + e)));
        }
        // A folder means every trace directly inside it.
        public static List<string> Expand(IEnumerable<string> paths)
        {
            var result = new List<string>();
            foreach (string path in paths)
            {
                if (!Directory.Exists(path)) { result.Add(path); continue; }
                var found = Directory.GetFiles(path, "trace-*.csv")
                    .Where(p => !p.EndsWith(HitchEnd, StringComparison.OrdinalIgnoreCase) && !p.EndsWith(MethodEnd, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(p => p, StringComparer.Ordinal).ToArray();
                if (found.Length == 0) throw new TraceException("No trace-*.csv files in " + path);
                result.AddRange(found);
            }
            return result;
        }
        private static Table Csv(string path, params string[] required)
        {
            using (var reader = new StreamReader(path))
            {
                var table = Table.Read(reader, Path.GetFileName(path));
                foreach (string name in required)
                    if (!table.Has(name)) throw new TraceException(Path.GetFileName(path) + ": missing column " + name + " (not a City Performance trace?)");
                return table;
            }
        }
    }
}
