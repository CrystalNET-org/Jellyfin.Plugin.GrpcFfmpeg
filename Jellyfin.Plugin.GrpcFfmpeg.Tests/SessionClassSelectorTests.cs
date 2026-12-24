using Jellyfin.Plugin.GrpcFfmpeg.Configuration;
using Jellyfin.Plugin.GrpcFfmpeg.HardwareClasses;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Jellyfin.Plugin.GrpcFfmpeg.Tests
{
    [Collection(StaticStateCollection.Name)]
    public class SessionClassSelectorTests
    {
        private readonly PluginConfiguration _config = new()
        {
            Enabled = true,
            EnableHardwareClasses = true,
            DefaultHardwareClass = HardwareClassSettings.Alternate,
        };

        private readonly HashSet<string> _transcoding = new();
        private readonly HashSet<string> _unreachable = new();
        private readonly Dictionary<string, SourceVideo> _videos = new();
        private DateTime _now = new(2026, 10, 4, 12, 0, 0, DateTimeKind.Utc);

        public SessionClassSelectorTests()
        {
            _config.IntelClass.Enabled = true;
            _config.NvidiaClass.Enabled = true;
            // Only the NVIDIA class decodes AV1 in hardware here
            _config.IntelClass.HardwareDecodingCodecs = new[] { "h264", "hevc", "vp9" };
            _config.NvidiaClass.HardwareDecodingCodecs = new[] { "h264", "hevc", "vp9", "av1" };
        }

        private SessionClassSelector Create() => new(
            () => _config,
            request => _videos.TryGetValue(request.PlaySessionId, out var video) ? video : null,
            id => _transcoding.Contains(id),
            c => _unreachable.Contains(c.Name),
            () => _now);

        private static StreamRequest Request(string id, SessionClassSelector selector, params string[] codecs) =>
            new(id, Guid.NewGuid(), null, codecs, selector);

        private static string? Select(SessionClassSelector selector, string id, params string[] codecs) =>
            selector.Select(Request(id, selector, codecs))?.Name;

        [Fact]
        public void AlternatesBetweenClassesForNewSessions()
        {
            var selector = Create();
            Assert.Equal("intel", Select(selector, "a"));
            Assert.Equal("nvidia", Select(selector, "b"));
            Assert.Equal("intel", Select(selector, "c"));
        }

        [Fact]
        public void KeepsClassForSession()
        {
            var selector = Create();
            var first = Select(selector, "a");
            Select(selector, "b");
            for (var i = 0; i < 5; i++)
            {
                _now += TimeSpan.FromMinutes(30);
                Assert.Equal(first, Select(selector, "a"));
            }
        }

        [Fact]
        public void ReportsNewAssignmentsOnly()
        {
            var selector = Create();
            var assigned = new List<string>();
            selector.Assigned += (id, c, _) => assigned.Add(id + "=" + c?.Name);
            Select(selector, "a");
            Select(selector, "a");
            Select(selector, "b");
            Assert.Equal(new[] { "a=intel", "b=nvidia" }, assigned);
        }

        [Fact]
        public void ForgetsIdleSessions()
        {
            var selector = Create();
            Assert.Equal("intel", Select(selector, "a"));
            _now += SessionClassSelector.Expiry + TimeSpan.FromMinutes(10);
            // Expired: "a" is new again and takes the next turn
            Assert.Equal("nvidia", Select(selector, "a"));
            Assert.Equal(1, selector.Count);
        }

        [Fact]
        public void FixedDefaultClass()
        {
            _config.DefaultHardwareClass = "nvidia";
            var selector = Create();
            Assert.Equal("nvidia", Select(selector, "a"));
            Assert.Equal("nvidia", Select(selector, "b"));
        }

        [Fact]
        public void EmptyDefaultUsesJellyfinSettings()
        {
            _config.DefaultHardwareClass = string.Empty;
            Assert.Null(Select(Create(), "a"));
        }

        [Fact]
        public void SkipsUnusableClasses()
        {
            _config.NvidiaClass.GrpcHost = " ";
            var selector = Create();
            Assert.Equal("intel", Select(selector, "a"));
            Assert.Equal("intel", Select(selector, "b"));

            _config.DefaultHardwareClass = "nvidia";
            Assert.Null(Select(selector, "c"));
        }

        [Fact]
        public void DisabledMeansNoClass()
        {
            var selector = Create();
            Assert.NotNull(Select(selector, "a"));
            _config.EnableHardwareClasses = false;
            Assert.Null(Select(selector, "a"));
        }

        [Fact]
        public void ClassDisabledLaterIsReplaced()
        {
            _config.DefaultHardwareClass = HardwareClassSettings.Auto;
            var selector = Create();
            Assert.Equal("intel", Select(selector, "a"));
            _config.IntelClass.Enabled = false;
            Assert.Equal("nvidia", Select(selector, "a"));
        }

        [Fact]
        public void AutoPrefersClassThatDecodesTheMedia()
        {
            _config.DefaultHardwareClass = HardwareClassSettings.Auto;
            var selector = Create();
            _videos["av1"] = new SourceVideo("av1", 10);
            _videos["av1-2"] = new SourceVideo("av1", 8);
            Assert.Equal("nvidia", Select(selector, "av1"));
            // Even though NVIDIA is busier now
            _transcoding.Add("av1");
            Assert.Equal("nvidia", Select(selector, "av1-2"));
        }

        [Fact]
        public void AutoChecksBitDepth()
        {
            _config.DefaultHardwareClass = HardwareClassSettings.Auto;
            _config.IntelClass.EnableDecodingColorDepth10Hevc = false;
            var selector = Create();
            _videos["hevc10"] = new SourceVideo("hevc", 10);
            Assert.Equal("nvidia", Select(selector, "hevc10"));
            // 10-bit H.264: no class decodes it in hardware, so load decides
            _videos["h264-10"] = new SourceVideo("h264", 10);
            _transcoding.Add("hevc10");
            Assert.Equal("intel", Select(selector, "h264-10"));
        }

        [Fact]
        public void AutoPicksLeastLoadedClass()
        {
            _config.DefaultHardwareClass = HardwareClassSettings.Auto;
            var selector = Create();
            Assert.Equal("intel", Select(selector, "a"));
            // "a" is still starting, so it counts
            Assert.Equal("nvidia", Select(selector, "b"));

            _now += SessionClassSelector.StartingWindow + TimeSpan.FromSeconds(1);
            _transcoding.Add("a");
            // "b" stopped transcoding (e.g. direct play or ended): NVIDIA is idle
            Assert.Equal("nvidia", Select(selector, "c"));
            Assert.Equal(1, selector.Load("intel"));
            Assert.Equal(1, selector.Load("nvidia"));
        }

        [Fact]
        public void AutoUsesWeights()
        {
            _config.DefaultHardwareClass = HardwareClassSettings.Auto;
            _config.NvidiaClass.Weight = 3;
            var selector = Create();
            var picks = Enumerable.Range(0, 8).Select(i => Select(selector, "s" + i)).ToList();
            Assert.Equal(2, picks.Count(p => p == "intel"));
            Assert.Equal(6, picks.Count(p => p == "nvidia"));
        }

        [Fact]
        public void AutoPrefersClientsCodecWhenLoadIsEqual()
        {
            _config.DefaultHardwareClass = HardwareClassSettings.Auto;
            _config.NvidiaClass.AllowAv1Encoding = true;
            var selector = Create();
            Assert.Equal("nvidia", Select(selector, "a", "av1", "hevc", "h264"));
            // Load now differs: load wins over the codec preference
            Assert.Equal("intel", Select(selector, "b", "av1", "h264"));
        }

        [Fact]
        public void AutoAvoidsUnreachableClass()
        {
            _config.DefaultHardwareClass = HardwareClassSettings.Auto;
            _unreachable.Add("intel");
            var selector = Create();
            Assert.Equal("nvidia", Select(selector, "a"));
            Assert.Equal("nvidia", Select(selector, "b"));
            // All unreachable: Jellyfin's settings, which the default workers or the local ffmpeg can run
            _unreachable.Add("nvidia");
            Assert.Null(Select(selector, "c"));
            // Until a class is back
            _unreachable.Remove("intel");
            Assert.Equal("intel", Select(selector, "c"));
        }

        [Fact]
        public void NoPolicyChoosesAnUnreachableClass()
        {
            _unreachable.Add("intel");
            var selector = Create();
            Assert.Equal("nvidia", Select(selector, "a"));
            Assert.Equal("nvidia", Select(selector, "b"));
            _config.DefaultHardwareClass = "intel";
            Assert.Null(Select(selector, "c"));
            _config.DefaultHardwareClass = "nvidia";
            Assert.Equal("nvidia", Select(selector, "d"));
        }

        [Fact]
        public void ReportsASessionWithoutUsableClassOnce()
        {
            _config.DefaultHardwareClass = HardwareClassSettings.Auto;
            var selector = Create();
            var assigned = new List<string>();
            selector.Assigned += (id, c, _) => assigned.Add(id + "=" + c?.Name);
            Select(selector, "a");
            _unreachable.Add("intel");
            _unreachable.Add("nvidia");
            Select(selector, "a");
            Select(selector, "a");
            Select(selector, "a");
            Assert.Equal(new[] { "a=intel", "a=" }, assigned);
        }

        [Fact]
        public void RemembersALimitedNumberOfSessions()
        {
            var selector = Create();
            selector.MaxSessions = 20;
            for (var i = 0; i < 100; i++)
            {
                _now += TimeSpan.FromSeconds(1);
                Select(selector, "s" + i);
            }

            Assert.InRange(selector.Count, 1, 20);
            // The latest ones are kept
            var assigned = 0;
            selector.Assigned += (_, _, _) => assigned++;
            Select(selector, "s99");
            Assert.Equal(0, assigned);
        }

        [Fact]
        public void KeepsTranscodingSessionsWhenMakingRoom()
        {
            var selector = Create();
            selector.MaxSessions = 10;
            // A stream served by one request: never seen again while it runs
            var first = Select(selector, "stream");
            _transcoding.Add("stream");
            for (var i = 0; i < 50; i++)
            {
                _now += TimeSpan.FromSeconds(1);
                Select(selector, "s" + i);
            }

            Assert.Equal(1, selector.TranscodingSessions(first!));
            var assigned = 0;
            selector.Assigned += (_, _, _) => assigned++;
            Assert.Equal(first, Select(selector, "stream"));
            Assert.Equal(0, assigned);
        }

        [Fact]
        public void LooksUpTheMediaOnlyToDecideBetweenClasses()
        {
            var lookups = 0;
            SessionClassSelector CreateCounting() => new(
                () => _config,
                _ => { lookups++; return null; },
                id => _transcoding.Contains(id),
                c => _unreachable.Contains(c.Name),
                () => _now);

            _config.DefaultHardwareClass = HardwareClassSettings.Auto;
            Select(CreateCounting(), "a");
            Assert.Equal(1, lookups);
            _unreachable.Add("intel");
            Select(CreateCounting(), "b");
            _unreachable.Add("nvidia");
            Select(CreateCounting(), "c");
            _unreachable.Clear();
            _config.DefaultHardwareClass = HardwareClassSettings.Alternate;
            Select(CreateCounting(), "d");
            Assert.Equal(1, lookups);
        }

        [Fact]
        public void TrustsOnlyTheClientsOwnMarkers()
        {
            if (OperatingSystem.IsWindows())
            {
                Assert.True(ClassHealth.IsTrusted("any", null));
                return;
            }

            var directory = Directory.CreateTempSubdirectory("grpc-ffmpeg-test-").FullName;
            try
            {
                var marker = Path.Combine(directory, "marker");
                File.WriteAllText(marker, string.Empty);
                File.SetUnixFileMode(marker, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                var user = CurrentUser(marker);
                Assert.True(ClassHealth.IsTrusted(marker, user));
                // Someone else's
                Assert.False(ClassHealth.IsTrusted(marker, user + 1));
                Assert.False(ClassHealth.IsTrusted(Path.Combine(directory, "missing"), user));
                // A link to a file of the user's, which anyone can leave in a shared directory
                var link = Path.Combine(directory, "link");
                File.CreateSymbolicLink(link, marker);
                Assert.False(ClassHealth.IsTrusted(link, user));
                // Writable by others: anyone sets its time
                File.SetUnixFileMode(marker, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.OtherWrite);
                Assert.False(ClassHealth.IsTrusted(marker, user));
                File.SetUnixFileMode(marker, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                // A directory others can write to, where they can replace the file: only a sticky one counts
                File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute);
                Assert.False(ClassHealth.IsTrusted(marker, user));
                File.SetUnixFileMode(directory, File.GetUnixFileMode(directory) | UnixFileMode.StickyBit);
                Assert.True(ClassHealth.IsTrusted(marker, user));
            }
            finally
            {
                Directory.Delete(directory, true);
            }
        }

        // The user the tests run as: the one whose marker is trusted
        private static uint CurrentUser(string ownFile)
        {
            for (uint candidate = 0; candidate < 70000; candidate++)
            {
                if (ClassHealth.IsTrusted(ownFile, candidate))
                {
                    return candidate;
                }
            }

            throw new InvalidOperationException("The test's own file is not trusted for any user");
        }

        [Fact]
        public void UnauthenticatedRequestsGetNoClassAndNoSession()
        {
            var selector = Create();
            var authenticated = false;
            var request = new StreamRequest("a", Guid.NewGuid(), null, Array.Empty<string>(), selector, () => authenticated);
            Assert.Null(request.Resolve());
            Assert.Equal(0, selector.Count);
            // Jellyfin authenticates further down the pipeline
            authenticated = true;
            Assert.Equal("intel", request.Resolve()?.Name);
            Assert.Equal(1, selector.Count);
        }

        [Fact]
        public void ClassWithoutDecodingCodecsDecodesNothing()
        {
            _config.IntelClass.HardwareDecodingCodecs = null!;
            Assert.False(SessionClassSelector.CanDecode(_config.IntelClass, new SourceVideo("h264", 8)));
            var options = ConfigurationManagerProxy.WithClass(new MediaBrowser.Model.Configuration.EncodingOptions(), _config.IntelClass);
            Assert.Empty(options.HardwareDecodingCodecs);
        }

        [Fact]
        public void MovesSessionOffDownClassWhenNothingRuns()
        {
            _config.DefaultHardwareClass = HardwareClassSettings.Auto;
            var selector = Create();
            Assert.Equal("intel", Select(selector, "a"));
            _transcoding.Add("a");
            _unreachable.Add("intel");
            // Still transcoding there: keep it
            Assert.Equal("intel", Select(selector, "a"));
            // Its transcode is gone (failed or stopped): move it
            _transcoding.Remove("a");
            Assert.Equal("nvidia", Select(selector, "a"));
        }

        [Fact]
        public void MediaLookupFailureDoesNotBreakSelection()
        {
            _config.DefaultHardwareClass = HardwareClassSettings.Auto;
            var selector = new SessionClassSelector(() => _config, _ => throw new InvalidOperationException("db"));
            Assert.Equal("intel", selector.Select(Request("a", selector))?.Name);
        }

        [Fact]
        public void RequestResolvesOnce()
        {
            var selector = Create();
            var request = Request("a", selector);
            Assert.Equal("intel", request.Resolve()?.Name);
            _config.IntelClass.Enabled = false;
            Assert.Equal("intel", request.Resolve()?.Name);
        }

        [Theory]
        [InlineData("/Videos/2c3cd9f4b7e24e5f9e7a6b9c1d2e3f40/main.m3u8", "?PlaySessionId=abc&VideoCodec=hevc,h264", "abc")]
        [InlineData("/videos/2c3cd9f4b7e24e5f9e7a6b9c1d2e3f40/hls1/main/12.mp4", "?playSessionId=abc", "abc")]
        [InlineData("/jellyfin/Videos/2c3cd9f4b7e24e5f9e7a6b9c1d2e3f40/stream.mkv", "?PlaySessionId=abc", "abc")]
        // Audio never uses a GPU, and must not count as a class's load
        [InlineData("/Audio/2c3cd9f4b7e24e5f9e7a6b9c1d2e3f40/universal", "?PlaySessionId=abc", null)]
        [InlineData("/Videos/2c3cd9f4b7e24e5f9e7a6b9c1d2e3f40/main.m3u8", "?VideoCodec=h264", null)]
        [InlineData("/Items/2c3cd9f4b7e24e5f9e7a6b9c1d2e3f40/PlaybackInfo", "?PlaySessionId=abc", null)]
        [InlineData("/Sessions/Playing", "?PlaySessionId=abc", null)]
        [InlineData("/Videos", "?PlaySessionId=abc", null)]
        public void ParsesStreamingRequests(string path, string query, string? expected)
        {
            var queryCollection = new QueryCollection(Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(query));
            var request = HardwareClassStartupFilter.ParseStreamRequest(new PathString(path), queryCollection, null);
            Assert.Equal(expected, request?.PlaySessionId);
            if (request is not null)
            {
                Assert.Equal(Guid.Parse("2c3cd9f4b7e24e5f9e7a6b9c1d2e3f40"), request.ItemId);
            }
        }

        [Fact]
        public void ParsesCodecsAndMediaSource()
        {
            var query = new QueryCollection(Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(
                "?PlaySessionId=abc&VideoCodec=av1, hevc,h264&MediaSourceId=0f0e0d0c0b0a09080706050403020100"));
            var request = HardwareClassStartupFilter.ParseStreamRequest(new PathString("/Videos/not-a-guid/main.m3u8"), query, null)!;
            Assert.Equal(new[] { "av1", "hevc", "h264" }, request.RequestedVideoCodecs);
            Assert.Equal(Guid.Parse("0f0e0d0c0b0a09080706050403020100"), request.MediaSourceId);
            Assert.Null(request.ItemId);
        }

        [Fact]
        public void MarkerPathMatchesClient()
        {
            // The client sanitizes "host_port": letters, digits, '.' and '-' stay, the rest becomes '_'
            Assert.Equal("grpc-ffmpeg-unreachable-workers-nvidia.lan_50051", ClassHealth.MarkerName("workers-nvidia.lan", 50051));
            Assert.Equal("grpc-ffmpeg-unreachable-fd00__1_50051", ClassHealth.MarkerName("[fd00::1]", 50051));
            // Clients from 8.1.3-8.5 keep it in a directory of the user's own, older ones in the temp directory
            Assert.Equal(new[] { Path.Combine("/run/user/1000", "grpc-ffmpeg"), "/tmp" }, ClassHealth.MarkerDirectories("/run/user/1000", "/tmp", 1000));
            Assert.Equal(new[] { Path.Combine("/tmp", "grpc-ffmpeg-1000"), "/tmp" }, ClassHealth.MarkerDirectories(null, "/tmp", 1000));
            Assert.Equal(new[] { "/tmp" }, ClassHealth.MarkerDirectories("/ignored", "/tmp", null));
        }

        [Fact]
        public void ClassAddressesForClient()
        {
            _config.NvidiaClass.GrpcPort = 50052;
            Assert.Equal("intel=ffmpeg-workers-intel:50051;nvidia=ffmpeg-workers-nvidia:50052", Relay.ClassAddresses(_config, active: true));
            _config.NvidiaClass.GrpcHost = "fd00::1";
            Assert.Equal("intel=ffmpeg-workers-intel:50051;nvidia=[fd00::1]:50052", Relay.ClassAddresses(_config, active: true));
            _config.NvidiaClass.GrpcHost = "[fd00::1]";
            Assert.Equal("intel=ffmpeg-workers-intel:50051;nvidia=[fd00::1]:50052", Relay.ClassAddresses(_config, active: true));
        }

        [Fact]
        public void ClassAddressesFollowStartupNotTheSwitch()
        {
            // Switched on without a restart: Jellyfin does not use the classes yet
            Assert.Null(Relay.ClassAddresses(_config, active: false));
            // Switched off without a restart: sessions may still run with class settings
            _config.EnableHardwareClasses = false;
            Assert.NotNull(Relay.ClassAddresses(_config, active: true));
        }

        [Theory]
        [InlineData("workers:50051", "must not contain a port")]
        [InlineData("[fd00::1]:50051", "must not contain a port")]
        [InlineData("", "No host")]
        [InlineData("a b", "invalid characters")]
        [InlineData("a;b", "invalid characters")]
        public void RejectsInvalidClassHosts(string host, string error)
        {
            _config.IntelClass.GrpcHost = host;
            Assert.Contains(error, _config.IntelClass.AddressError, StringComparison.Ordinal);
            Assert.Null(_config.IntelClass.Address);
            Assert.Equal("nvidia=ffmpeg-workers-nvidia:50051", Relay.ClassAddresses(_config, active: true));
        }

        [Fact]
        public void ClassNamesComeFromTheirSetting()
        {
            // As read from an edited or old settings file
            _config.IntelClass.Name = string.Empty;
            _config.NvidiaClass.Name = "intel";
            _config.IntelClass = null!;
            Assert.Equal(new[] { "intel", "nvidia" }, _config.HardwareClasses().Select(c => c.Name));
            Assert.Equal("ffmpeg-workers-intel", _config.IntelClass.GrpcHost);
            Assert.Equal(MediaBrowser.Model.Entities.HardwareAccelerationType.nvenc, _config.NvidiaClass.AccelerationType);
        }

        [Fact]
        public void SessionOnJellyfinSettingsGetsClassOnceUsable()
        {
            _config.IntelClass.Enabled = false;
            _config.NvidiaClass.Enabled = false;
            var selector = Create();
            Assert.Null(Select(selector, "a"));
            _config.NvidiaClass.Enabled = true;
            // Not while its transcode runs
            _transcoding.Add("a");
            Assert.Null(Select(selector, "a"));
            _transcoding.Remove("a");
            Assert.Equal("nvidia", Select(selector, "a"));
            Assert.Equal("nvidia", Select(selector, "a"));
        }

        [Fact]
        public void ClassAppliesAfterTheRequestOnlyWhileTheSessionTranscodes()
        {
            var selector = Create();
            var request = Request("a", selector);
            Assert.Equal("intel", request.Resolve()?.Name);
            request.Complete();
            // e.g. a timer created during the request
            Assert.Null(request.Resolve());
            _transcoding.Add("a");
            // e.g. the tasks following the output of the ffmpeg process started for it
            Assert.Equal("intel", request.Resolve()?.Name);

            // Never chosen after the request
            var late = Request("b", selector);
            late.Complete();
            _transcoding.Add("b");
            Assert.Null(late.Resolve());
            Assert.Equal(1, selector.Count);

            // Nor is the ended request's authentication looked at again
            var asked = 0;
            var ended = new StreamRequest("c", Guid.NewGuid(), null, Array.Empty<string>(), selector, () => { asked++; return true; });
            ended.Complete();
            Assert.Null(ended.Resolve());
            Assert.Equal(0, asked);
        }
    }
}
