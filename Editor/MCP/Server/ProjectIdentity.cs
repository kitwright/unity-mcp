// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace KitWright.Editor.MCP.Server
{
    internal static class ProjectIdentity
    {
        public const string IdentityVersion = "project-path-sha256-v1";

        public static string FromProjectPath(string projectPath)
        {
            var normalized = NormalizeProjectPath(projectPath);
            if (string.IsNullOrEmpty(normalized))
                return string.Empty;

            using (var sha256 = SHA256.Create())
            {
                var bytes = sha256.ComputeHash(Encoding.UTF8.GetBytes(normalized));
                return BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();
            }
        }

        public const int PinLength = 8;

        public static string PinFromProjectPath(string projectPath)
        {
            var identity = FromProjectPath(projectPath);
            return identity.Length >= PinLength ? identity.Substring(0, PinLength) : identity;
        }

        public static int PortOffsetFromProjectPath(string projectPath)
        {
            var pin = PinFromProjectPath(projectPath);
            if (pin.Length < HashSlice)
                return 0;

            return (int)(Convert.ToUInt32(pin.Substring(0, HashSlice), 16) % 100) * 10;
        }

        private const int HashSlice = 8;

        private static string NormalizeProjectPath(string projectPath)
        {
            if (string.IsNullOrWhiteSpace(projectPath))
                return string.Empty;

            var fullPath = Path.GetFullPath(projectPath)
                .Replace('\\', '/')
                .TrimEnd('/');

            return fullPath.ToLowerInvariant();
        }
    }
}
