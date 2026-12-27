using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Prometheus;
using Racearr.Web;
using Xunit;

namespace Racearr.Core.Tests;

/// <summary>
/// Web-infrastructure tests: they lock in the Prometheus exposition (names/labels/buckets the
/// existing Grafana dashboard + alerts depend on) and the *arr v3 JSON → domain mapping, which
/// the pure engine tests can't cover.
/// </summary>
public class WebInfraTests
{
    [Fact]
    public async Task Metrics_Exposition_HasPythonCompatibleNamesLabelsAndBuckets()
    {
        var registry = Metrics.NewCustomRegistry();
        var metrics = new RacearrMetrics(Metrics.WithCustomRegistry(registry));
        metrics.PreInitialize(new RacearrOptions { RadarrApiKey = "x", SonarrApiKey = "y" });
        metrics.IncPickup("radarr", "in_sla");
        metrics.IncIncident("speed_sla");

        using var ms = new MemoryStream();
        await registry.CollectAndExportAsTextAsync(ms, CancellationToken.None);
        var text = Encoding.UTF8.GetString(ms.ToArray());

        // Counter names + label sets (must match racearr.py exactly).
        Assert.Contains("racearr_pickups_total{instance=\"radarr\",result=\"in_sla\"}", text);
        Assert.Contains("racearr_incidents_total{type=\"speed_sla\"}", text);
        Assert.Contains("racearr_race_outcomes_total{instance=\"sonarr\",outcome=\"won_target\"}", text);
        // Histogram bucket boundaries (must match the Python bucket arrays exactly).
        Assert.Contains("racearr_pickup_latency_seconds_bucket{le=\"15\"}", text);
        Assert.Contains("racearr_pickup_latency_seconds_bucket{le=\"600\"}", text);
        Assert.Contains("racearr_race_winner_mbps_bucket{le=\"0.5\"}", text);
        Assert.Contains("racearr_time_to_target_seconds_bucket{le=\"30\"}", text);
    }

    // Minimal IArrClient for the queue probe: only GetQueueAsync is exercised. A null queue simulates
    // an unreachable *arr (a faulted call), so the probe must report the snapshot as unavailable.
    private sealed class QueueOnlyArr(IReadOnlyList<QueueRecord>? queue) : IArrClient
    {
        public Task<IReadOnlyList<QueueRecord>> GetQueueAsync(ArrInstance i, CancellationToken ct)
            => queue is null
                ? Task.FromException<IReadOnlyList<QueueRecord>>(new HttpRequestException("arr down"))
                : Task.FromResult(queue);
        public Task<IReadOnlyList<WantedItem>> GetWantedMissingAsync(ArrInstance i, CancellationToken ct) => Task.FromResult<IReadOnlyList<WantedItem>>([]);
        public Task<IReadOnlyList<Release>> GetReleasesAsync(ArrInstance i, int id, CancellationToken ct) => Task.FromResult<IReadOnlyList<Release>>([]);
        public Task<ArrMutationResult> ForceSearchAsync(ArrInstance i, int id, CancellationToken ct) => Task.FromResult(new ArrMutationResult(true));
        public Task<ArrMutationResult> SeasonSearchAsync(ArrInstance i, int seriesId, int seasonNumber, CancellationToken ct) => Task.FromResult(new ArrMutationResult(true));
        public Task<GrabResult> GrabAsync(ArrInstance i, int id, Release r, CancellationToken ct) => Task.FromResult(new GrabResult(GrabOutcome.Accepted));
        public Task<ArrMutationResult> DeleteQueueAsync(ArrInstance i, int id, bool rc, bool bl, CancellationToken ct) => Task.FromResult(new ArrMutationResult(true));
        public Task<LibraryStats> GetLibraryStatsAsync(ArrInstance i, CancellationToken ct) => Task.FromResult(new LibraryStats(i.Name, 0, 0));
        public Task<PlexLinkStatus> GetPlexLinkStatusAsync(ArrInstance i, CancellationToken ct) => Task.FromResult(new PlexLinkStatus(i.Name, true, true, true, null));
    }

    [Fact]
    public async Task ArrQueueProbe_MapsProgressEtaAndEstimatesSpeed_CollapsingSeasonPacks()
    {
        var options = new RacearrOptions { RadarrApiKey = "x", TorrentClient = "deluge" }; // radarr-only: no duplicate fetch
        var queue = new List<QueueRecord>
        {
            new() { Id = 1, ItemId = 10, DownloadId = "h1", Title = "Movie.2024", Size = 1000, SizeLeft = 800, TrackedDownloadState = "downloading", TimeLeftSeconds = 8 },
            // A season pack shows one row per episode with the SAME hash -> must collapse to one torrent.
            new() { Id = 2, ItemId = 20, DownloadId = "h2", Title = "Show.S01", Size = 2000, SizeLeft = 1000, TimeLeftSeconds = 20 },
            new() { Id = 3, ItemId = 21, DownloadId = "h2", Title = "Show.S01", Size = 2000, SizeLeft = 1000, TimeLeftSeconds = 20 },
        };
        var probe = new ArrQueueProbe(new QueueOnlyArr(queue), options, NullLogger<ArrQueueProbe>.Instance);

        var snap = await probe.GetByHashAsync(CancellationToken.None);

        Assert.True(snap.Available);
        Assert.Equal(2, snap.Items.Count);
        var h1 = snap.Items["h1"];
        Assert.Equal("Movie.2024", h1.Name);
        Assert.Equal(0.2, h1.Progress, 3);          // 1 - 800/1000
        Assert.Equal(100d, h1.DlSpeed, 3);          // first-tick estimate: 800 bytes remaining / 8s
        Assert.Equal(8L, h1.Eta);
        Assert.Equal("downloading", h1.State);
        Assert.Equal("", h1.Tracker);               // queue path can't provide tracker (the beta limitation)
    }

    [Fact]
    public async Task ArrQueueProbe_ReportsUnavailable_WhenNoArrAnswers()
    {
        var options = new RacearrOptions { RadarrApiKey = "x", TorrentClient = "transmission" };
        var probe = new ArrQueueProbe(new QueueOnlyArr(null), options, NullLogger<ArrQueueProbe>.Instance);

        var snap = await probe.GetByHashAsync(CancellationToken.None);

        Assert.False(snap.Available); // never fabricate zero-speed torrents when the *arr is unreachable
    }

    private sealed class StubHandler(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
    }

    private sealed class PagingStubHandler(int total = 222, bool truncateLastPage = false) : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!);
            var page = request.RequestUri!.Query.Contains("page=2", StringComparison.Ordinal) ? 2 : 1;
            var remainder = Math.Max(0, total - 200);
            var firstId = page == 1 ? remainder + 1 : 1;
            var count = page == 1 ? Math.Min(200, total) : Math.Max(0, remainder - (truncateLastPage ? 1 : 0));
            var records = Enumerable.Range(0, count)
                .Select(offset => $$"""{"id":{{firstId + offset}},"title":"Episode {{firstId + offset}}"}""");
            var json = $$"""{"page":{{page}},"pageSize":200,"totalRecords":{{total}},"records":[{{string.Join(',', records)}}]}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
        }
    }

    private sealed class SequenceStubHandler(params Func<HttpRequestMessage, HttpResponseMessage>[] responses) : HttpMessageHandler
    {
        private int _index;
        public List<HttpMethod> Methods { get; } = [];
        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Methods.Add(request.Method);
            Requests.Add(request.RequestUri!);
            return Task.FromResult(responses[Math.Min(_index++, responses.Length - 1)](request));
        }
    }

    private static ArrInstance RadarrInstance => new() { Kind = ArrKind.Radarr, Url = "http://arr", ApiKey = "k" };

    [Theory]
    [InlineData("""[{"tmdbId":1,"imdbId":"tt0000001"}]""", false)]
    [InlineData("""[{"tmdbId":2,"imdbId":"tt0000002"}]""", true)]
    [InlineData("[]", false)]
    public async Task WatchlistClient_ImdbPresenceRequiresMatchingLibraryId(string json, bool expected)
    {
        var client = new WatchlistArrClient(new HttpClient(new StubHandler(json)),
            new RacearrOptions(), NullLogger<WatchlistArrClient>.Instance);
        var item = new WatchlistItem
        {
            Title = "Identity fixture", Kind = WatchlistKind.Movie, Feed = "feed1", ImdbId = "tt0000002",
        };

        var present = await client.ExistsAsync(RadarrInstance, item, CancellationToken.None);

        Assert.Equal(expected, present);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"message":"unavailable"}""")]
    public async Task WatchlistClient_UnexpectedLibraryResponseFailsClosed(string json)
    {
        var client = new WatchlistArrClient(new HttpClient(new StubHandler(json)),
            new RacearrOptions(), NullLogger<WatchlistArrClient>.Instance);
        var item = new WatchlistItem
        {
            Title = "Identity fixture", Kind = WatchlistKind.Movie, Feed = "feed1", ImdbId = "tt0000002",
        };

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            client.ExistsAsync(RadarrInstance, item, CancellationToken.None));
    }

    [Fact]
    public async Task WatchlistClient_ImdbOnlyAddResolvesExactTmdbIdBeforePosting()
    {
        var handler = new SequenceStubHandler(
            request =>
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.Equal("/api/v3/movie/lookup/imdb", request.RequestUri!.AbsolutePath);
                Assert.Equal("?imdbId=tt0000002", request.RequestUri.Query);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"tmdbId":2,"imdbId":"tt0000002"}"""),
                };
            },
            request =>
            {
                Assert.Equal(HttpMethod.Post, request.Method);
                using var body = System.Text.Json.JsonDocument.Parse(
                    request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
                Assert.Equal(2, body.RootElement.GetProperty("tmdbId").GetInt32());
                Assert.Equal("tt0000002", body.RootElement.GetProperty("imdbId").GetString());
                Assert.Equal(7, body.RootElement.GetProperty("qualityProfileId").GetInt32());
                Assert.False(body.RootElement.GetProperty("addOptions").GetProperty("searchForMissing").GetBoolean());
                return new HttpResponseMessage(HttpStatusCode.Created);
            });
        var client = new WatchlistArrClient(new HttpClient(handler),
            new RacearrOptions { WatchlistSearchOnAdd = false }, NullLogger<WatchlistArrClient>.Instance);
        var item = new WatchlistItem
        {
            Title = "Identity fixture", Kind = WatchlistKind.Movie, Feed = "feed1", ImdbId = "tt0000002",
        };

        var result = await client.AddAsync(RadarrInstance, item, new ArrTarget(7, "/movies", null), CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal([HttpMethod.Get, HttpMethod.Post], handler.Methods);
    }

    [Theory]
    [InlineData("""{"tmdbId":7,"imdbId":"tt0000007"}""")]
    [InlineData("""{"tmdbId":0,"imdbId":"tt0000002"}""")]
    [InlineData("{}")]
    public async Task WatchlistClient_UnresolvedImdbIdentityNeverPosts(string json)
    {
        var handler = new SequenceStubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json),
        });
        var client = new WatchlistArrClient(new HttpClient(handler),
            new RacearrOptions(), NullLogger<WatchlistArrClient>.Instance);
        var item = new WatchlistItem
        {
            Title = "Identity fixture", Kind = WatchlistKind.Movie, Feed = "feed1", ImdbId = "tt0000002",
        };

        var result = await client.AddAsync(RadarrInstance, item, new ArrTarget(7, "/movies", null), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(HttpMethod.Get, Assert.Single(handler.Methods));
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Unauthorized)]
    public async Task WatchlistClient_FailedImdbLookupPreservesStatusAndNeverPosts(HttpStatusCode status)
    {
        var handler = new SequenceStubHandler(_ => new HttpResponseMessage(status));
        var client = new WatchlistArrClient(new HttpClient(handler),
            new RacearrOptions(), NullLogger<WatchlistArrClient>.Instance);
        var item = new WatchlistItem
        {
            Title = "Identity fixture", Kind = WatchlistKind.Movie, Feed = "feed1", ImdbId = "tt0000002",
        };

        var result = await client.AddAsync(RadarrInstance, item, new ArrTarget(7, "/movies", null), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal((int)status, result.StatusCode);
        Assert.Equal(HttpMethod.Get, Assert.Single(handler.Methods));
    }

    [Fact]
    public async Task ArrClient_DeleteQueue_RequestsPayloadRemovalAndBlocklist()
    {
        var handler = new SequenceStubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var client = new ArrClient(new HttpClient(handler));

        var result = await client.DeleteQueueAsync(RadarrInstance, 42, removeFromClient: true, blocklist: true, CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal(HttpMethod.Delete, Assert.Single(handler.Methods));
        var request = Assert.Single(handler.Requests);
        Assert.Equal("/api/v3/queue/42", request.AbsolutePath);
        Assert.Contains("removeFromClient=true", request.Query);
        Assert.Contains("blocklist=true", request.Query);
        Assert.Contains("skipRedownload=true", request.Query);
    }

    [Fact]
    public async Task ArrClient_MapsReleaseJson_IncludingNestedQualityAndRejections()
    {
        const string json = """
        [
          { "protocol": "torrent", "seeders": 42, "rejected": true,
            "rejections": ["Release already meets cutoff"],
            "quality": { "quality": { "resolution": 1080, "name": "Bluray-1080p" } },
            "indexer": "1337x", "indexerId": 3, "infoHash": "ABCDEF", "guid": "g1", "title": "Movie 1080p", "size": 1500000000 }
        ]
        """;
        var client = new ArrClient(new HttpClient(new StubHandler(json)));
        var releases = await client.GetReleasesAsync(RadarrInstance, 1, CancellationToken.None);

        var r = Assert.Single(releases);
        Assert.Equal("torrent", r.Protocol);
        Assert.Equal(42, r.Seeders);
        Assert.Equal(1080, r.Resolution);                                   // nested quality.quality.resolution
        Assert.True(r.Rejected);
        Assert.Equal("Release already meets cutoff", Assert.Single(r.Rejections));
        Assert.Equal(3, r.IndexerId);
        Assert.Equal("ABCDEF", r.InfoHash);
        Assert.Equal(1500000000, r.Size);                                   // size drives the fake/runt guard
    }

    [Fact]
    public async Task ArrClient_MapsQueueJson_LowercasesDownloadIdAndReadsSizeleft()
    {
        const string json = """
        { "totalRecords": 1, "records": [
          { "id": 7, "movieId": 55, "downloadId": "ABC123", "title": "Q",
            "size": 1000, "sizeleft": 250, "trackedDownloadState": "downloading", "trackedDownloadStatus": "warning" }
        ] }
        """;
        var client = new ArrClient(new HttpClient(new StubHandler(json)));
        var queue = await client.GetQueueAsync(RadarrInstance, CancellationToken.None);

        var q = Assert.Single(queue);
        Assert.Equal(7, q.Id);
        Assert.Equal(55, q.ItemId);            // movieId -> ItemId for a Radarr instance
        Assert.Equal("abc123", q.DownloadId);  // lowercased to match qBittorrent hash keys
        Assert.Equal(1000, q.Size);
        Assert.Equal(250, q.SizeLeft);
        Assert.Equal("downloading", q.TrackedDownloadState);
        Assert.Equal("warning", q.TrackedDownloadStatus);
    }

    [Fact]
    public async Task ArrClient_WantedMissing_PaginatesAllRecords()
    {
        var handler = new PagingStubHandler();
        var client = new ArrClient(new HttpClient(handler));

        var wanted = await client.GetWantedMissingAsync(RadarrInstance, CancellationToken.None);

        Assert.Equal(222, wanted.Count);
        Assert.Equal(222, wanted.Select(item => item.Id).Distinct().Count());
        Assert.Equal(2, handler.Requests.Count);
        Assert.Contains("page=1", handler.Requests[0].Query);
        Assert.Contains("page=2", handler.Requests[1].Query);
    }

    [Fact]
    public async Task ArrClient_WantedMissing_RejectsIncompleteFinalPage()
    {
        var client = new ArrClient(new HttpClient(new PagingStubHandler(truncateLastPage: true)));

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            client.GetWantedMissingAsync(RadarrInstance, CancellationToken.None));
    }

    [Fact]
    public async Task ArrClient_MapsQueueIndexer()
    {
        const string json = """
        { "totalRecords": 1, "records": [
          { "id": 7, "movieId": 55, "downloadId": "ABC123", "title": "Q",
            "indexer": "TorrentDownload", "size": 1000, "sizeleft": 250 }
        ] }
        """;
        var client = new ArrClient(new HttpClient(new StubHandler(json)));

        var record = Assert.Single(await client.GetQueueAsync(RadarrInstance, CancellationToken.None));

        Assert.Equal("TorrentDownload", record.Indexer);
    }

    [Fact]
    public async Task ArrClient_Grab_ReconcilesWrappedDuplicateAgainstQueue()
    {
        const string queue = """
        { "totalRecords": 1, "records": [
          { "id": 7, "movieId": 55, "downloadId": "", "title": "Show.S01E01 [Group]",
            "indexer": "Indexer", "size": 1000, "sizeleft": 500 }
        ] }
        """;
        var handler = new SequenceStubHandler(
            _ => new HttpResponseMessage(HttpStatusCode.InternalServerError),
            _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(queue) });
        var client = new ArrClient(new HttpClient(handler));
        var release = new Release
        {
            Guid = "g", IndexerId = 1, Indexer = "Indexer", Title = "Show S01E01", Size = 1000,
        };

        var result = await client.GrabAsync(RadarrInstance, 55, release, CancellationToken.None);

        Assert.Equal(GrabOutcome.AlreadyPresent, result.Outcome);
        Assert.Equal([HttpMethod.Post, HttpMethod.Get], handler.Methods);
    }
}
