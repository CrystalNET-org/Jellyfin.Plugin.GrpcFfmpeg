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
                return MarkerPaths(hardwareClass.GrpcHost, hardwareClass.GrpcPort)
                    .Select(path => new FileInfo(path))
                    .Any(marker => marker.Exists && utcNow - marker.LastWriteTimeUtc < MarkerValidity);
            }
            catch (Exception)
            {
                return false;
            }
        }

        [DllImport("libc")]
        private static extern uint geteuid();
    }
}
