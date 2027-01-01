// Copyright (C) KitWright. Licensed under MIT.

#nullable disable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Text;

namespace KitWright.PatchServer
{
    // Compiles execute_code snippets for one Editor in a process its domain reloads leave running, with the Roslyn and
    // the options of the csc it stands in for. It only compiles; checking, loading and running stay in the Editor.
    // The patch server listens as well, for the snippets that run while its patches are in.
    internal static class SnippetServer
    {
        private const byte CompileRequest = 1;

        // Both are only touched under the lock on References.
        private static readonly Dictionary<string, (long Time, long Size, MetadataReference Reference)> References =
            new Dictionary<string, (long, long, MetadataReference)>(StringComparer.Ordinal);
        private static CSharpCompilation bound;
        private static MetadataReference[] boundTo;

        public static int Run(string pipeName, int editorPid)
        {
            // Every answer is signed with it, so the Editor never loads what another process put on this pipe name.
            var key = Convert.FromBase64String(Environment.GetEnvironmentVariable("KW_SNIPPET_KEY") ?? "");
            Process editor;
            try { editor = Process.GetProcessById(editorPid); }
            catch (ArgumentException) { return 1; }
            new Thread(() =>
            {
                editor.WaitForExit();
                Environment.Exit(0);
            }) { IsBackground = true }.Start();
            Listen(pipeName, key, null);
            return 0;
        }

        // edited: the assemblies that run ahead of their dll, by name; null in the process that knows of no patches.
        public static void Listen(string pipeName, byte[] key, Func<IReadOnlyDictionary<string, EditedAssembly>> edited)
        {
            while (true)
            {
                // Keep the handle synchronous: an asynchronous one now and then left a request unread for seconds.
                var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte, PipeOptions.CurrentUserOnly);
                try { pipe.WaitForConnection(); }
                catch (IOException)
                {
                    // Whoever connected has left already.
                    pipe.Dispose();
                    continue;
                }
                ThreadPool.QueueUserWorkItem(_ => Serve(pipe, key, edited));
            }
        }

        private static void Serve(NamedPipeServerStream pipe, byte[] key, Func<IReadOnlyDictionary<string, EditedAssembly>> edited)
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
                            lock (References) Compile(writer, code, defines, paths, edited?.Invoke());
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
                catch (Exception)
                {
                    // The Editor gave up on the call or reloaded in the middle of it, or the request is not one.
                    // Unhandled on a pool thread, either would take the process down.
                }
            }
        }

        private static string[] ReadStrings(BinaryReader reader)
        {
            var values = new string[reader.ReadInt32()];
            for (var i = 0; i < values.Length; i++) values[i] = reader.ReadString();
            return values;
        }

        private static void Compile(BinaryWriter writer, string code, string[] defines, string[] paths, IReadOnlyDictionary<string, EditedAssembly> edited)
        {
            if (edited?.Count == 0) throw new InvalidOperationException("every assembly runs as its dll has it");
            var references = Resolve(paths);
            for (var i = 0; edited != null && i < paths.Length; i++)
                if (edited.TryGetValue(Path.GetFileNameWithoutExtension(paths[i]), out var assembly)) references[i] = assembly.Source;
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
            var dll = !success ? Array.Empty<byte>() : edited == null ? image.ToArray() : PatchBuilder.Reach(image.ToArray(), edited);

            writer.Write(true);
            writer.Write(dll.Length);
            writer.Write(dll);
            // The parser can say an error twice, csc prints it once.
            var said = new HashSet<(string, TextSpan, string)>();
            var diagnostics = found
                .Where(d => (d.Severity == DiagnosticSeverity.Error || d.Severity == DiagnosticSeverity.Warning)
                            && said.Add((d.Id, d.Location.SourceSpan, d.GetMessage(CultureInfo.InvariantCulture))))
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
                    References[path] = kept = (time, file.Length, AssemblyBuild.SharedReference(path));

                references[i] = kept.Reference;
            }

            return references;
        }
    }
}
