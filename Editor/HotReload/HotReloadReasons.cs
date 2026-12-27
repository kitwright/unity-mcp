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
            ["AddThreadStatic"] = "every thread shares the added field until Unity compiles",
            ["AddLambdaCapture"] = "a delegate made before the edit keeps its old closure, which has no slot for the new variable",
            ["CallingAssemblyLookup"] = "the method asks for its calling assembly or looks a type up by name with options, and in a patch the calling assembly is the patch assembly, not yours",
            ["AddUnityMessage"] = "Unity looks up message methods when it loads the script, so existing objects never call a new one (Update, LateUpdate and OnValidate are the exception, in a class that is not generic and has no base class with the same method)",
            ["AddMethodCalledByName"] = "Invoke, SendMessage and StartCoroutine find a method by its name only if the script had it when Unity loaded it",
            ["AddMethodWithAttributes"] = "attributes are read from metadata, which a patch does not carry",
            ["RemoveMethodWithAttributes"] = "whoever found the method by its attribute (a menu item, a callback) still calls the loaded one",
            ["EditLambda"] = "a lambda was added or removed next to an edited one, or two changed places, so a delegate made before the edit may run the wrong one of them",
            ["EditLambdaCapture"] = "a delegate made before the edit keeps its old code, because the lambda now uses other variables",
            ["EditConstant"] = "the compiler copied the old value into another assembly",
            ["EditGenericStaticConstructor"] = "every closed generic type has its own statics, and the patch cannot run the constructor for them",
            ["EditGenericFieldInitializer"] = "the constructor of a generic type assigns fields, and the patch cannot reach every closed type",
            ["EditAsyncMethod"] = "an async method that is running keeps its old state machine",
            ["EditCoroutine"] = "a coroutine that is running keeps its old code until it starts again",
            ["EditBurstCompiled"] = "Burst compiled the original to native code, so jobs run without Burst, on the patched code, until Unity compiles",
            ["AddOverride"] = "the loaded type keeps its virtual table, so calls still reach the method it overrides",
            ["RemoveOverride"] = "the loaded type keeps its virtual table, so the removed override still runs",
            ["RemoveUnityMessage"] = "Unity registered the message method when it loaded the script and keeps calling it",
            ["RemoveStaticInitializer"] = "the static field keeps the value its initializer already gave it",
            ["EditReadonlyStatic"] = "the compiled code of a method the patch cannot reach holds the old value of the static readonly field",
            ["EditSerializedFields"] = "Unity reads the serialized fields of a class when it loads it, so the Inspector, saved data and JsonUtility do not know the change",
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
