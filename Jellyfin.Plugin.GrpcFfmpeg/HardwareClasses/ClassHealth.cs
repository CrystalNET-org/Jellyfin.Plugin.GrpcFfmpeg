using System.Runtime.InteropServices;
using System.Text;
using Jellyfin.Plugin.GrpcFfmpeg.Configuration;

namespace Jellyfin.Plugin.GrpcFfmpeg.HardwareClasses
{
    /// <summary>
    /// Whether a class's workers were recently found unreachable, from the marker file the
    /// client writes when a command finds no worker at an address (and removes when one
    /// runs there again). The client only writes it with the fallback enabled.
    /// </summary>
    internal static class ClassHealth
    {
        /// <summary>A marker older than this no longer counts: the workers may be back.</summary>
        public static readonly TimeSpan MarkerValidity = TimeSpan.FromMinutes(5);

        /// <summary>
        /// Gets the marker's file name for the address, named as the client names it.
        /// </summary>
        public static string MarkerName(string host, int port)
        {
            // The client stores IPv6 hosts without brackets
            var address = new StringBuilder();
            foreach (var c in $"{host.Trim().Trim('[', ']')}_{port}")
            {
                address.Append(char.IsAsciiLetterOrDigit(c) || c == '.' || c == '-' ? c : '_');
            }

            return "grpc-ffmpeg-unreachable-" + address;
        }

        /// <summary>
        /// Gets the directories the client keeps its markers in, as it runs with Jellyfin's
        /// environment: clients from 8.1.3-8.5 use a directory of the user's own
        /// ($XDG_RUNTIME_DIR/grpc-ffmpeg, or grpc-ffmpeg-&lt;uid&gt; in the temp directory;
        /// the temp directory itself on Windows), older ones the temp directory.
        /// </summary>
        public static IReadOnlyList<string> MarkerDirectories(string? runtimeDirectory, string tempDirectory, uint? userId)
        {
            var directories = new List<string>();
            if (userId is not null)
            {
                directories.Add(string.IsNullOrEmpty(runtimeDirectory)
                    ? Path.Combine(tempDirectory, FormattableString.Invariant($"grpc-ffmpeg-{userId}"))
                    : Path.Combine(runtimeDirectory, "grpc-ffmpeg"));
            }

            directories.Add(tempDirectory);
            return directories;
        }

        /// <summary>
        /// Gets the paths the client's marker for the address may be at.
        /// </summary>
        public static IEnumerable<string> MarkerPaths(string host, int port)
        {
            var name = MarkerName(host, port);
            uint? userId = OperatingSystem.IsWindows() ? null : geteuid();
            return MarkerDirectories(Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR"), Path.GetTempPath(), userId)
                .Select(directory => Path.Combine(directory, name));
        }

        public static bool IsUnreachable(HardwareClassSettings hardwareClass, DateTime utcNow)
        {
            try
            {
                uint? userId = OperatingSystem.IsWindows() ? null : geteuid();
                return MarkerPaths(hardwareClass.GrpcHost, hardwareClass.GrpcPort)
                    .Where(path => IsTrusted(path, userId))
                    .Select(path => new FileInfo(path))
                    .Any(marker => marker.Exists && utcNow - marker.LastWriteTimeUtc < MarkerValidity);
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// Gets whether the marker is the client's own: the temp directory is shared, and a
        /// marker anyone could leave or touch there would let them turn a class off. It
        /// must be a regular file of Jellyfin's user that others cannot write to (so only
        /// that user sets its time), not a second name of another file, in a directory that
        /// is the user's own or, like /tmp, lets only the owner replace a file.
        /// </summary>
        /// <param name="path">The marker.</param>
        /// <param name="userId">Jellyfin's user, null on Windows, where the temp directory is the user's own.</param>
        public static bool IsTrusted(string path, uint? userId)
        {
            if (userId is null)
            {
                return true;
            }

            const uint TypeMask = 0xF000, RegularFile = 0x8000, Directory = 0x4000, Sticky = 0x200, OthersWrite = 0x12;
            var directory = Path.GetDirectoryName(path);
            if (directory is null || Status(path) is not { } file || Status(directory) is not { } parent)
            {
                return false;
            }

            return (file.Mode & TypeMask) == RegularFile
                && file.UserId == userId
                && file.Links == 1
                && (file.Mode & OthersWrite) == 0
                && (parent.Mode & TypeMask) == Directory
                && ((parent.UserId == userId && (parent.Mode & OthersWrite) == 0) || (parent.Mode & Sticky) != 0);
        }

        /// <summary>
        /// Gets the owner, mode and link count of the file itself (not of a link's target),
        /// or null if it cannot be read.
        /// </summary>
        private static (uint UserId, uint Mode, uint Links)? Status(string path)
        {
            const int CurrentDirectory = -100, NoFollow = 0x100;
            const uint BasicStats = 0x7ff;
            // struct statx, the same on every architecture: nlink at 16, uid at 20, mode at 28
            var buffer = Marshal.AllocHGlobal(256);
            try
            {
                if (statx(CurrentDirectory, path, NoFollow, BasicStats, buffer) != 0)
                {
                    return null;
                }

                return ((uint)Marshal.ReadInt32(buffer, 20), (ushort)Marshal.ReadInt16(buffer, 28), (uint)Marshal.ReadInt32(buffer, 16));
            }
            catch (EntryPointNotFoundException)
            {
                // A C library without statx: nothing is trusted, and no class is skipped
                return null;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        [DllImport("libc")]
        private static extern uint geteuid();

        [DllImport("libc")]
        private static extern int statx(int directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, IntPtr buffer);
    }
}
