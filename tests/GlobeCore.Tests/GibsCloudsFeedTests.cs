using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using GlobeCore.Earth.Clouds;
using GlobeCore.Feeds;
using GlobeCore.Imaging;
using GlobeCore.Wpf.Rendering;

namespace GlobeCore.Tests;

public sealed class GibsCloudsFeedTests : IDisposable
{
    private const string TestUa = "GlobeCore.Tests/1.0";
    private static readonly string SampleJpeg = Path.Combine(AppContext.BaseDirectory, "Samples", "gibs_viirs_noaa21_truecolor_4096.jpg");
    private readonly string _root = Path.Combine(Path.GetTempPath(), "globecore-clouds-" + Guid.NewGuid().ToString("N"));
    private string CloudsDir => Path.Combine(_root, "cache", "clouds");
    private readonly SampleHttpHandler _handler = new();
    private readonly FeedHttp _http;
    private readonly TestClock _clock = new(new DateTime(2026, 11, 11, 20, 0, 0, DateTimeKind.Utc));
    private readonly RecordingLog _log = new();
    private bool _wanted = true;

    public GibsCloudsFeedTests()
    {
        Directory.CreateDirectory(CloudsDir);
        _handler.Map(GibsCloudsFeed.UrlPrefix, SampleJpeg);
        _http = new FeedHttp(TestUa, _handler);
    }

    public void Dispose()
    {
        _http.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private static Bgra32Image Decode(byte[] jpeg) => ImageConversions.DecodeToBgra32(new MemoryStream(jpeg), 512);

    private GibsCloudsFeed NewFeed() => new(_http, CloudsDir, _clock, () => _wanted, _log, Decode);

    private IEnumerable<string> GetMaps => _handler.Requests.Where(r => r.Contains("REQUEST=GetMap", StringComparison.Ordinal));

    [Fact]
    public async Task DownloadsYesterdayOnceAndCaches()
    {
        var feed = NewFeed();
        var raised = new List<CloudImage>();
        feed.ImageReady += (_, i) => raised.Add(i);

        Assert.Equal(FeedRunResult.Ok, await feed.RunOnceAsync(CancellationToken.None));
        var request = Assert.Single(GetMaps);
        Assert.Contains("TIME=2026-11-10", request);
        Assert.Contains("BBOX=-90,-180,90,180", request);
        Assert.Contains("LAYERS=VIIRS_NOAA21_CorrectedReflectance_TrueColor", request);
        var first = Assert.Single(raised);
        Assert.Equal(new DateTime(2026, 11, 10), first.DateUtc);
        Assert.Equal(await File.ReadAllBytesAsync(SampleJpeg), first.Jpeg);
        Assert.True(File.Exists(Path.Combine(CloudsDir, "viirs_2026-11-10.jpg")));

        await feed.RunOnceAsync(CancellationToken.None);
        Assert.Single(GetMaps);
        Assert.Single(raised);

        var again = NewFeed();
        var fromDisk = new List<CloudImage>();
        again.ImageReady += (_, i) => fromDisk.Add(i);
        await again.RunOnceAsync(CancellationToken.None);
        Assert.Single(GetMaps);
        Assert.Equal(first.Jpeg, Assert.Single(fromDisk).Jpeg);
    }

    [Fact]
    public async Task FallsBackWhenYesterdayIsPartial()
    {
        var blackFile = Path.Combine(_root, "black.jpg");
        await File.WriteAllBytesAsync(blackFile, MostlyBlackJpeg());
        var handler = new SampleHttpHandler();
        handler.Map(GibsCloudsFeed.UrlPrefix, SampleJpeg);
        handler.Map(GibsCloudsFeed.RequestUri(new DateTime(2026, 11, 10)).ToString(), blackFile);
        using var http = new FeedHttp(TestUa, handler);
        var feed = new GibsCloudsFeed(http, CloudsDir, _clock, () => true, _log, Decode);
        CloudImage? ready = null;
        feed.ImageReady += (_, i) => ready = i;

        Assert.Equal(FeedRunResult.Ok, await feed.RunOnceAsync(CancellationToken.None));

        Assert.Equal(2, handler.Requests.Count);
        Assert.Contains("TIME=2026-11-10", handler.Requests[0]);
        Assert.Contains("TIME=2026-11-09", handler.Requests[1]);
        Assert.Equal(new DateTime(2026, 11, 9), ready!.DateUtc);
        Assert.False(File.Exists(Path.Combine(CloudsDir, "viirs_2026-11-10.jpg")));   // the partial day is not kept
    }

    [Fact]
    public async Task FallsBackWhenYesterdayHasAGapAtTheDateLine()
    {
        // Under 5% black overall, so only the band check can catch it (seen 2026-12-17: 4.7% overall).
        var gapFile = Path.Combine(_root, "gap.jpg");
        await File.WriteAllBytesAsync(gapFile, DateLineGapJpeg());
        Assert.True(CloudLayer.BlackFraction(Decode(DateLineGapJpeg())) < GibsCloudsFeed.MaxBlackFraction);
        var handler = new SampleHttpHandler();
        handler.Map(GibsCloudsFeed.UrlPrefix, SampleJpeg);
        handler.Map(GibsCloudsFeed.RequestUri(new DateTime(2026, 11, 10)).ToString(), gapFile);
        using var http = new FeedHttp(TestUa, handler);
        var feed = new GibsCloudsFeed(http, CloudsDir, _clock, () => true, _log, Decode);
        CloudImage? ready = null;
        feed.ImageReady += (_, i) => ready = i;

        await feed.RunOnceAsync(CancellationToken.None);

        Assert.Equal(new DateTime(2026, 11, 9), ready!.DateUtc);
        Assert.False(File.Exists(Path.Combine(CloudsDir, "viirs_2026-11-10.jpg")));
    }

    [Fact]
    public async Task ASavedImageWithAGapIsDownloadedAgain()
    {
        // Saved by an older version before NASA had finished the day.
        var file = Path.Combine(CloudsDir, "viirs_2026-11-10.jpg");
        await File.WriteAllBytesAsync(file, DateLineGapJpeg());
        var feed = NewFeed();
        CloudImage? ready = null;
        feed.ImageReady += (_, i) => ready = i;

        await feed.RunOnceAsync(CancellationToken.None);

        Assert.Single(GetMaps);
        Assert.Equal(new DateTime(2026, 11, 10), ready!.DateUtc);
        Assert.Equal(await File.ReadAllBytesAsync(SampleJpeg), ready.Jpeg);
        Assert.Equal(ready.Jpeg, await File.ReadAllBytesAsync(file));
    }

    [Fact]
    public async Task ASavedDayBeforeWithAGapIsDownloadedAgain()
    {
        // Yesterday is not finished yet, and the day before was saved while it was not finished either.
        var gapFile = Path.Combine(_root, "gap.jpg");
        await File.WriteAllBytesAsync(gapFile, DateLineGapJpeg());
        await File.WriteAllBytesAsync(Path.Combine(CloudsDir, "viirs_2026-11-09.jpg"), DateLineGapJpeg());
        var handler = new SampleHttpHandler();
        handler.Map(GibsCloudsFeed.UrlPrefix, SampleJpeg);
        handler.Map(GibsCloudsFeed.RequestUri(new DateTime(2026, 11, 10)).ToString(), gapFile);
        using var http = new FeedHttp(TestUa, handler);
        var feed = new GibsCloudsFeed(http, CloudsDir, _clock, () => true, _log, Decode);
        CloudImage? ready = null;
        feed.ImageReady += (_, i) => ready = i;

        await feed.RunOnceAsync(CancellationToken.None);

        Assert.Equal(new DateTime(2026, 11, 9), ready!.DateUtc);
        Assert.Equal(await File.ReadAllBytesAsync(SampleJpeg), ready.Jpeg);
    }

    [Fact]
    public async Task ASavedDayBeforeWithAGapIsShownIfItCannotBeDownloadedAgainAndReplacedLater()
    {
        var gapFile = Path.Combine(_root, "gap.jpg");
        await File.WriteAllBytesAsync(gapFile, DateLineGapJpeg());
        var saved = Path.Combine(CloudsDir, "viirs_2026-11-09.jpg");
        await File.WriteAllBytesAsync(saved, DateLineGapJpeg());
        var handler = new SampleHttpHandler();   // only yesterday answers: the day before is not found
        handler.Map(GibsCloudsFeed.RequestUri(new DateTime(2026, 11, 10)).ToString(), gapFile);
        using var http = new FeedHttp(TestUa, handler);
        var feed = new GibsCloudsFeed(http, CloudsDir, _clock, () => true, _log, Decode);
        var raised = new List<CloudImage>();
        feed.ImageReady += (_, i) => raised.Add(i);

        Assert.Equal(FeedRunResult.Ok, await feed.RunOnceAsync(CancellationToken.None));
        Assert.Equal(new DateTime(2026, 11, 9), Assert.Single(raised).DateUtc);   // better than no clouds

        handler.Map(GibsCloudsFeed.RequestUri(new DateTime(2026, 11, 9)).ToString(), SampleJpeg);
        await feed.RunOnceAsync(CancellationToken.None);
        Assert.Equal(2, raised.Count);   // the same day again, now whole
        Assert.Equal(await File.ReadAllBytesAsync(SampleJpeg), raised[1].Jpeg);
    }

    [Fact]
    public async Task ACorruptCachedImageIsDownloadedAgain()
    {
        var file = Path.Combine(CloudsDir, "viirs_2026-11-10.jpg");
        await File.WriteAllBytesAsync(file, [1, 2, 3, 4, 5]);
        var feed = NewFeed();
        CloudImage? ready = null;
        feed.ImageReady += (_, i) => ready = i;
        await feed.RunOnceAsync(CancellationToken.None);
        Assert.Single(GetMaps);
        Assert.Equal(await File.ReadAllBytesAsync(SampleJpeg), ready!.Jpeg);
        Assert.Equal(ready.Jpeg, await File.ReadAllBytesAsync(file));
    }

    [Fact]
    public async Task ATruncatedCachedImageIsDownloadedAgain()
    {
        var file = Path.Combine(CloudsDir, "viirs_2026-11-10.jpg");
        await File.WriteAllBytesAsync(file, (await File.ReadAllBytesAsync(SampleJpeg))[..20000]);
        var feed = NewFeed();
        CloudImage? ready = null;
        feed.ImageReady += (_, i) => ready = i;
        await feed.RunOnceAsync(CancellationToken.None);
        Assert.Single(GetMaps);
        Assert.Equal(await File.ReadAllBytesAsync(SampleJpeg), ready!.Jpeg);
    }

    [Fact]
    public async Task DeletesOlderImages()
    {
        var old = Path.Combine(CloudsDir, "viirs_2026-11-05.jpg");
        await File.WriteAllBytesAsync(old, [1, 2, 3]);
        await NewFeed().RunOnceAsync(CancellationToken.None);
        Assert.False(File.Exists(old));
        Assert.True(File.Exists(Path.Combine(CloudsDir, "viirs_2026-11-10.jpg")));
    }

    [Fact]
    public async Task SkippedWhenNotWanted()
    {
        _wanted = false;
        var feed = NewFeed();
        Assert.Equal(TimeSpan.FromHours(1), feed.Interval);
        Assert.Equal(FeedRunResult.Skipped, await feed.RunOnceAsync(CancellationToken.None));
        Assert.Empty(_handler.Requests);
        Assert.True(feed.Interval < TimeSpan.FromMinutes(1));   // looks again soon, so switching the layer on is quick
        _wanted = true;
        await feed.RunOnceAsync(CancellationToken.None);
        Assert.Equal(TimeSpan.FromHours(1), feed.Interval);
    }

    /// <summary>A bright world, black from 180°W to 170°W south of 10°N (2026-12-16's unfinished image looked like this).</summary>
    private static byte[] DateLineGapJpeg()
    {
        const int w = 1024, h = 512;
        var pixels = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int i = (y * w + x) * 4;
                double lat = 90 - (y + 0.5) / h * 180, lon = -180 + (x + 0.5) / w * 360;
                byte v = (byte)(lon < -170 && lat < 10 ? 0 : 200);
                pixels[i] = pixels[i + 1] = pixels[i + 2] = v;
                pixels[i + 3] = 255;
            }
        var source = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, pixels, w * 4);
        var encoder = new JpegBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return ms.ToArray();
    }

    private static byte[] MostlyBlackJpeg()
    {
        const int w = 256, h = 128;
        var pixels = new byte[w * h * 4];
        for (int i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
        var source = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, pixels, w * 4);
        var encoder = new JpegBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return ms.ToArray();
    }
}
