// Copyright (C) KitWright. Licensed under MIT.

using System.Collections.Generic;

namespace KitWright.HotReload.Editor
{
    /// <summary>
    /// Why the patch server gives `partial` for an edit, one entry per key of PatchBuilder's Partial list
    /// (Tests~/parity/check_reasons.py keeps the two in step).
    /// </summary>
    internal static class HotReloadReasons
    {
        private static readonly Dictionary<string, string> Why = new Dictionary<string, string>
        {
            ["AddScriptType"] = "Unity attaches a script when it loads it, so a new component class reaches objects only after a compile",
            ["AddFieldInitializer"] = "the initializer cannot be replayed for objects that already exist (it branches or uses a lambda or a local), so they keep the default",
            ["AddEnumMember"] = "the loaded enum has no such member; only the patched code knows it",
            ["AddLambdaCapture"] = "a delegate made before the edit keeps its old closure, which has no slot for the new variable",
            ["CallingAssemblyLookup"] = "the method asks for its calling assembly or looks a type up by name with options, and in a patch the calling assembly is the patch assembly, not yours",
            ["AddUnityMessage"] = "Unity looks up message methods when it loads the script, so existing objects never call a new one (Update, LateUpdate and OnValidate are the exception)",
            ["AddMethodWithAttributes"] = "attributes are read from metadata, which a patch does not carry",
            ["EditGenericStaticConstructor"] = "every closed generic type has its own statics, and the patch cannot run the constructor for them",
            ["EditGenericFieldInitializer"] = "the constructor of a generic type assigns fields, and the patch cannot reach every closed type",
            ["EditAsyncMethod"] = "an async method that is running keeps its old state machine",
            ["EditCoroutine"] = "a coroutine that is running keeps its old code until it starts again",
            ["EditBurstCompiled"] = "Burst compiled the original to native code, so jobs run without Burst, on the patched code, until Unity compiles",
            ["RemoveOverride"] = "the loaded type keeps its virtual table, so the removed override still runs",
            ["RemoveUnityMessage"] = "Unity registered the message method when it loaded the script and keeps calling it",
            ["RemoveStaticInitializer"] = "the static field keeps the value its initializer already gave it",
            ["EditAttributes"] = "attributes are read from metadata, which a patch does not carry",
        };

        /// <summary>"Key: subject" becomes "subject (why)"; a line with no entry in the table comes back as it was.</summary>
        public static string Explain(string line)
        {
            var at = line.IndexOf(':');
            if (at < 0 || !Why.TryGetValue(line.Substring(0, at), out var why)) return line;
            return $"{line.Substring(at + 1).Trim()} ({why})";
        }
    }
}
