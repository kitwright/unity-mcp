// Copyright (C) KitWright. Licensed under MIT.

#nullable disable
using System;
using System.IO;
using System.Reflection;
using System.Runtime.Loader;

namespace KitWright.PatchServer
{
    // Roslyn is not shipped with the server: it is the copy of the Unity install whose dotnet runs us,
    // so the compiler always matches the one Unity builds the project with.
    internal static class RoslynLoader
    {
        public static string Directory { get; private set; }

        public static void Install()
        {
            Directory = Environment.GetEnvironmentVariable("KW_ROSLYN_DIR");
            if (string.IsNullOrEmpty(Directory))
            {
                var dotnetDir = Path.GetDirectoryName(Environment.ProcessPath);
                Directory = Path.GetFullPath(Path.Combine(dotnetDir ?? ".", "..", "DotNetSdkRoslyn"));
            }

            AssemblyLoadContext.Default.Resolving += (context, name) =>
            {
                var path = Path.Combine(Directory, name.Name + ".dll");
                return File.Exists(path) ? context.LoadFromAssemblyPath(path) : null;
            };
        }

        public static string LoadedVersion =>
            typeof(Microsoft.CodeAnalysis.Compilation).Assembly.GetCustomAttribute<AssemblyFileVersionAttribute>()?.Version;
    }
}
