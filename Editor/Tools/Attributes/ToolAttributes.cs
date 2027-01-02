// Copyright (C) KitWright. Licensed under MIT.
using System;
using System.Collections.Concurrent;
using System.Reflection;

namespace KitWright.Editor.Tools
{
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
    public class ToolProviderAttribute : Attribute
    {
        public string Category { get; }

        public ToolProviderAttribute(string category = null)
        {
            Category = category;
        }

        private static readonly ConcurrentDictionary<MethodInfo, string> Categories = new ConcurrentDictionary<MethodInfo, string>();

        internal static string CategoryOf(MethodInfo method) => Categories.GetOrAdd(method, m =>
            (m.GetCustomAttribute<ToolProviderAttribute>() ?? m.DeclaringType?.GetCustomAttribute<ToolProviderAttribute>())?.Category);
    }

    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
    public class RequiresPackageAttribute : Attribute
    {
        public string PackageId { get; }

        public RequiresPackageAttribute(string packageId)
        {
            PackageId = packageId;
        }
    }

    [AttributeUsage(AttributeTargets.Parameter)]
    public class ToolParamAttribute : Attribute
    {
        public string Description { get; }
        public bool Required { get; set; } = true;
        public string DefaultValue { get; set; }

        public ToolParamAttribute(string description)
        {
            Description = description;
        }
    }

    [AttributeUsage(AttributeTargets.Method)]
    public class ReadOnlyToolAttribute : Attribute { }

    [AttributeUsage(AttributeTargets.Method)]
    public class ReplaySafeToolAttribute : Attribute { }

    [AttributeUsage(AttributeTargets.Method)]
    internal sealed class OffEditorThreadAttribute : Attribute { }

    [AttributeUsage(AttributeTargets.Method)]
    internal sealed class SimulatesInputAttribute : Attribute { }

    [AttributeUsage(AttributeTargets.Method)]
    internal sealed class LongRunningToolAttribute : Attribute
    {
        public int Seconds { get; }

        public LongRunningToolAttribute(int seconds)
        {
            Seconds = seconds;
        }
    }
}
