// Copyright (C) KitWright. Licensed under MIT.

#nullable disable
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;

namespace KitWright.PatchServer
{
    internal static class Program
    {
        private static int Main(string[] args)
        {
            try { return Dispatch(args); }
            catch (Exception e)
            {
                Console.Error.WriteLine(e);
                if (args.Length >= 2 && args[0] == "serve") LogCrash(args[1], e);
                return 1;
            }
        }

        // The Editor sends people to server.log when the server dies, and a failure before the server opened its own log would leave it empty.
        private static void LogCrash(string projectRoot, Exception e)
        {
            var text = $"[{DateTime.Now:HH:mm:ss.fff}] fatal: {e}{Environment.NewLine}";
            string dir = null;
            try
            {
                dir = Path.Combine(Path.GetFullPath(projectRoot), "Library", "KitWright", "HotReload");
                Directory.CreateDirectory(dir);
                File.AppendAllText(Path.Combine(dir, "server.log"), text);
            }
            catch (Exception)
            {
                try { File.AppendAllText(Path.Combine(dir, "server-crash.log"), text); }
                catch (Exception) { }
            }
        }

        private static int Dispatch(string[] args)
        {
            PowerThrottling.OptOut();
            RoslynLoader.Install();
            if (args.Length >= 3 && args[0] == "compile") return SnippetServer.Run(args[1], int.Parse(args[2]));
            if (args.Length >= 2 && args[0] == "serve")
                return new PatchServer(args[1]).Run(args.Length > 2 ? int.Parse(args[2]) : 0);
            if (args.Length >= 2 && args[0] == "slim")
                return SlimCheck.Run(args.Skip(1).ToArray());
            Console.Error.WriteLine("usage: KitWright.PatchServer serve <projectRoot> [unityPid]\n       KitWright.PatchServer slim <projectRoot> [assembly=Assembly-CSharp] [edits=6] [random:N|editFile;editFile]");
            return 2;
        }
    }

    // Edits one file of a real project over and over and builds each patch twice, from the edited files alone and from
    // the whole assembly, to check that the two agree and to time them. Not used by the Editor.
    internal static class SlimCheck
    {
        public static int Run(string[] args)
        {
            var projectRoot = Path.GetFullPath(args[0]);
            var assembly = args.Length > 1 ? args[1] : "Assembly-CSharp";
            var edits = args.Length > 2 ? int.Parse(args[2]) : 6;
            var rspPath = Rsp.FindEditorRsp(projectRoot, assembly);
            if (rspPath == null) { Console.Error.WriteLine($"no Editor rsp for {assembly}"); return 1; }
            var rsp = Rsp.Read(projectRoot, rspPath);
            var pick = args.Length > 3 ? args[3] : null;
            var targets = new List<string>();
            if (pick != null && pick.StartsWith("random:"))
            {
                var random = new Random(7);
                targets.AddRange(rsp.Sources.OrderBy(_ => random.Next()).Take(int.Parse(pick.Substring(7))));
            }
            else if (pick != null) targets.AddRange(pick.Split(';'));
            else
            {
                targets.Add(rsp.Sources.FirstOrDefault(s => s.EndsWith("/GamePlayController.cs", StringComparison.OrdinalIgnoreCase))
                    ?? rsp.Sources.OrderByDescending(s => new FileInfo(rsp.Resolve(s)).Length).First());
            }

            var build = new AssemblyBuild(rsp);
            var sw = Stopwatch.StartNew();
            build.Load();
            build.RunGenerators();
            var baseline = EmitFull(build);
            Console.WriteLine($"baseline {sw.ElapsedMilliseconds} ms, {rsp.Sources.Count} files, {baseline.Pe.Length} bytes");
            sw.Restart();
            var module = new BaselineModule(baseline, build.CecilResolver(false));
            Console.WriteLine($"baseline module {sw.ElapsedMilliseconds} ms");
            for (var i = 0; i < 2; i++) { build.RunGenerators(); EmitFull(build); }

            int agree = 0, needsFull = 0, different = 0, failed = 0, total = 0;
            long slimMs = 0, wholeMs = 0;
            foreach (var editFile in targets)
            {
                var full = rsp.Resolve(editFile);
                var original = File.ReadAllText(full);
                for (var i = 0; i < edits; i++)
                {
                    var edited = Variant(original, i);
                    if (edited == null) break;
                    build.ReplaceSource(editFile, edited);
                    total++;

                    sw.Restart();
                    var slimImage = build.EmitSlim(new[] { full }, baseline.Pe, out var errors);
                    var slimEmit = sw.ElapsedMilliseconds;
                    if (slimImage == null) { failed++; Console.WriteLine($"  {Path.GetFileName(editFile)} #{i} slim compile failed: {errors.FirstOrDefault()}"); continue; }
                    var slimResult = PatchBuilder.BuildSlim(module, slimImage, assembly, 1, build.CecilResolver(false));
                    var slimTotal = sw.ElapsedMilliseconds;

                    sw.Restart();
                    build.RunGenerators();
                    var wholeImage = EmitFull(build);
                    var wholeEmit = sw.ElapsedMilliseconds;
                    var wholeResult = PatchBuilder.Build(baseline, wholeImage, assembly, 1, build.CecilResolver(false));
                    var wholeTotal = sw.ElapsedMilliseconds;

                    var same = !slimResult.NeedsFull && slimResult.Summary() == wholeResult.Summary();
                    if (same) { agree++; slimMs += slimTotal; wholeMs += wholeTotal; }
                    else if (slimResult.NeedsFull) needsFull++;
                    else different++;
                    Console.WriteLine($"  {Path.GetFileName(editFile)} #{i} slim {slimTotal} ms (emit {slimEmit}) | full {wholeTotal} ms (emit {wholeEmit}) | {(slimResult.NeedsFull ? "NEEDS FULL (" + slimResult.FullReason + ")" : same ? "same" : "DIFFERENT")} {slimResult.Verdict}/{wholeResult.Verdict}");
                    if (!same && !slimResult.NeedsFull)
                    {
                        Console.WriteLine("     slim: " + slimResult.Summary());
                        Console.WriteLine("     full: " + wholeResult.Summary());
                    }
                }
                build.ReplaceSource(editFile, original);
            }
            Console.WriteLine($"edits {total}: same {agree}, needs full {needsFull}, different {different}, slim compile failed {failed}; where same, slim {slimMs} ms vs full {wholeMs} ms; memory {Process.GetCurrentProcess().WorkingSet64 / (1024 * 1024)} MB");
            return different == 0 ? 0 : 3;
        }

        // 0: a statement in a method body, 1: a new method, 2: a new field. Null when the file offers no place for it.
        private static string Variant(string source, int i)
        {
            if (i % 3 == 0)
            {
                var edited = EditMethodBody(source, i);
                return edited == source + $"\n// kw edit {i}\n" ? null : edited;
            }
            var lines = source.Split('\n').ToList();
            for (var at = 0; at < lines.Count - 1; at++)
            {
                if (!System.Text.RegularExpressions.Regex.IsMatch(lines[at], @"^\s*(public |internal |private )?(sealed |static |abstract )*(partial )?class \w+")) continue;
                var brace = lines[at].Contains('{') ? at : lines[at + 1].Trim() == "{" ? at + 1 : -1;
                if (brace < 0) continue;
                lines.Insert(brace + 1, i % 3 == 1
                    ? $"        private void KwAdded{i}() {{ UnityEngine.Debug.Log(\"kw added {i}\"); }}"
                    : $"        private int kwAddedField{i} = {i};");
                return string.Join("\n", lines);
            }
            return null;
        }

        // A real body edit, not a comment: insert a statement after the first opening brace of a method-looking line.
        private static string EditMethodBody(string source, int n)
        {
            var lines = source.Split('\n').ToList();
            for (var i = 0; i < lines.Count - 1; i++)
            {
                var line = lines[i].Trim();
                if ((line.StartsWith("private void ") || line.StartsWith("public void ")) && line.EndsWith(")") && lines[i + 1].Trim() == "{")
                {
                    lines.Insert(i + 2, $"            UnityEngine.Debug.Log(\"kw edit {n}\");");
                    return string.Join("\n", lines);
                }
            }
            return source + $"\n// kw edit {n}\n";
        }

        private static Image EmitFull(AssemblyBuild build)
        {
            using var pe = new MemoryStream();
            using var pdb = new MemoryStream();
            var result = build.Emit(pe, pdb);
            if (!result.Success) throw new InvalidOperationException(result.Diagnostics.First(d => d.Severity == DiagnosticSeverity.Error).ToString());
            return new Image { Pe = pe.ToArray(), Pdb = pdb.ToArray() };
        }
    }
}
