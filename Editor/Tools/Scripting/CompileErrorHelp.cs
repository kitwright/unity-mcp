// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using KitWright.Editor.Tools.Builtins;
using UnityEditor;
using UnityEditor.Compilation;

namespace KitWright.Editor.Tools.Scripting
{
    /// <summary>
    /// What the loaded assemblies know about a snippet's compile errors: the namespace an unknown name needs, and the
    /// names a type does have. Without it each of those costs the caller another round trip.
    /// </summary>
    internal static class CompileErrorHelp
    {
        private const int MaxHints = 3;
        private const int MaxMembers = 15;
        private const int MaxNestedTypes = 5;

        private const string CommandShape =
            "IKitWrightCommand requires `void Execute(ExecutionContext ctx)`; return data through ctx.ReturnValue.";

        /// <summary>What a bare body imports. Of several types with one name, the one found there is the one a snippet means.</summary>
        internal static readonly string[] CommonNamespaces =
        {
            "System", "System.Collections", "System.Collections.Generic", "System.IO", "System.Linq", "System.Text",
            "UnityEngine", "UnityEngine.SceneManagement", "UnityEditor", "UnityEditor.SceneManagement"
        };

        /// <summary>The errors that an import would fix, each with the namespace to import; only where that is certain.</summary>
        internal static List<(ScriptCompilationError Error, string Namespace)> MissingNamespaces(
            string source, IEnumerable<ScriptCompilationError> errors) =>
            Try(() => errors.Select(error => (error, MissingNamespace(source, error))).Where(found => found.Item2 != null).ToList())
            ?? new List<(ScriptCompilationError, string)>();

        /// <summary>What the caller most likely meant, or null when there is nothing to say.</summary>
        internal static string Hint(string source, IEnumerable<ScriptCompilationError> errors)
        {
            var hints = Try(() => errors.Select(error => HintFor(source, error)).Where(hint => hint != null).Distinct().Take(MaxHints).ToList());
            return hints == null || hints.Count == 0 ? null : string.Join("\n", hints);
        }

        private const int MaxQuotedLines = 10;
        private const int MaxQuotedLength = 160;

        private static readonly Regex ScriptError = new Regex(
            @"^(?:- \[Error\] )?(?<file>.+?)\((?<line>\d+),(?<column>\d+)\): error (?<code>CS\d+): (?<text>.*)", RegexOptions.Singleline);

        /// <summary>
        /// Compile errors of the project's own scripts, the first ten with their source line, so that the fix does not start with
        /// reading the file, and last what the missing names need: an import, or a reference between assemblies.
        /// </summary>
        /// <param name="compiledUtc">A file saved after this has other lines than the compiler read, and is left alone.</param>
        internal static string WithSource(IEnumerable<string> errors, DateTime compiledUtc)
        {
            var text = new List<string>();
            var hints = new List<string>();
            var sources = new Dictionary<string, string>();
            var assemblies = new Lazy<UnityEditor.Compilation.Assembly[]>(() => CompilationPipeline.GetAssemblies(AssembliesType.Editor));
            var looked = 0;
            foreach (var error in errors)
            {
                text.Add(error);
                var match = ScriptError.Match(error);
                if (!match.Success || ++looked > MaxQuotedLines)
                    continue;

                var file = match.Groups["file"].Value;
                if (!sources.TryGetValue(file, out var source))
                    sources[file] = source = Try(() => SourceAsCompiled(file, compiledUtc));
                if (source == null)
                    continue;

                var found = new ScriptCompilationError
                {
                    line = int.Parse(match.Groups["line"].Value), column = int.Parse(match.Groups["column"].Value),
                    code = match.Groups["code"].Value, text = match.Groups["text"].Value
                };
                var line = LineAt(source, found.line);
                if (line.Length > 0)
                    text.Add("    " + (line.Length <= MaxQuotedLength ? line : line.Substring(0, MaxQuotedLength) + "..."));

                var hint = hints.Count < MaxHints ? Try(() => ProjectHint(file, source, found, assemblies)) : null;
                if (hint != null && !hints.Contains(hint))
                    hints.Add(hint);
            }

            return string.Join("\n", text.Concat(hints.Select(hint => "Hint: " + hint)));
        }

        private static string SourceAsCompiled(string file, DateTime compiledUtc)
        {
            var path = Path.GetFullPath(file);
            return File.Exists(path) && File.GetLastWriteTimeUtc(path) <= compiledUtc ? File.ReadAllText(path) : null;
        }

        private static string LineAt(string source, int line)
        {
            var lines = source.Split('\n');
            return line < 1 || line > lines.Length ? string.Empty : lines[line - 1].Trim();
        }

        internal static string ProjectHint(
            string file, string source, ScriptCompilationError error, Lazy<UnityEditor.Compilation.Assembly[]> assemblies)
        {
            var quoted = Regex.Matches(error.text ?? string.Empty, "'([^']+)'");
            switch (error.code)
            {
                case "CS0117":
                case "CS1061":
                    // The loaded copy is the one of the last compile that worked. If it has the member, the type was changed since.
                    var type = quoted.Count < 2 ? null : TypeWritten(source, quoted[0].Groups[1].Value);
                    return type == null || type.GetMember(quoted[1].Groups[1].Value).Length > 0
                        ? null
                        : MembersHint(source, quoted[0].Groups[1].Value, quoted[1].Groups[1].Value, inSnippet: false);

                case "CS0246":
                case "CS0234":
                case "CS0103":
                    // Of `using A.B.C;` the compiler names the first part it does not know, which can be A.
                    var import = Regex.Match(LineAt(source, error.line), @"^using\s+([\w.]+)\s*;");
                    if (import.Success)
                        return NamespaceHint(import.Groups[1].Value, file, source, assemblies);

                    return (error.code == "CS0234" && quoted.Count > 1
                               ? NamespaceHint(quoted[1].Groups[1].Value + "." + quoted[0].Groups[1].Value, file, source, assemblies)
                               : null)
                           ?? TypeHint(NameAt(source, error), file, source, assemblies);

                default:
                    return null;
            }
        }

        private static string NamespaceHint(string ns, string file, string source, Lazy<UnityEditor.Compilation.Assembly[]> assemblies)
        {
            var owners = ReflectionFunctions.AssembliesWithNamespace(ns);
            return owners.Count == 0 ? null : Reach(ns, null, owners, file, source, assemblies);
        }

        private static string TypeHint(string name, string file, string source, Lazy<UnityEditor.Compilation.Assembly[]> assemblies)
        {
            if (name == null)
                return null;

            // Where its file is now comes first: the loaded assemblies are those of the last compile that worked.
            var (ns, owner) = DeclaredIn(name.Split('`')[0], assemblies.Value);
            var owners = new List<string> { owner };
            if (owner == null)
            {
                var type = TypeCalled(name, out var candidates);
                if (type == null)
                    return candidates.Count == 0
                        ? null
                        : $"{Written(name)} is {string.Join(" or ", candidates.Select(t => Written(t.FullName)))}; write the one you mean in full.";

                ns = type.Namespace;
                owners = ReflectionFunctions.TypesNamed(name).Where(t => t.FullName == type.FullName).Select(t => t.Assembly.GetName().Name).ToList();
            }

            return Reach(string.IsNullOrEmpty(ns) ? Written(name) : ns + "." + Written(name), ns, owners, file, source, assemblies);
        }

        private static (string Namespace, string Assembly) DeclaredIn(string name, UnityEditor.Compilation.Assembly[] assemblies)
        {
            foreach (var assembly in assemblies)
            {
                foreach (var path in assembly.sourceFiles.Where(path => Path.GetFileNameWithoutExtension(path) == name))
                {
                    var text = File.ReadAllText(Path.GetFullPath(path));
                    if (Regex.IsMatch(text, @"\b(class|struct|interface|enum|record)\s+" + name + @"\b"))
                        return (Regex.Match(text, @"^\s*namespace\s+([\w.]+)", RegexOptions.Multiline).Groups[1].Value, assembly.name);
                }
            }

            return default;
        }

        private static string Reach(
            string what, string ns, List<string> owners, string file, string source, Lazy<UnityEditor.Compilation.Assembly[]> assemblies)
        {
            var script = FileUtil.GetLogicalPath(file.Replace('\\', '/'));
            var from = Path.GetFileNameWithoutExtension(CompilationPipeline.GetAssemblyNameFromScriptPath(script));
            var own = assemblies.Value.FirstOrDefault(assembly => assembly.name == from);
            // The base library is loaded as mscorlib and System.*, whatever the compiler reads it as.
            if (own == null || owners.Any(owner => owner == from || Regex.IsMatch(owner, @"^(mscorlib|netstandard|System(\..+)?)$") ||
                                                   own.allReferences.Any(path => Path.GetFileNameWithoutExtension(path) == owner)))
                return string.IsNullOrEmpty(ns) || Imports(source, ns) ? null : $"{what} needs `using {ns};`.";

            return $"{what} is in {string.Join(" and in ", owners.Take(MaxHints))}, " + HowToReference(
                owners[0], CompilationPipeline.GetAssemblyDefinitionFilePathFromAssemblyName(owners[0]),
                from, CompilationPipeline.GetAssemblyDefinitionFilePathFromScriptPath(script));
        }

        internal static string HowToReference(string owner, string ownerAsmdef, string from, string fromAsmdef)
        {
            if (owner.StartsWith("Assembly-CSharp", StringComparison.Ordinal))
                return string.IsNullOrEmpty(fromAsmdef)
                    ? $"which Unity compiles after {from}, so {from} cannot use it."
                    : $"which no assembly definition can reference: move it under one, or this script out of {fromAsmdef}.";
            if (string.IsNullOrEmpty(ownerAsmdef))
                return $"a dll that {from} does not reference.";
            return string.IsNullOrEmpty(fromAsmdef)
                ? $"which {from} does not reference: see Auto Referenced and the platforms in {ownerAsmdef}."
                : $"which {from} does not reference: add \"{owner}\" to the references in {fromAsmdef}.";
        }

        // Reflection throws on an assembly whose own references are missing. The compile error is the answer, this only adds to it.
        private static T Try<T>(Func<T> help) where T : class
        {
            try { return help(); }
            catch (Exception) { return null; }
        }

        private static string MissingNamespace(string source, ScriptCompilationError error)
        {
            var name = NameAt(source, error);
            if (name == null)
                return null;

            string found;
            switch (error.code)
            {
                case "CS0246":
                case "CS0103":
                case "CS0305": // IEnumerator, with only the generic one imported
                    found = TypeCalled(name, out _)?.Namespace;
                    break;
                case "CS0308": // IEnumerable<T>, with only the other one imported, or Resolve<T>() that is an extension method
                    found = TypeCalled(name, out _)?.Namespace ?? NamespaceExtending(source, error, name);
                    break;
                case "CS1061":
                    found = NamespaceExtending(source, error, name);
                    break;
                default:
                    return null;
            }

            return string.IsNullOrEmpty(found) || Imports(source, found) ? null : found;
        }

        private static string HintFor(string source, ScriptCompilationError error)
        {
            var quoted = Regex.Matches(error.text ?? string.Empty, "'([^']+)'");
            switch (error.code)
            {
                case "CS0535":
                case "CS0738":
                    return error.text != null && error.text.Contains("IKitWrightCommand") ? CommandShape : null;

                case "CS8805":
                    return "A snippet is either a bare method body or classes, not both. Turn the helper class into a local function, " +
                           "or move the statements into a `public static object Run()` of a class.";

                case "CS0246":
                case "CS0103":
                    return UnknownNameHint(NameAt(source, error), error.code == "CS0246");

                case "CS0234":
                    return quoted.Count == 0 ? null : UnknownNameHint(quoted[0].Groups[1].Value, true);

                case "CS1061":
                case "CS0117":
                    return quoted.Count < 2 ? null : MembersHint(source, quoted[0].Groups[1].Value, quoted[1].Groups[1].Value);

                case "CS0518" when error.text.Contains("IsExternalInit"):
                    return "Unity has no IsExternalInit, which records and init accessors need: use a class, or declare " +
                           "`namespace System.Runtime.CompilerServices { class IsExternalInit {} }` in the script.";

                case "CS8803":
                case "CS8112": // a record in a bare body reads as a local function
                    return "A bare body cannot declare a type. Send a full script: the types, then " +
                           "`public static class S { public static object Run() { ...your code... } }`.";

                default:
                    return null;
            }
        }

        private static string UnknownNameHint(string name, bool isType)
        {
            if (name == null)
                return null;
            if (name == "ctx")
                return "A bare body has no ctx: return the data, or write a class that implements IKitWrightCommand.";
            if (Regex.IsMatch(name, @"^I?(KitWright|Execution)\w*Context$"))
                return CommandShape;

            var type = TypeCalled(name, out var candidates);
            if (type != null)
                return $"{Written(name)} is {Written(type.FullName)}.";
            if (candidates.Count > 0)
                return $"{Written(name)} is {string.Join(" or ", candidates.Select(t => Written(t.FullName)))}; write the one you mean in full.";

            var nested = ReflectionFunctions.TypesNamed(name).Where(t => t.IsNested).Select(t => Written(t.FullName)).Distinct().ToList();
            if (nested.Count > 0)
                return nested.Count > MaxNestedTypes ? null : $"{Written(name)} is {string.Join(" or ", nested)}.";

            // A lower-case name that does not exist is a variable; types spelled like it say nothing.
            if (!isType && !char.IsUpper(name[0]))
                return null;
            ReflectionFunctions.Resolve(name, out var similar, out _);
            return similar.Length == 0
                ? null
                : $"No loaded type is called {Written(name)}; close to it: {string.Join(", ", similar.Select(Written))}.";
        }

        // By its exact name, unlike reflect_api, which also takes another casing and picks Unity's type of several.
        private static Type TypeCalled(string name, out List<Type> candidates)
        {
            var all = ReflectionFunctions.TypesNamed(name).Where(t => !t.IsNested && t.Namespace != null)
                .GroupBy(t => t.FullName).Select(same => same.First()).ToList();
            // Without the copies packages embed, such as Unity.Plastic.Newtonsoft.Json.Linq.JObject.
            candidates = all.Where(t => !all.Any(original => t.FullName.EndsWith("." + original.FullName, StringComparison.Ordinal))).ToList();
            if (candidates.Count < 2)
                return candidates.FirstOrDefault();
            if (name == nameof(UnityEngine.Object))
                return typeof(UnityEngine.Object);
            // Unity's version control has a Task too, which no snippet with an await means. A project's own Task it may.
            if (name == nameof(System.Threading.Tasks.Task) && candidates.Where(t => t.IsPublic).All(t =>
                    t == typeof(System.Threading.Tasks.Task) || t.Namespace.StartsWith("UnityEditor", StringComparison.Ordinal)))
                return typeof(System.Threading.Tasks.Task);

            var common = candidates.Where(t => CommonNamespaces.Contains(t.Namespace)).ToList();
            return common.Count == 1 ? common[0] : null;
        }

        private static string NamespaceExtending(string source, ScriptCompilationError error, string method)
        {
            var receiver = TypeWritten(source, Regex.Match(error.text ?? string.Empty, @"'([^'(]+?)(?:\.\w+\([^']*)?'").Groups[1].Value);
            var namespaces = ReflectionFunctions.NamespacesExtending(receiver, method.Split('`')[0]).Where(ns => !Imports(source, ns)).ToList();
            return namespaces.Contains("System.Linq") ? "System.Linq" : namespaces.Count == 1 ? namespaces[0] : null;
        }

        private static string MembersHint(string source, string typeName, string member, bool inSnippet = true)
        {
            var type = TypeWritten(source, typeName);
            var hidden = type == null ? null : NonPublicHint(type, typeName, member, inSnippet);
            if (hidden != null)
                return hidden;

            var members = type == null ? new List<string>() : ReflectionFunctions.MembersNear(type, member);
            if (members.Count == 0)
                return null;

            return $"{typeName} has no {member}. It has: {string.Join(", ", members.Take(MaxMembers))}" +
                   (members.Count > MaxMembers ? $" (+{members.Count - MaxMembers} more, see reflect_api)." : ".");
        }

        // The compiler reads public members only, so a private one is reported as missing.
        private static string NonPublicHint(Type type, string typeName, string member, bool inSnippet)
        {
            const BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static |
                                        BindingFlags.DeclaredOnly;
            // `health` for a public Health over a private field: the public one is what was meant.
            const BindingFlags miscased = BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.IgnoreCase;
            if (type.ContainsGenericParameters || type.GetMember(member, miscased).Length > 0)
                return null;

            for (var owner = type; owner != null; owner = owner.BaseType)
            {
                var found = owner.GetMember(member, MemberTypes.Field | MemberTypes.Property | MemberTypes.Method, hidden)
                    .FirstOrDefault();
                if (found == null)
                    continue;

                if (!inSnippet)
                    return $"{typeName}.{member} is not public in the last build that compiled.";

                if (found is MethodInfo)
                    return $"{typeName}.{member}() exists but is not public, and safety_checks blocks calling it by reflection. " +
                           "Use a public member.";

                var isStatic = found is FieldInfo field ? field.IsStatic : ((PropertyInfo)found).GetAccessors(true)[0].IsStatic;
                var written = owner.IsGenericType ? (owner == type ? typeName : null) : Written(owner.FullName);
                if (written == null || !owner.IsVisible)
                    return $"{typeName}.{member} exists but is not public.";

                return $"{typeName}.{member} exists but is not public. Read it with typeof({written})" +
                       $".Get{(found is FieldInfo ? "Field" : "Property")}(\"{member}\", System.Reflection.BindingFlags.NonPublic | " +
                       $"System.Reflection.BindingFlags.{(isStatic ? "Static).GetValue(null)" : "Instance).GetValue(obj)")}" +
                       "; safety_checks blocks SetValue.";
            }

            return null;
        }

        /// <summary>A type as a compiler message writes it: without its namespace, and with type arguments.</summary>
        private static Type TypeWritten(string source, string written)
        {
            var generic = Regex.Match(written, @"^([\w.]+)<(.+)>$");
            var arity = generic.Success ? GenericArity(written, generic.Groups[2].Index - 1) : 0;
            var type = ReflectionFunctions.Resolve(arity == 0 ? written : generic.Groups[1].Value + "`" + arity, out var others, out var ambiguous);
            if (ambiguous || (type != null && others.Length > 0))
            {
                var meant = ReflectionFunctions.TypesNamed(written).Where(t => t.Namespace != null && source.Contains(t.Namespace)).ToList();
                type = meant.Count == 1 ? meant[0] : null;
            }

            if (type == null || !type.IsGenericTypeDefinition)
                return type;

            try
            {
                // Its members have the same names whatever the arguments are, and an open definition cannot be read.
                return type.MakeGenericType(Enumerable.Repeat(typeof(object), type.GetGenericArguments().Length).ToArray());
            }
            catch (ArgumentException)
            {
                return null;
            }
        }

        internal static bool Imports(string source, string ns) =>
            Regex.IsMatch(source, @"^\s*using\s+" + Regex.Escape(ns) + @"\s*;", RegexOptions.Multiline);

        // From the source rather than the message, which shortens names. A generic name comes back as reflection writes it: List`1.
        internal static string NameAt(string source, ScriptCompilationError error)
        {
            var lineStart = 0;
            for (var line = 1; line < error.line; line++)
            {
                lineStart = source.IndexOf('\n', lineStart) + 1;
                if (lineStart == 0)
                    return null;
            }

            var at = lineStart + error.column - 1;
            if (error.line < 1 || at < 0 || at > source.Length)
                return null;

            var name = new Regex(@"\G\.?([A-Za-z_]\w*)").Match(source, at);
            if (!name.Success)
                return null;

            var arity = GenericArity(source, name.Index + name.Length);
            return arity == 0 ? name.Groups[1].Value : name.Groups[1].Value + "`" + arity;
        }

        private static int GenericArity(string source, int at)
        {
            if (at >= source.Length || source[at] != '<')
                return 0;

            var depth = 0;
            var arity = 1;
            for (; at < source.Length; at++)
            {
                var c = source[at];
                if (c == '<')
                    depth++;
                else if (c == '>' && --depth == 0)
                    return arity;
                else if (c == ',' && depth == 1)
                    arity++;
                else if (c == ';' || c == '{' || c == '"')
                    return 0;
            }

            return 0;
        }

        // Camera+GateFitMode and List`1 as C# writes them.
        private static string Written(string name) => Regex.Replace(name.Replace('+', '.'), @"`\d+", "<>");
    }
}
