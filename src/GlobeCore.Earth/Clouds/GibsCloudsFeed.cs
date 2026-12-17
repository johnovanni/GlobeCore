using System.Globalization;
using System.IO;
using GlobeCore.Feeds;
using GlobeCore.Imaging;
using GlobeCore.Logging;
using GlobeCore.Storage;
using GlobeCore.Time;

namespace GlobeCore.Earth.Clouds;

/// <summary>One daily VIIRS image: its UTC date (the GIBS TIME) and the JPEG bytes.</summary>
public sealed record CloudImage(DateTime DateUtc, byte[] Jpeg);

/// <summary>
/// Fetches the daily NASA GIBS VIIRS true-colour image (previous UTC day) while the clouds layer is wanted, checks it
/// hourly, and keeps it in <c>viirs_yyyy-MM-dd.jpg</c> in the clouds folder it is given (EarthWatch3D's is <c>cache\clouds</c>).
/// A whole cached file for the date means no download.
/// If the previous day is still partly black (too much black overall, or a solid gap just east of the date line, where
/// the day's last passes go) the day before is used and the previous day is tried again next run. A saved image that is
/// partly black is downloaded again.
/// </summary>
public sealed class GibsCloudsFeed : IFeed
{
    public const string Layer = "VIIRS_NOAA21_CorrectedReflectance_TrueColor";
    public const string UrlPrefix = "https://gibs.earthdata.nasa.gov/wms/epsg4326/best/wms.cgi";
    /// <summary>More black than this (between 60°N and 60°S) means the day's passes are not all in yet.</summary>
    public const double MaxBlackFraction = 0.05;
    /// <summary>More black than this in any slice of longitude (<see cref="CloudLayer.WorstBlackBand"/>) also means the day is not finished.</summary>
    public const double MaxBlackBand = 0.25;

    private static readonly TimeSpan HourlyInterval = TimeSpan.FromHours(1);
    private static readonly TimeSpan IdleInterval = TimeSpan.FromSeconds(10);

    private readonly FeedHttp _http;
    private readonly string _cloudsDir;
    private readonly IClock _clock;
    private readonly Func<bool> _wanted;
    private readonly IAppLog _log;
    private readonly Func<byte[], Bgra32Image>? _decode;
    private (DateTime Date, bool Partial)? _raised;
    private volatile bool _idle;

    /// <param name="http">The app's HTTP client; it sends the app's User-Agent.</param>
    /// <param name="cloudsDir">The folder the daily images are kept in (it must exist).</param>
    /// <param name="decode">Decodes a JPEG (any size) for the black-fraction check; without it every image is accepted.</param>
    public GibsCloudsFeed(FeedHttp http, string cloudsDir, IClock clock, Func<bool> wanted, IAppLog log,
                          Func<byte[], Bgra32Image>? decode = null)
    {
        _http = http; _cloudsDir = cloudsDir; _clock = clock; _wanted = wanted; _log = log; _decode = decode;
    }

    public string Name => "Clouds";

    /// <summary>
    /// One hour. While the layer is off the feed looks again after 10 s instead, so switching it on does not wait
    /// up to an hour for the next run.
    /// </summary>
    public TimeSpan Interval => _idle ? IdleInterval : HourlyInterval;

    /// <summary>Raised on the feed's thread when the image for the day in use is first loaded (from the network or the cache).</summary>
    public event EventHandler<CloudImage>? ImageReady;

    public static Uri RequestUri(DateTime dateUtc) => new(UrlPrefix
        + "?SERVICE=WMS&REQUEST=GetMap&VERSION=1.3.0&CRS=EPSG:4326&BBOX=-90,-180,90,180&WIDTH=4096&HEIGHT=2048&STYLES="
        + "&LAYERS=" + Layer + "&FORMAT=image/jpeg&TIME=" + dateUtc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));

    public async Task<FeedRunResult> RunOnceAsync(CancellationToken ct)
    {
        _idle = !_wanted();
        if (_idle) return FeedRunResult.Skipped;

        var yesterday = _clock.UtcNow.Date.AddDays(-1);
        var loaded = await LoadAsync(yesterday, acceptPartial: false, ct).ConfigureAwait(false);
        if (loaded is null)
        {
            _log.Info($"Clouds: the image for {yesterday:yyyy-MM-dd} is still partial; using the day before");
            loaded = await LoadAsync(yesterday.AddDays(-1), acceptPartial: true, ct).ConfigureAwait(false);
        }
        var (image, partial) = loaded!.Value;
        DeleteOlderThan(image.DateUtc);
        // Raised again for the same day only when a partial image has been replaced by a whole one.
        if (_raised != (image.DateUtc, partial))
        {
            _raised = (image.DateUtc, partial);
            ImageReady?.Invoke(this, image);
        }
        return FeedRunResult.Ok;
    }

    /// <summary>
    /// The saved image for the date if it is whole, else a download. A saved image that is partial (NASA had not
    /// finished the day when it was saved) is downloaded again. Null if what there is for the date is partial and
    /// <paramref name="acceptPartial"/> is false. With <paramref name="acceptPartial"/>, a saved partial image is used
    /// when the download fails, and tried again next run.
    /// </summary>
    private async Task<(CloudImage Image, bool Partial)?> LoadAsync(DateTime date, bool acceptPartial, CancellationToken ct)
    {
        var file = FileFor(date);
        byte[]? savedPartial = null;
        if (File.Exists(file))
        {
            try
            {
                var cached = await File.ReadAllBytesAsync(file, ct).ConfigureAwait(false);
                // A truncated JPEG decodes without an error (the decoder fills the rest), so check the end marker too.
                if (cached.Length < 2 || cached[^2] != 0xFF || cached[^1] != 0xD9) throw new InvalidDataException("The JPEG is cut short.");
                // Decoding also finds a damaged file, which must not wedge the layer for the day.
                if (!IsPartial(cached)) return (new CloudImage(date, cached), false);
                _log.Info($"Clouds: the saved image for {date:yyyy-MM-dd} is partial; downloading it again");
                savedPartial = cached;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)   // any decoder failure (FileFormatException, COMException...) means damaged
            {
                _log.Warn($"Clouds: {file} is unusable; downloading it again", ex);
                try { File.Delete(file); } catch (Exception) { }
            }
        }
        byte[] bytes;
        try
        {
            bytes = await _http.GetBytesAsync(RequestUri(date), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (savedPartial is not null && ex is HttpRequestException or TimeoutException or IOException)
        {
            if (!acceptPartial) return null;
            _log.Warn($"Clouds: could not download the image for {date:yyyy-MM-dd} again; showing the saved partial one", ex);
            return (new CloudImage(date, savedPartial), true);
        }
        bool partial = IsPartial(bytes);
        if (partial && !acceptPartial) return null;
        if (!AtomicFile.TryWriteAllBytes(file, bytes, out var error))
            _log.Warn($"Clouds: could not save {file}", error);
        return (new CloudImage(date, bytes), partial);
    }

    /// <summary>
    /// Not all the day's passes are in yet: too much black overall, or a solid gap in one place (the last passes of a
    /// UTC day cover the ocean just east of the date line, and NASA adds them hours later). False without a decoder.
    /// </summary>
    private bool IsPartial(byte[] jpeg)
    {
        if (_decode is null) return false;
        var image = _decode(jpeg);
        return CloudLayer.BlackFraction(image) > MaxBlackFraction || CloudLayer.WorstBlackBand(image) > MaxBlackBand;
    }

    private string FileFor(DateTime date) =>
        Path.Combine(_cloudsDir, "viirs_" + date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".jpg");

    private void DeleteOlderThan(DateTime date)
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(_cloudsDir, "viirs_*.jpg"))
            {
                var stem = Path.GetFileNameWithoutExtension(f)["viirs_".Length..];
                if (DateTime.TryParseExact(stem, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) && d < date)
                    File.Delete(f);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Warn("Clouds: could not delete old images", ex);
        }
    }
}
