// Copyright (C) KitWright. Licensed under MIT.

#nullable disable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace KitWright.PatchServer.Tests
{
    internal static class PatchServerTests
    {
        private static int Main()
        {
            var failed = 0;
            foreach (var test in new Action[]
                     {
                         PruneKeepsWhatIsStillNeeded, PruneDropsAPatchTakenBack, QuietWaitLastsAsLongAsEventsKeepComing,
                         QuietWaitGivesUpOnEndlessEvents, ReferencedByOthersIsSafeAcrossThreads,
                     })
            {
                try { test(); Console.WriteLine("ok   " + test.Method.Name); }
                catch (Exception e) { failed++; Console.WriteLine($"FAIL {test.Method.Name}: {e.Message}"); }
            }
            return failed == 0 ? 0 : 1;
        }

        private static void PruneKeepsWhatIsStillNeeded() => InTempDir(dir =>
        {
            Outcome(dir, 1, "A", patch: true);
            Outcome(dir, 2, "B", patch: true);
            Outcome(dir, 3, "B", patch: true, requires: 2);
            Outcome(dir, 4, "C", patch: true);
            Outcome(dir, 5, "C", patch: true, requires: 3);
            // A failure does not replace what A is patched to.
            Outcome(dir, 6, "A", "compile_error");
            for (var n = 7; n <= 10; n++) Outcome(dir, n, "D", patch: true);

            PatchServer.PruneOutcomes(dir, 3);

            // 1: A's patch. 5: C's patch, which requires 3, which requires 2. 8-10: the last three.
            Same(new[] { 1, 2, 3, 5, 8, 9, 10 }, Numbers(dir, "outcome-*.json"));
            Same(new[] { 1, 2, 3, 5, 8, 9, 10 }, Numbers(dir, "patch-*.dll"));
            Same(new[] { 1, 2, 3, 5, 8, 9, 10 }, Numbers(dir, "patch-*.pdb"));

            PatchServer.PruneOutcomes(dir, 3);
            Same(new[] { 1, 2, 3, 5, 8, 9, 10 }, Numbers(dir, "patch-*.dll"));
        });

        private static void PruneDropsAPatchTakenBack() => InTempDir(dir =>
        {
            Outcome(dir, 1, "A", patch: true);
            Outcome(dir, 2, "A", "compile_error", mode: "corrected");
            Outcome(dir, 3, "B");
            Outcome(dir, 4, "B");

            PatchServer.PruneOutcomes(dir, 1);

            Same(new[] { 2, 4 }, Numbers(dir, "outcome-*.json"));
            Same(Array.Empty<int>(), Numbers(dir, "patch-*"));
        });

        private static void QuietWaitLastsAsLongAsEventsKeepComing()
        {
            using var wake = new AutoResetEvent(false);
            var sw = Stopwatch.StartNew();
            var writer = new Thread(() => { for (var i = 0; i < 5; i++) { wake.Set(); Thread.Sleep(50); } });
            writer.Start();
            PatchServer.WaitForQuiet(wake, 500, 10000);
            writer.Join();
            // Five events 50 ms apart and then 500 ms of quiet.
            True(sw.ElapsedMilliseconds >= 650, $"returned after {sw.ElapsedMilliseconds} ms");
        }

        private static void QuietWaitGivesUpOnEndlessEvents()
        {
            using var wake = new AutoResetEvent(false);
            using var stop = new ManualResetEventSlim();
            var writer = new Thread(() => { while (!stop.Wait(10)) wake.Set(); });
            writer.Start();
            var sw = Stopwatch.StartNew();
            PatchServer.WaitForQuiet(wake, 1000, 300);
            stop.Set();
            writer.Join();
            True(sw.ElapsedMilliseconds < 5000, $"returned after {sw.ElapsedMilliseconds} ms");
        }

        private static void ReferencedByOthersIsSafeAcrossThreads() => InTempDir(dir =>
        {
            var server = new PatchServer(dir);
            Parallel.For(0, 200000, new ParallelOptions { MaxDegreeOfParallelism = 6 }, i => server.ReferencedByOthers("Assembly" + i));
        });

        private static void Outcome(string dir, int n, string assembly, string verdict = "applied", bool patch = false, int requires = 0, string mode = "slim")
        {
            string Dll(int of) => Path.Combine(dir, $"patch-X-{of}.dll");
            var outcome = new Dictionary<string, object> { ["assembly"] = assembly, ["verdict"] = verdict, ["mode"] = mode };
            if (patch)
            {
                outcome["patch"] = Dll(n);
                outcome["requires"] = requires == 0 ? Array.Empty<string>() : new[] { $"X.kw{requires}\t{Dll(requires)}" };
                File.WriteAllText(Dll(n), "");
                File.WriteAllText(Path.ChangeExtension(Dll(n), ".pdb"), "");
            }
            File.WriteAllText(Path.Combine(dir, $"outcome-{n:D6}.json"), JsonSerializer.Serialize(outcome));
        }

        private static int[] Numbers(string dir, string pattern) => Directory.GetFiles(dir, pattern)
            .Select(f => int.Parse(Path.GetFileNameWithoutExtension(f).Split('-').Last())).OrderBy(n => n).ToArray();

        private static void Same(int[] expected, int[] actual) =>
            True(expected.SequenceEqual(actual), $"expected [{string.Join(",", expected)}], got [{string.Join(",", actual)}]");

        private static void True(bool condition, string message)
        {
            if (!condition) throw new Exception(message);
        }

        private static void InTempDir(Action<string> test)
        {
            var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "kw-patch-tests-" + Guid.NewGuid().ToString("N"))).FullName;
            try { test(dir); }
            finally { Directory.Delete(dir, true); }
        }
    }
}
