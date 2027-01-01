// Copyright (C) KitWright. Licensed under MIT.

#nullable disable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;

namespace KitWright.PatchServer
{
    // Compiles execute_code snippets for one Editor in a process its domain reloads leave running, with the Roslyn and
    // the options of the csc it stands in for. It only compiles; checking, loading and running stay in the Editor.
    internal static class SnippetServer
    {
        private const byte CompileRequest = 1;

        // Both are only touched under the lock on References.
        private static readonly Dictionary<string, (long Time, long Size, MetadataReference Reference)> References =
            new Dictionary<string, (long, long, MetadataReference)>(StringComparer.Ordinal);
        private static CSharpCompilation bound;
        private static MetadataReference[] boundTo;

        [StructLayout(LayoutKind.Sequential)]
        private struct PowerThrottling
        {
            public uint Version, ControlMask, StateMask;
        }

        [DllImport("kernel32.dll")]
        private static extern bool SetProcessInformation(IntPtr process, int infoClass, ref PowerThrottling info, int size);

        // Windows runs a process without a window under EcoQoS, on the slow cores at a low clock: compiling took two to
        // three times as long. As the Editor does for itself (PowerThrottling.cs).
        private static void OptOutOfPowerThrottling()
        {
            if (!OperatingSystem.IsWindows())
                return;
            var state = new PowerThrottling { Version = 1, ControlMask = 1 };
            SetProcessInformation(Process.GetCurrentProcess().Handle, 4, ref state, Marshal.SizeOf<PowerThrottling>());
        }

        public static int Run(string pipeName, int editorPid)
        {
            // Every answer is signed with it, so the Editor never loads what another process put on this pipe name.
            var key = Convert.FromBase64String(Environment.GetEnvironmentVariable("KW_SNIPPET_KEY") ?? "");
            Process editor;
            try { editor = Process.GetProcessById(editorPid); }
            catch (ArgumentException) { return 1; }
            OptOutOfPowerThrottling();
            new Thread(() =>
            {
                editor.WaitForExit();
                Environment.Exit(0);
            }) { IsBackground = true }.Start();

            while (true)
            {
                // Keep the handle synchronous: an asynchronous one now and then left a request unread for seconds.
                var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte, PipeOptions.CurrentUserOnly);
                pipe.WaitForConnection();
                ThreadPool.QueueUserWorkItem(_ => Serve(pipe, key));
            }
        }

        private static void Serve(NamedPipeServerStream pipe, byte[] key)
        {
            using (pipe)
            {
                try
                {
                    var reader = new BinaryReader(pipe, Encoding.UTF8, true);
                    var nonce = reader.ReadBytes(16);
                    var request = reader.ReadByte();
                    var body = new MemoryStream();
                    var writer = new BinaryWriter(body, Encoding.UTF8);
                    if (request == CompileRequest)
                    {
                        var code = reader.ReadString();
                        var defines = ReadStrings(reader);
                        var paths = ReadStrings(reader);
                        try
                        {
                            lock (References) Compile(writer, code, defines, paths);
                        }
                        catch (Exception e)
                        {
                            // A reference half written, or one that went: this snippet goes to the Editor's own compilers.
                            body.SetLength(0);
                            writer.Write(false);
                            writer.Write(e.GetType().Name + ": " + e.Message);
                        }
                    }
                    else
                    {
                        writer.Write(true);
                    }

                    writer.Flush();
                    var payload = body.ToArray();
                    using var hmac = new HMACSHA256(key);
                    var output = new MemoryStream();
                    var frame = new BinaryWriter(output);
                    frame.Write(payload.Length);
                    frame.Write(payload);
                    frame.Write(hmac.ComputeHash(nonce.Concat(payload).ToArray()));
                    var bytes = output.ToArray();
                    pipe.Write(bytes, 0, bytes.Length);
                    pipe.Flush();
                    if (OperatingSystem.IsWindows()) pipe.WaitForPipeDrain();
                }
                catch (IOException)
                {
                    // The Editor gave up on the call or reloaded in the middle of it.
                }
            }
        }

        private static string[] ReadStrings(BinaryReader reader)
        {
            var values = new string[reader.ReadInt32()];
            for (var i = 0; i < values.Length; i++) values[i] = reader.ReadString();
            return values;
        }

        private static void Compile(BinaryWriter writer, string code, string[] defines, string[] paths)
        {
            var references = Resolve(paths);
            if (bound == null || !boundTo.SequenceEqual(references))
            {
                bound = null;
                boundTo = references;
            }

            var tree = CSharpSyntaxTree.ParseText(code, new CSharpParseOptions(LanguageVersion.Preview, preprocessorSymbols: defines),
                "snippet", Encoding.UTF8);
            var compilation = bound?.AddSyntaxTrees(tree) ?? CSharpCompilation.Create("Snippet", new[] { tree }, references,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, specificDiagnosticOptions: new[]
                {
                    new KeyValuePair<string, ReportDiagnostic>("CS1701", ReportDiagnostic.Suppress),
                    new KeyValuePair<string, ReportDiagnostic>("CS1702", ReportDiagnostic.Suppress)
                }));
            using var image = new MemoryStream();
            // As csc: with a syntax error it says nothing about the rest.
            var parsed = compilation.GetParseDiagnostics();
            var found = parsed;
            var success = false;
            if (!parsed.Any(d => d.Severity == DiagnosticSeverity.Error))
            {
                var result = compilation.Emit(image, options: new EmitOptions(debugInformationFormat: DebugInformationFormat.Embedded));
                (success, found) = (result.Success, result.Diagnostics);
            }

            // csc stops here too when a declaration is wrong. The Editor knows when its own compiler did not.
            var declarations = success ? parsed : parsed.AddRange(compilation.GetDeclarationDiagnostics());
            var stopped = !success && declarations.Any(d => d.Severity == DiagnosticSeverity.Error);
            bound = compilation.RemoveAllSyntaxTrees();

            writer.Write(true);
            writer.Write(success ? (int)image.Length : 0);
            if (success) writer.Write(image.GetBuffer(), 0, (int)image.Length);
            var diagnostics = found
                .Where(d => d.Severity == DiagnosticSeverity.Error || d.Severity == DiagnosticSeverity.Warning)
                .ToList();
            writer.Write(diagnostics.Count);
            foreach (var diagnostic in diagnostics)
            {
                var start = diagnostic.Location.IsInSource ? diagnostic.Location.GetLineSpan().StartLinePosition : default;
                writer.Write(diagnostic.Severity == DiagnosticSeverity.Error);
                writer.Write(diagnostic.Id);
                writer.Write(diagnostic.Location.IsInSource ? start.Line + 1 : 0);
                writer.Write(diagnostic.Location.IsInSource ? start.Character + 1 : 0);
                writer.Write(diagnostic.GetMessage(CultureInfo.InvariantCulture));
                writer.Write(stopped && !declarations.Contains(diagnostic));
            }
        }

        // Read again whenever time or size changed: a DLL rewritten without a domain reload is what Unity compiles
        // while reloads are locked or in Play Mode. The bytes are read at once, so no handle stops the next rewrite.
        private static MetadataReference[] Resolve(string[] paths)
        {
            var listed = new Dictionary<string, FileInfo>(StringComparer.Ordinal);
            foreach (var directory in paths.Select(Path.GetDirectoryName).Distinct(StringComparer.Ordinal))
                foreach (var file in new DirectoryInfo(directory).EnumerateFiles("*.dll"))
                    listed[file.FullName] = file;

            var references = new MetadataReference[paths.Length];
            for (var i = 0; i < paths.Length; i++)
            {
                var path = paths[i];
                var file = listed.TryGetValue(path, out var found) ? found : new FileInfo(path);
                var time = file.LastWriteTimeUtc.Ticks;
                if (!References.TryGetValue(path, out var kept) || kept.Time != time || kept.Size != file.Length)
                {
                    var metadata = AssemblyMetadata.CreateFromImage(File.ReadAllBytes(path));
                    References[path] = kept = (time, file.Length, metadata.GetReference(display: path));
                }

                references[i] = kept.Reference;
            }

            return references;
        }
    }
}
