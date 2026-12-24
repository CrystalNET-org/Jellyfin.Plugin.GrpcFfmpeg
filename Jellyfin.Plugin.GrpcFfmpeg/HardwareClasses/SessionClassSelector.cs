using System.Collections.Concurrent;
using Jellyfin.Plugin.GrpcFfmpeg.Configuration;

namespace Jellyfin.Plugin.GrpcFfmpeg.HardwareClasses
{
    /// <summary>
    /// The video stream of the media being played, as far as class selection needs it.
    /// </summary>
    /// <param name="Codec">Codec as Jellyfin names it ("h264", "hevc", "av1", …).</param>
    /// <param name="BitDepth">Bit depth, if known.</param>
    internal sealed record SourceVideo(string Codec, int? BitDepth);

    /// <summary>
    /// Picks the hardware class of a playback session and keeps it for the whole session,
    /// so seeks and later segment requests run on the same kind of GPU.
    /// </summary>
    /// <remarks>
    /// No policy chooses a class whose workers are known to be unreachable; without a
    /// reachable one the session uses Jellyfin's settings. The "auto" policy then
    /// considers, in this order: classes that can decode the source video in hardware (if any can);
    /// the lowest load (running transcodes per weight); classes that can encode the codec
    /// the client prefers; and finally takes turns.
    /// </remarks>
    internal sealed class SessionClassSelector
    {
        /// <summary>Sessions not seen for this long are forgotten.</summary>
        public static readonly TimeSpan Expiry = TimeSpan.FromHours(6);

        /// <summary>A session counts towards its class's load for this long after it was assigned, before its transcode shows up.</summary>
        public static readonly TimeSpan StartingWindow = TimeSpan.FromSeconds(30);

        private readonly ConcurrentDictionary<string, Assignment> _sessions = new(StringComparer.Ordinal);
        private readonly Func<PluginConfiguration?> _configuration;
        private readonly Func<StreamRequest, SourceVideo?> _sourceVideo;
        private readonly Func<string, bool> _isTranscoding;
        private readonly Func<HardwareClassSettings, bool> _isUnreachable;
        private readonly Func<DateTime> _now;
        private readonly object _lock = new();
        private int _turn;
        private DateTime _nextPurge;

        public SessionClassSelector(
            Func<PluginConfiguration?> configuration,
            Func<StreamRequest, SourceVideo?>? sourceVideo = null,
            Func<string, bool>? isTranscoding = null,
            Func<HardwareClassSettings, bool>? isUnreachable = null,
            Func<DateTime>? now = null)
        {
            _configuration = configuration;
            _sourceVideo = sourceVideo ?? (_ => null);
            _isTranscoding = isTranscoding ?? (_ => false);
            _isUnreachable = isUnreachable ?? (_ => false);
            _now = now ?? (() => DateTime.UtcNow);
        }

        /// <summary>
        /// Raised when a session gets a class: (PlaySessionId, class or null, reason).
        /// </summary>
        public event Action<string, HardwareClassSettings?, string>? Assigned;

        /// <summary>
        /// Gets the number of remembered sessions.
        /// </summary>
        public int Count => _sessions.Count;

        /// <summary>
        /// Gets or sets the number of sessions remembered at most; the ones not seen for the
        /// longest are forgotten beyond it.
        /// </summary>
        public int MaxSessions { get; set; } = 10_000;

        /// <summary>
        /// Gets the class of the request's session, choosing one for a new session.
        /// </summary>
        /// <returns>The class, or null to use Jellyfin's own settings.</returns>
        public HardwareClassSettings? Select(StreamRequest request)
        {
            var config = _configuration();
            if (config is null || !config.EnableHardwareClasses)
            {
                return null;
            }

            var now = _now();
            PurgeExpired(now);
            lock (_lock)
            {
                if (TryKeep(config, request, now, out var kept))
                {
                    return kept;
                }
            }

            // Outside the lock, as it queries Jellyfin's database
            var video = NeedsSourceVideo(config) ? SafeSourceVideo(request) : null;

            HardwareClassSettings? chosen;
            string reason;
            lock (_lock)
            {
                // Another request of the session may have chosen meanwhile
                if (TryKeep(config, request, now, out var kept))
                {
                    return kept;
                }

                (chosen, reason) = Choose(config, request, video);
                if (_sessions.TryGetValue(request.PlaySessionId, out var existing) && existing.ClassName == chosen?.Name)
                {
                    // Nothing changed, e.g. still no usable class: not a new assignment
                    _sessions[request.PlaySessionId] = existing with { LastSeen = now };
                    return chosen;
                }

                MakeRoom();
                _sessions[request.PlaySessionId] = new Assignment(chosen?.Name, now, now);
            }

            Assigned?.Invoke(request.PlaySessionId, chosen, reason);
            return chosen;
        }

        /// <summary>
        /// Gets whether the session keeps what it has, and what that is.
        /// </summary>
        private bool TryKeep(PluginConfiguration config, StreamRequest request, DateTime now, out HardwareClassSettings? kept)
        {
            kept = null;
            if (!_sessions.TryGetValue(request.PlaySessionId, out var existing))
            {
                return false;
            }

            if (existing.ClassName is null)
            {
                // Jellyfin's settings, e.g. as no class was usable: choose again once
                // nothing runs for the session, as a class may be usable by now
                if (!_isTranscoding(request.PlaySessionId))
                {
                    return false;
                }
            }
            else
            {
                var current = Usable(config).FirstOrDefault(c => c.Name == existing.ClassName);
                // Keep the class unless its workers went down and nothing is running
                // for the session, i.e. it is starting over (or its transcode failed)
                if (current is null || (_isUnreachable(current) && !_isTranscoding(request.PlaySessionId)))
                {
                    return false;
                }

                kept = current;
            }

            _sessions[request.PlaySessionId] = existing with { LastSeen = now };
            return true;
        }

        /// <summary>
        /// Gets whether the choice depends on the source video: only the "auto" policy looks
        /// at it, and only to decide between several classes.
        /// </summary>
        private bool NeedsSourceVideo(PluginConfiguration config) =>
            Policy(config) == HardwareClassSettings.Auto && Usable(config).Count(c => !_isUnreachable(c)) > 1;

        /// <summary>
        /// Forgets the sessions not seen for the longest once there are too many. Never one
        /// with a running transcode, which counts towards its class's load and must keep
        /// its class: a stream served by a single request is not seen again while it runs.
        /// </summary>
        private void MakeRoom()
        {
            if (_sessions.Count < MaxSessions)
            {
                return;
            }

            var idle = _sessions
                .OrderBy(pair => pair.Value.LastSeen)
                .Select(pair => pair.Key)
                .Where(id => !_isTranscoding(id))
                .Take(Math.Max(1, MaxSessions / 10))
                .ToList();
            foreach (var id in idle)
            {
                _sessions.TryRemove(id, out _);
            }
        }

        /// <summary>
        /// Gets the number of the class's sessions that are transcoding or just starting.
        /// </summary>
        public int Load(string className)
        {
            var now = _now();
            return _sessions.Count(pair => pair.Value.ClassName == className
                && (now - pair.Value.AssignedAt < StartingWindow || _isTranscoding(pair.Key)));
        }

        /// <summary>
        /// Gets whether Jellyfin runs a transcode for the playback session.
        /// </summary>
        public bool IsTranscoding(string playSessionId) => _isTranscoding(playSessionId);

        /// <summary>
        /// Gets the number of the class's sessions with a running transcode.
        /// </summary>
        public int TranscodingSessions(string className) =>
            _sessions.Count(pair => pair.Value.ClassName == className && _isTranscoding(pair.Key));

        /// <summary>
        /// Gets whether the class can decode the video in hardware with its settings.
        /// </summary>
        public static bool CanDecode(HardwareClassSettings hardwareClass, SourceVideo video)
        {
            var codec = video.Codec.ToLowerInvariant();
            if (hardwareClass.HardwareDecodingCodecs?.Contains(codec, StringComparer.OrdinalIgnoreCase) != true)
            {
                return false;
            }

            var depth = video.BitDepth ?? 8;
            return codec switch
            {
                "hevc" => depth <= 8 || (depth == 10 && hardwareClass.EnableDecodingColorDepth10Hevc),
                "vp9" => depth <= 8 || (depth == 10 && hardwareClass.EnableDecodingColorDepth10Vp9),
                "av1" => depth <= 10,
                // e.g. 10-bit H.264 is decoded in software by every class
                _ => depth <= 8,
            };
        }

        /// <summary>
        /// Gets the position of the first requested codec the class can encode (lower is better).
        /// </summary>
        public static int EncodeRank(HardwareClassSettings hardwareClass, IReadOnlyList<string> requested)
        {
            for (var i = 0; i < requested.Count; i++)
            {
                var codec = requested[i].ToLowerInvariant();
                if (codec == "h264"
                    || (codec is "hevc" or "h265" && hardwareClass.AllowHevcEncoding)
                    || (codec == "av1" && hardwareClass.AllowAv1Encoding))
                {
                    return i;
                }
            }

            return requested.Count;
        }

        private static List<HardwareClassSettings> Usable(PluginConfiguration config) =>
            config.HardwareClasses().Where(c => c.Address is not null).ToList();

        private static string Policy(PluginConfiguration config) =>
            config.DefaultHardwareClass?.Trim().ToLowerInvariant() ?? string.Empty;

        /// <summary>
        /// Chooses the class of a session. Classes whose workers are known to be unreachable
        /// are never chosen, whatever the policy: their commands would fail, or run on the
        /// local ffmpeg with hardware arguments for a GPU that is not there. Jellyfin's own
        /// settings, which the default workers or the local ffmpeg can run, are used then.
        /// </summary>
        private (HardwareClassSettings? Class, string Reason) Choose(PluginConfiguration config, StreamRequest request, SourceVideo? video)
        {
            var usable = Usable(config);
            var policy = Policy(config);
            if (usable.Count == 0 || policy.Length == 0)
            {
                return (null, usable.Count == 0 ? "no class enabled" : "default policy");
            }

            var reachable = usable.Where(c => !_isUnreachable(c)).ToList();
            if (policy != HardwareClassSettings.Alternate && policy != HardwareClassSettings.Auto)
            {
                var fixedClass = usable.FirstOrDefault(c => c.Name == policy);
                return fixedClass is null ? (null, "default class not enabled")
                    : reachable.Contains(fixedClass) ? (fixedClass, "default class")
                    : (null, "default class unreachable");
            }

            if (reachable.Count == 0)
            {
                return (null, "all classes unreachable");
            }

            var reasons = new List<string>();
            if (reachable.Count < usable.Count)
            {
                reasons.Add("skipped unreachable " + string.Join("/", usable.Except(reachable).Select(c => c.Name)));
            }

            var candidates = reachable;
            if (policy == HardwareClassSettings.Alternate)
            {
                reasons.Add("taking turns");
                return (candidates[NextTurn(candidates.Count)], string.Join("; ", reasons));
            }

            if (video is not null)
            {
                var decoding = candidates.Where(c => CanDecode(c, video)).ToList();
                if (decoding.Count > 0 && decoding.Count < candidates.Count)
                {
                    reasons.Add($"hardware decoding of {video.Codec}{(video.BitDepth > 8 ? $" {video.BitDepth}-bit" : string.Empty)}");
                    candidates = decoding;
                }
            }

            var loads = candidates.ToDictionary(c => c.Name, c => Load(c.Name) / (double)Math.Max(1, c.Weight));
            var lowest = loads.Values.Min();
            var leastLoaded = candidates.Where(c => loads[c.Name] <= lowest + 1e-9).ToList();
            if (leastLoaded.Count < candidates.Count)
            {
                reasons.Add("least loaded");
                candidates = leastLoaded;
            }

            if (request.RequestedVideoCodecs.Count > 0)
            {
                var best = candidates.Min(c => EncodeRank(c, request.RequestedVideoCodecs));
                var encoding = candidates.Where(c => EncodeRank(c, request.RequestedVideoCodecs) == best).ToList();
                if (encoding.Count < candidates.Count && best < request.RequestedVideoCodecs.Count)
                {
                    reasons.Add("encodes " + request.RequestedVideoCodecs[best]);
                    candidates = encoding;
                }
            }

            var chosen = candidates[NextTurn(candidates.Count)];
            if (candidates.Count > 1)
            {
                reasons.Add("taking turns");
            }

            reasons.Add("load " + string.Join(", ", usable.Select(c => $"{c.Name} {Load(c.Name)}/{Math.Max(1, c.Weight)}")));
            return (chosen, string.Join("; ", reasons));
        }

        // Unsigned, so it stays an index when the counter wraps around
        private int NextTurn(int count) => (int)(unchecked((uint)_turn++) % (uint)count);

        private SourceVideo? SafeSourceVideo(StreamRequest request)
        {
            try
            {
                return _sourceVideo(request);
            }
            catch (Exception)
            {
                // Selection works without it
                return null;
            }
        }

        private void PurgeExpired(DateTime now)
        {
            if (now < _nextPurge)
            {
                return;
            }

            _nextPurge = now + TimeSpan.FromMinutes(5);
            foreach (var (id, assignment) in _sessions)
            {
                if (now - assignment.LastSeen > Expiry)
                {
                    _sessions.TryRemove(id, out _);
                }
            }
        }

        private sealed record Assignment(string? ClassName, DateTime AssignedAt, DateTime LastSeen);
    }
}
