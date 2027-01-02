// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace KitWright.Editor.Tools.Helpers
{
    // Adapted from CoplayDev/unity-mcp, MCPForUnity/Editor/Tools/ManageScript.cs (MIT).
    internal static class AtomicFile
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern uint GetFinalPathNameByHandleW(IntPtr file, StringBuilder path, uint length, uint flags);

        [DllImport("libc")]
        private static extern int chmod(string path, int mode);

        [DllImport("libc")]
        private static extern IntPtr realpath(string path, byte[] resolved);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetFileInformationByHandle(IntPtr file, out ByHandleFileInformation information);

        [StructLayout(LayoutKind.Sequential)]
        private struct ByHandleFileInformation
        {
            public uint FileAttributes;
            public uint CreationTimeLow;
            public uint CreationTimeHigh;
            public uint LastAccessTimeLow;
            public uint LastAccessTimeHigh;
            public uint LastWriteTimeLow;
            public uint LastWriteTimeHigh;
            public uint VolumeSerialNumber;
            public uint FileSizeHigh;
            public uint FileSizeLow;
            public uint NumberOfLinks;
            public uint FileIndexHigh;
            public uint FileIndexLow;
        }

        internal static void WriteAllText(string fullPath, string content)
        {
            var carriesBom = content != null && content.Length > 0 && content[0] == '\uFEFF';
            var encoding = new UTF8Encoding(HasUtf8Bom(fullPath) && !carriesBom);

            Write(fullPath, stream =>
            {
                using (var writer = new StreamWriter(stream, encoding, 1024, true))
                    writer.Write(content);
            });
        }

        internal static bool TryReadUtf8(string fullPath, out string content)
        {
            var bytes = File.ReadAllBytes(fullPath);
            var start = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
            try
            {
                content = new UTF8Encoding(false, true).GetString(bytes, start, bytes.Length - start);
                return true;
            }
            catch (DecoderFallbackException)
            {
                content = null;
                return false;
            }
        }

        internal static void WriteAllBytes(string fullPath, byte[] bytes)
        {
            Write(fullPath, stream => stream.Write(bytes, 0, bytes.Length));
        }

        private static void Write(string fullPath, Action<Stream> fill)
        {
            fullPath = ResolveLink(fullPath);

            if (File.Exists(fullPath) && (File.GetAttributes(fullPath) & FileAttributes.ReadOnly) != 0)
                throw new UnauthorizedAccessException(
                    $"'{fullPath}' is read-only, so nothing was written. Check it out or make it writable, then retry.");

            if (HasMultipleHardLinks(fullPath))
            {
                WriteInPlace(fullPath, fill);
                return;
            }

            var tempPath = fullPath + "." + Guid.NewGuid().ToString("N").Substring(0, 8) + ".tmp";

            FileStream temp;
            try
            {
                temp = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            }
            catch (Exception ex) when (ex is PathTooLongException || ex is DirectoryNotFoundException)
            {
                using (var direct = new FileStream(fullPath, FileMode.Create, FileAccess.Write, FileShare.None))
                    fill(direct);
                return;
            }

            try
            {
                using (temp)
                    fill(temp);

                CopyUnixMode(fullPath, tempPath);

                try
                {
                    if (File.Exists(fullPath))
                        File.Replace(tempPath, fullPath, null);
                    else
                        File.Move(tempPath, fullPath);
                }
                catch (IOException)
                {
                    File.Copy(tempPath, fullPath, true);
                }
            }
            finally
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
        }

        private static void WriteInPlace(string fullPath, Action<Stream> fill)
        {
            byte[] bytes;
            using (var buffer = new MemoryStream())
            {
                fill(buffer);
                bytes = buffer.ToArray();
            }

            using (var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Write, FileShare.Read))
            {
                stream.Write(bytes, 0, bytes.Length);
                stream.SetLength(bytes.Length);
                stream.Flush(true);
            }
        }

        internal static bool HasMultipleHardLinks(string path)
        {
            try
            {
                if (!File.Exists(path))
                    return false;

                return Path.DirectorySeparatorChar == '\\' ? LinkCountOnWindows(path) > 1 : LinkCountOnUnix(path) > 1;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static uint LinkCountOnWindows(string path)
        {
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                return GetFileInformationByHandle(stream.SafeFileHandle.DangerousGetHandle(), out var information)
                    ? information.NumberOfLinks
                    : 0;
        }

        private static int LinkCountOnUnix(string path)
        {
            var mac = RuntimeInformation.IsOSPlatform(OSPlatform.OSX);
            if (!mac && !RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
                return 1;

            if (path.IndexOfAny(new[] { '"', '\\' }) >= 0)
                return 1;

            return LinkCountFromStat(mac ? "/usr/bin/stat" : "stat", (mac ? "-f %l" : "-c %h") + " -- \"" + path + "\"");
        }

        internal static void RestrictToOwner(string path)
        {
            if (Path.DirectorySeparatorChar == '\\')
                return;

            try
            {
                chmod(path, Convert.ToInt32("600", 8));
            }
            catch (Exception)
            {
            }
        }

        private static void CopyUnixMode(string from, string to)
        {
            if (Path.DirectorySeparatorChar == '\\' || !File.Exists(from) || from.IndexOfAny(new[] { '"', '\\' }) >= 0)
                return;

            try
            {
                var mac = RuntimeInformation.IsOSPlatform(OSPlatform.OSX);
                var mode = RunStat(mac ? "/usr/bin/stat" : "stat", (mac ? "-f %Lp" : "-c %a") + " -- \"" + from + "\"");
                if (mode != null && Regex.IsMatch(mode, "^[0-7]{1,4}\\s*$"))
                    chmod(to, Convert.ToInt32(mode.Trim(), 8));
            }
            catch (Exception)
            {
            }
        }

        internal static int LinkCountFromStat(string executable, string arguments) =>
            ParseLinkCount(RunStat(executable, arguments));

        private static string RunStat(string executable, string arguments)
        {
            var start = new ProcessStartInfo(executable, arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true
            };

            using (var stat = Process.Start(start))
            {
                if (stat.WaitForExit(2000))
                    return stat.StandardOutput.ReadToEnd();

                stat.Kill();
                return null;
            }
        }

        internal static int ParseLinkCount(string stdout)
        {
            var match = Regex.Match(stdout ?? string.Empty, "^\\s*([0-9]+)");
            return match.Success && int.TryParse(match.Groups[1].Value, out var count) && count > 0 ? count : 1;
        }

        private static string ResolveLink(string path)
        {
            try
            {
                FileAttributes attributes;
                try
                {
                    attributes = File.GetAttributes(path);
                }
                catch (Exception ex) when (ex is FileNotFoundException || ex is DirectoryNotFoundException)
                {
                    return path;
                }

                if ((attributes & FileAttributes.ReparsePoint) == 0)
                    return path;

                return Path.DirectorySeparatorChar == '\\' ? FinalPathOnWindows(path) : RealPathOnUnix(path);
            }
            catch (Exception ex)
            {
                UnityEngine.Debug.LogWarning($"[KitWright] '{path}' is a link that could not be followed, so this write replaces the link with a regular file: {ex.Message}");
                return path;
            }
        }

        internal static string FinalPathOnWindows(string path)
        {
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                var buffer = new StringBuilder(1024);
                var handle = stream.SafeFileHandle.DangerousGetHandle();
                var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
                if (length >= buffer.Capacity)
                {
                    buffer = new StringBuilder((int)length + 1);
                    length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
                }

                if (length == 0 || length >= buffer.Capacity)
                    throw new IOException("GetFinalPathNameByHandle failed");

                var final = buffer.ToString();
                if (final.StartsWith(@"\\?\UNC\", StringComparison.Ordinal))
                    return @"\\" + final.Substring(8);

                return final.StartsWith(@"\\?\", StringComparison.Ordinal) ? final.Substring(4) : final;
            }
        }

        private static string RealPathOnUnix(string path)
        {
            var buffer = new byte[4096];
            return realpath(path, buffer) == IntPtr.Zero
                ? path
                : Encoding.UTF8.GetString(buffer, 0, Array.IndexOf(buffer, (byte)0));
        }

        private static bool HasUtf8Bom(string path)
        {
            try
            {
                if (!File.Exists(path))
                    return false;

                using (var stream = File.OpenRead(path))
                {
                    var head = new byte[3];
                    return stream.Read(head, 0, 3) == 3 && head[0] == 0xEF && head[1] == 0xBB && head[2] == 0xBF;
                }
            }
            catch (IOException)
            {
                return false;
            }
        }
    }
}
