using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
namespace CityPerformance.TraceReport
{
    internal static class Program
    {
        private const string Usage = @"Reads City Performance trace exports. Never starts the game and never changes a trace.

  TraceReport <trace>                                      report on one trace
  TraceReport --base <trace>... --new <trace>...           compare two groups of runs

<trace> is the trace-*.csv file, or a folder of traces when comparing.
  --warmup <seconds>   leave out this much focused play from the start of each session (default 30)
  --out <file>         write the Markdown report to a file instead of the console; an existing file is
                       replaced only if it is an earlier, unedited report

Exit codes: 0 report written, 1 a trace cannot be used, 2 wrong arguments.";

        internal static int Main(string[] args)
        {
            var groups = new Dictionary<string, List<string>> { ["single"] = new List<string>(), ["--base"] = new List<string>(), ["--new"] = new List<string>() };
            string target = "single", output = null; double warmUp = 30;
            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i];
                if (arg == "--help" || arg == "-h") { Console.WriteLine(Usage); return 0; }
                if (arg == "--base" || arg == "--new") target = arg;
                else if (arg == "--warmup" && i + 1 < args.Length && double.TryParse(args[i + 1], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out warmUp)) i++;
                else if (arg == "--out" && i + 1 < args.Length) output = args[++i];
                else if (arg.StartsWith("--", StringComparison.Ordinal)) return Fail("Unknown or incomplete option: " + arg + "\n\n" + Usage, 2);
                else groups[target].Add(arg);
            }
            List<string> single = groups["single"], baseline = groups["--base"], candidate = groups["--new"];
            bool compare = single.Count == 0 && baseline.Count > 0 && candidate.Count > 0;
            if (!compare && !(single.Count == 1 && baseline.Count == 0 && candidate.Count == 0)) return Fail(Usage, 2);
            try
            {
                if (output != null)
                {
                    if (TraceFile.IsExport(output, TraceFile.Expand(single.Concat(baseline).Concat(candidate))))
                        return Fail("--out would write over a trace export: " + output + ". Choose another name, such as report.md.", 2);
                    // A link or short name can lead to a trace under any name, so what is already there decides.
                    if (File.Exists(output) && !Report.IsUneditedReport(output))
                        return Fail("--out only replaces an unedited report from this tool, and this file is something else or was edited: " + output, 2);
                }
                List<Run> Load(IEnumerable<string> paths) => TraceFile.Expand(paths).Select(p => Run.Load(TraceFile.Load(p), warmUp)).ToList();
                string report;
                if (compare) report = Report.Compare(Load(baseline), Load(candidate));
                else
                {
                    var runs = Load(single);
                    if (runs.Count != 1) return Fail("That folder holds " + runs.Count + " traces. Name one, or compare groups with --base and --new.", 2);
                    report = Report.Single(runs[0]);
                }
                if (output == null) Console.Write(report); else { File.WriteAllText(output, Report.ToFile(report)); Console.WriteLine("Report: " + Path.GetFullPath(output)); }
                return 0;
            }
            catch (TraceException e) { return Fail(e.Message, 1); }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { return Fail(e.Message, 1); }
        }
        private static int Fail(string message, int code) { Console.Error.WriteLine(message); return code; }
    }
}
