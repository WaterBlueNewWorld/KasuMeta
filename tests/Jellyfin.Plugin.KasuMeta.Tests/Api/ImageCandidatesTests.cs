using System.Net;
using System.Security.Claims;
using Jellyfin.Plugin.KasuMeta.Api;
using Jellyfin.Plugin.KasuMeta.Api.Models;
using Jellyfin.Plugin.KasuMeta.Configuration;
using Jellyfin.Plugin.KasuMeta.Fetching;
using Jellyfin.Plugin.KasuMeta.Library;
using Jellyfin.Plugin.KasuMeta.Providers;
using Jellyfin.Plugin.KasuMeta.Providers.Tmdb;
using Jellyfin.Plugin.KasuMeta.Storage;
using Jellyfin.Plugin.KasuMeta.Tests.Storage;
using Jellyfin.Plugin.KasuMeta.Tests.Support;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.KasuMeta.Tests.Api;

/// <summary>
/// The images an admin picks from (TMDB's full list and Jellyfin's installed image providers),
/// a pick kept as a link with its size, and the images KasuMeta serves itself at the size asked.
/// </summary>
public sealed class ImageCandidatesTests : IDisposable
{
    private static readonly CancellationToken None = CancellationToken.None;
    private static readonly Guid UserId = Guid.Parse("5eb3da7c3bf744ffa98cb4c5c3011705");
    private static readonly Guid Series = Guid.Parse("dbbeb091b27f1f423e8b2142cb8bbe73");
    private static readonly Guid Hidden = Guid.Parse("bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb");
    private static readonly Guid Season = Guid.Parse("cccccccccccccccccccccccccccccccc");
    private static readonly Guid Episode = Guid.Parse("dddddddddddddddddddddddddddddddd");

    private readonly TestDatabase _db = new();
    private readonly FakeLibrary _library = new();
    private readonly FakeTmdb _tmdb = new();
    private readonly FakeRemoteImages _remote = new();
    private readonly FakeImageFiles _files = new();
    private readonly FakeResizer _resizer = new();
    private readonly ManualTimeProvider _time = new(new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero));
    private readonly CandidateThumbnails _thumbnails;
    private readonly FakeConfig _config = new(new PluginConfiguration { EnabledLocales = ["ja-JP", "es-MX"], TmdbApiKey = "k" });

    public ImageCandidatesTests()
    {
        _thumbnails = new CandidateThumbnails(_time);
        _library.Add(FakeLibrary.Series(Series, "283938"));
        _library.Add(FakeLibrary.Series(Hidden, "1"));
        _library.Add(FakeLibrary.Season(Season, "283938", 1));
        _library.Add(FakeLibrary.Episode(Episode, "283938", 1, 1));
        _library.VisibleTo[UserId] = [Series, Season, Episode];

        // Even the Student Council Has Its Holes!: TMDB's Japanese posters, as KasuMeta's own
        // client lists them, and as Jellyfin's providers do (its TMDb, and TheTVDB).
        _tmdb.AllImages = path => path == "tv/283938/images"
            ?
            [
                new TmdbImageOffer("Primary", Tmdb("n7C1.jpg"), 1299, 1948, "ja", 1.75, 2),
                new TmdbImageOffer("Primary", Tmdb("oY15.jpg"), 1753, 2475, "ja", 0, 0),
                new TmdbImageOffer("Logo", Tmdb("logo.png"), 800, 300, "ja", 0, 0),
            ]
            : [];
        _remote.Offers =
        [
            new RemoteImageOffer(Tmdb("oY15.jpg"), "https://image.tmdb.org/t/p/w500/oY15.jpg", 1753, 2475, "ja", 0, 0, "TheMovieDb"),
            new RemoteImageOffer(Tmdb("beOF.jpg"), "https://image.tmdb.org/t/p/w500/beOF.jpg", 966, 1382, "ja", 0, 0, "TheMovieDb"),
            // The same file as KasuMeta's n7C1, at another size: still one image.
            new RemoteImageOffer("https://image.tmdb.org/t/p/w780/n7C1.jpg", null, null, null, null, null, null, "TheMovieDb"),
            new RemoteImageOffer(Tmdb("en.jpg"), null, 1440, 2160, "en", 3.3, 1, "TheMovieDb"),
            new RemoteImageOffer(Tvdb("680e1e83.jpg"), Tvdb("680e1e83_t.jpg"), 680, 1000, "ja", null, null, "TheTVDB"),
            new RemoteImageOffer(Tvdb("680e1e60.jpg"), Tvdb("680e1e60_t.jpg"), 680, 1000, null, null, null, "TheTVDB"),
            new RemoteImageOffer("https://assets.example.org/fanart/poster.jpg", null, 1000, 1426, "ja", 5, 3, "Fanart"),
        ];
    }

    public void Dispose()
    {
        _files.Dispose();
        _db.Dispose();
    }

    [Fact]
    public async Task Candidates_are_one_per_image_from_every_provider_the_largest_first()
    {
        var list = await Service().GetAsync(Series, "ja-JP", "Primary", None);

        Assert.NotNull(list);
        Assert.Equal(
            [
                Tmdb("oY15.jpg"),
                Tmdb("en.jpg"),
                Tmdb("n7C1.jpg"),
                "https://assets.example.org/fanart/poster.jpg",
                Tmdb("beOF.jpg"),
                // Same size: by provider, then address.
                Tvdb("680e1e60.jpg"),
                Tvdb("680e1e83.jpg"),
            ],
            list.Images.Select(i => i.Url));
        // A file both KasuMeta and Jellyfin's TMDb list is there once, with what either said.
        Assert.Equal((1299, 1948, 1.75), (list.Images[2].Width!.Value, list.Images[2].Height!.Value, list.Images[2].VoteAverage!.Value));
        var largest = list.Images[0];
        Assert.Equal((1753, 2475, "ja", "TheMovieDb"), (largest.Width!.Value, largest.Height!.Value, largest.Language, largest.Provider));
        // Only the asked type.
        Assert.DoesNotContain(list.Images, i => i.Url.EndsWith("logo.png", StringComparison.Ordinal));
        Assert.Equal(["TheMovieDb", "TheTVDB", "Fanart"], list.Providers);
        // The locale's language first, then none, then the rest.
        Assert.Equal(["ja", "", "en"], list.Languages);
        Assert.Equal(["tv/283938/images"], _tmdb.Calls);
    }

    [Fact]
    public async Task The_picker_never_loads_an_original()
    {
        var images = (await Service().GetAsync(Series, "ja-JP", "Primary", None))!.Images.ToDictionary(i => i.Url);

        // TMDB at the picker's size, whoever listed it.
        Assert.Equal("https://image.tmdb.org/t/p/w342/oY15.jpg", images[Tmdb("oY15.jpg")].ThumbnailUrl);
        Assert.Equal("https://image.tmdb.org/t/p/w342/en.jpg", images[Tmdb("en.jpg")].ThumbnailUrl);
        // The provider's own thumbnail.
        Assert.Equal(Tvdb("680e1e83_t.jpg"), images[Tvdb("680e1e83.jpg")].ThumbnailUrl);
        // None: KasuMeta's thumbnail route, by a token that stands for that image only.
        var fanart = images["https://assets.example.org/fanart/poster.jpg"].ThumbnailUrl;
        Assert.StartsWith("KasuMeta/Images/Candidates/", fanart, StringComparison.Ordinal);
        var token = fanart["KasuMeta/Images/Candidates/".Length..];
        Assert.Equal((Series, "Primary", "https://assets.example.org/fanart/poster.jpg"), _thumbnails.Find(token));
    }

    [Fact]
    public async Task The_link_stored_for_the_locale_is_marked_current_whatever_its_tmdb_size()
    {
        await _db.Store.UpsertImagesAsync(
            [
                new LocalizedImage(Series, "ja-JP", "Primary", "https://image.tmdb.org/t/p/w500/n7C1.jpg", MetadataSources.Tmdb),
                new LocalizedImage(Series, "es-MX", "Primary", Tvdb("680e1e60.jpg"), MetadataSources.Manual),
            ],
            None);

        var list = await Service().GetAsync(Series, "ja-JP", "Primary", None);

        Assert.Equal(Tmdb("n7C1.jpg"), Assert.Single(list!.Images, i => i.Current).Url);
    }

    [Fact]
    public async Task Without_a_tmdb_key_jellyfins_providers_still_offer_theirs()
    {
        _config.Current.TmdbApiKey = string.Empty;

        var list = await Service().GetAsync(Series, "ja-JP", "Primary", None);

        Assert.Empty(_tmdb.Calls);
        Assert.Equal(_remote.Offers.Count, list!.Images.Count);
        Assert.Contains(list.Images, i => i.Url == "https://image.tmdb.org/t/p/w780/n7C1.jpg");
    }

    [Fact]
    public async Task A_season_asks_tmdb_for_its_posters_an_episode_doesnt_and_an_unknown_item_is_null()
    {
        await Service().GetAsync(Season, "ja-JP", "Primary", None);
        await Service().GetAsync(Episode, "ja-JP", "Thumb", None);

        Assert.Equal(["tv/283938/season/1/images"], _tmdb.Calls);
        Assert.Null(await Service().GetAsync(Guid.NewGuid(), "ja-JP", "Primary", None));
    }

    [Fact]
    public async Task The_candidates_route_checks_the_locale_the_type_and_the_item()
    {
        var controller = ImagesController(apiKey: true);

        Assert.IsType<BadRequestObjectResult>((await controller.GetCandidates(Series, "not a locale!", "Primary", None)).Result);
        Assert.IsType<BadRequestObjectResult>((await controller.GetCandidates(Series, "ja-JP", "Banner", None)).Result);
        Assert.IsType<NotFoundResult>((await controller.GetCandidates(Guid.NewGuid(), "ja-JP", "Primary", None)).Result);
        var list = (await controller.GetCandidates(Series, "ja_jp", "primary", None)).Value;
        Assert.Equal(("ja-JP", "Primary"), (list!.Locale, list.ImageType));
    }

    [Fact]
    public async Task A_pick_is_kept_as_a_locked_link_with_its_size_and_reverts_like_one()
    {
        var controller = ApiController();
        var images = new Dictionary<string, ManualImageValue?>
        {
            ["Primary"] = new() { Url = Tmdb("oY15.jpg"), Width = 1753, Height = 2475 },
        };
        var body = new ItemOverridesRequest { Images = images };

        var view = (await controller.SetOverrides(Series, "ja-JP", body, None)).Value!;

        var poster = view.Locales["ja-JP"].Images!["Primary"];
        Assert.Equal((Tmdb("oY15.jpg"), 1753, 2475, MetadataSources.Manual, true), (poster.Url, poster.Width!.Value, poster.Height!.Value, poster.Source, poster.Locked));
        // A size that can't be one is refused.
        images["Primary"] = new ManualImageValue { Url = Tmdb("oY15.jpg"), Width = 0, Height = 10 };
        Assert.IsType<BadRequestObjectResult>((await controller.SetOverrides(Series, "ja-JP", body, None)).Result);
        // Back to the provider's: removed, as any link.
        images["Primary"] = null;
        view = (await controller.SetOverrides(Series, "ja-JP", body, None)).Value!;
        Assert.False(view.Locales.TryGetValue("ja-JP", out var left) && left.Images?.ContainsKey("Primary") == true);
    }

    [Fact]
    public void Overlays_point_at_kasumetas_sized_copy_for_every_host_but_tmdb()
    {
        var at = new DateTimeOffset(2026, 12, 8, 0, 0, 0, TimeSpan.Zero);
        LocalizedImage Image(string type, string url, bool file = false) =>
            new(Series, "ja-JP", type, url, MetadataSources.Manual, HasFile: file) { UpdatedAt = at };

        var overlay = OverlayService.Resolve(
            [],
            [Image("Primary", Tvdb("680e1e83.jpg")), Image("Backdrop", Tmdb("b.jpg")), Image("Logo", string.Empty, file: true)],
            "ja-JP",
            fallbackToBase: false,
            ["ja-JP"])!;

        Assert.Equal(
            "KasuMeta/Items/dbbeb091b27f1f423e8b2142cb8bbe73/ja-JP/Images/Primary/Served?v=" + at.ToUnixTimeSeconds(),
            overlay.Images!["Primary"].Served);
        Assert.Null(overlay.Images["Backdrop"].Served);
        Assert.StartsWith("KasuMeta/Items/dbbeb091b27f1f423e8b2142cb8bbe73/ja-JP/Images/Logo/Served?v=", overlay.Images["Logo"].Served, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_link_to_another_host_is_fetched_once_and_served_at_the_size_asked()
    {
        await _db.Store.UpsertImagesAsync([new LocalizedImage(Series, "ja-JP", "Primary", Tvdb("680e1e83.jpg"), MetadataSources.Manual)], None);
        var controller = ImagesController(user: UserId);

        var sized = Assert.IsType<PhysicalFileResult>(await controller.GetServedImage(Series, "ja-JP", "Primary", 99_999, None));
        Assert.Equal(("image/webp", 4096), (sized.ContentType, _resizer.Widths.Single()));
        Assert.Equal([Tvdb("680e1e83.jpg")], _files.Fetched);
        Assert.NotEmpty(controller.Response.Headers.ETag.ToString());
        Assert.Equal("private, max-age=86400", controller.Response.Headers.CacheControl.ToString());
        // Without a width: the original.
        var original = Assert.IsType<PhysicalFileResult>(await ImagesController(user: UserId).GetServedImage(Series, "ja-JP", "Primary", null, None));
        Assert.Equal("image/png", original.ContentType);
    }

    [Fact]
    public async Task The_served_route_leaves_tmdb_to_tmdb_and_hides_what_the_caller_cant_see()
    {
        await _db.Store.UpsertImagesAsync(
            [
                new LocalizedImage(Series, "ja-JP", "Backdrop", Tmdb("b.jpg"), MetadataSources.Tmdb),
                new LocalizedImage(Hidden, "ja-JP", "Primary", Tvdb("x.jpg"), MetadataSources.Manual),
            ],
            None);
        var controller = ImagesController(user: UserId);

        Assert.IsType<NotFoundResult>(await controller.GetServedImage(Series, "ja-JP", "Backdrop", 300, None));
        Assert.IsType<NotFoundResult>(await controller.GetServedImage(Hidden, "ja-JP", "Primary", 300, None));
        Assert.IsType<NotFoundResult>(await controller.GetServedImage(Series, "es-MX", "Primary", 300, None));
        Assert.IsType<ForbidResult>(await ImagesController().GetServedImage(Series, "ja-JP", "Primary", 300, None));
        Assert.Empty(_files.Fetched);
    }

    [Fact]
    public async Task An_uploaded_file_is_served_resized_too()
    {
        var png = UploadAndTermsControllerTests.Png(640, 960, 2_000);
        await ApiController().StoreUploadAsync(Series, "ja-JP", "Logo", new FormFile(new MemoryStream(png), 0, png.Length, "file", "logo.png"), locked: null, None);

        var result = Assert.IsType<PhysicalFileResult>(await ImagesController(user: UserId).GetServedImage(Series, "ja-JP", "Logo", 300, None));

        Assert.Equal("image/webp", result.ContentType);
        Assert.Equal(png, await File.ReadAllBytesAsync(Assert.Single(_files.Uploads)));
    }

    [Fact]
    public async Task An_image_that_couldnt_be_had_isnt_kept_as_missing_by_the_browser()
    {
        await _db.Store.UpsertImagesAsync([new LocalizedImage(Series, "ja-JP", "Primary", Tvdb("680e1e83.jpg"), MetadataSources.Manual)], None);
        _files.Down = true;
        var controller = ImagesController(user: UserId);

        Assert.IsType<NotFoundResult>(await controller.GetServedImage(Series, "ja-JP", "Primary", 300, None));

        Assert.Equal("no-store", controller.Response.Headers.CacheControl.ToString());
        Assert.Empty(controller.Response.Headers.ETag.ToString());
    }

    [Fact]
    public async Task A_file_too_large_to_decode_is_served_as_it_is()
    {
        await _db.Store.UpsertImagesAsync([new LocalizedImage(Series, "ja-JP", "Primary", Tvdb("680e1e83.jpg"), MetadataSources.Manual)], None);
        _files.Suffix = ".whole";

        var result = Assert.IsType<PhysicalFileResult>(await ImagesController(user: UserId).GetServedImage(Series, "ja-JP", "Primary", 300, None));

        Assert.Equal("image/png", result.ContentType);
        Assert.Empty(_resizer.Widths);
    }

    [Fact]
    public async Task A_candidate_thumbnail_is_served_only_for_a_listed_candidate_while_its_token_lasts()
    {
        var token = _thumbnails.Register(Series, "Primary", "https://assets.example.org/fanart/poster.jpg");
        var controller = ImagesController(apiKey: true);

        Assert.IsType<PhysicalFileResult>(await controller.GetCandidateThumbnail(token, null, None));
        Assert.Equal(KasuMetaImagesController.DefaultThumbnailWidth, _resizer.Widths.Single());
        Assert.IsType<NotFoundResult>(await controller.GetCandidateThumbnail("0123456789abcdef", null, None));
        _time.Now += TimeSpan.FromHours(2);
        Assert.IsType<NotFoundResult>(await ImagesController(apiKey: true).GetCandidateThumbnail(token, null, None));
    }

    private static string Tmdb(string file) => "https://image.tmdb.org/t/p/original/" + file;

    private static string Tvdb(string file) => "https://artworks.thetvdb.com/banners/v4/series/463051/posters/" + file;

    private ImageCandidatesService Service() =>
        new(_library, _tmdb, _remote, _db.Store, _config, _thumbnails, NullLogger<ImageCandidatesService>.Instance);

    private static ControllerContext Context(Guid? user, bool apiKey)
    {
        var claims = new List<Claim>();
        if (user is { } id)
        {
            claims.Add(new Claim(KasuMetaController.UserIdClaim, id.ToString("N")));
        }

        if (apiKey)
        {
            claims.Add(new Claim(KasuMetaController.IsApiKeyClaim, "True"));
        }

        return new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "Test")) },
        };
    }

    private KasuMetaImagesController ImagesController(Guid? user = null, bool apiKey = false) =>
        new(Service(), _thumbnails, _library, _db.Store, _files, _resizer) { ControllerContext = Context(user, apiKey) };

    private KasuMetaController ApiController()
    {
        var terms = new TermDictionary(_db.Store);
        var queue = new FetchQueue();
        return new KasuMetaController(
            _config,
            new OverlayService(_db.Store, _config, terms),
            new SearchService(_db.Store, _library),
            _library,
            _db.Store,
            queue,
            new StatusService(_db.Store, _db.Database, queue, new ProviderStats(TimeProvider.System), _library, _config),
            terms,
            new TermItemsService(_db.Store, _library, _config, terms))
        {
            ControllerContext = Context(null, apiKey: true),
        };
    }

    private sealed class FakeRemoteImages : IRemoteImageSource
    {
        public List<RemoteImageOffer> Offers { get; set; } = [];

        public Task<IReadOnlyList<RemoteImageOffer>> GetAsync(Guid itemId, string imageType, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<RemoteImageOffer>>(imageType == "Primary" ? Offers : []);
    }

    /// <summary>Hands back a PNG file in a temp folder for any URL, and records what was fetched.</summary>
    private sealed class FakeImageFiles : IImageFiles, IDisposable
    {
        private readonly string _folder = Path.Combine(Path.GetTempPath(), "kasumeta-files-" + Guid.NewGuid().ToString("N"));

        public List<string> Fetched { get; } = [];

        public List<string> Uploads { get; } = [];

        public bool Down { get; set; }

        public string Suffix { get; set; } = string.Empty;

        public async Task<string?> GetRemoteAsync(string url, CancellationToken cancellationToken)
        {
            if (Down)
            {
                return null;
            }

            Fetched.Add(url);
            Directory.CreateDirectory(_folder);
            var path = Path.Combine(_folder, "remote-" + Fetched.Count + Suffix + ".png");
            await File.WriteAllBytesAsync(path, UploadAndTermsControllerTests.Png(680, 1000, 100), cancellationToken);
            return path;
        }

        public async Task<string?> GetUploadAsync(string key, Func<CancellationToken, Task<byte[]?>> read, CancellationToken cancellationToken)
        {
            var data = await read(cancellationToken) ?? throw new InvalidOperationException("No file stored.");
            Directory.CreateDirectory(_folder);
            var path = Path.Combine(_folder, "upload-" + Uploads.Count + ".png");
            await File.WriteAllBytesAsync(path, data, cancellationToken);
            Uploads.Add(path);
            return path;
        }

        public void Dispose()
        {
            if (Directory.Exists(_folder))
            {
                Directory.Delete(_folder, recursive: true);
            }
        }
    }

    private sealed class FakeResizer : IImageResizer
    {
        public List<int> Widths { get; } = [];

        public Task<(string Path, string MimeType)> ResizeAsync(Guid itemId, string imageType, string originalPath, int maxWidth, CancellationToken cancellationToken)
        {
            Widths.Add(maxWidth);
            return Task.FromResult((originalPath + ".w" + maxWidth + ".webp", "image/webp"));
        }
    }
}

/// <summary>The fetch-once copies KasuMeta keeps of linked images.</summary>
public sealed class ImageFilesTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "kasumeta-images-" + Guid.NewGuid().ToString("N"));
    private readonly FakeHandler _handler = new();
    private readonly Clock _time = new();
    private readonly ImageFiles _files;

    public ImageFilesTests()
    {
        _files = new ImageFiles(_folder, _handler, NullLogger<ImageFiles>.Instance, _time);
    }

    public void Dispose()
    {
        _files.Dispose();
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    [Fact]
    public async Task An_image_is_fetched_once_then_read_from_disk()
    {
        var png = UploadAndTermsControllerTests.Png(680, 1000, 500);
        _handler.RespondBytes(HttpStatusCode.OK, png);

        var first = await _files.GetRemoteAsync("https://artworks.thetvdb.com/a.jpg", CancellationToken.None);
        var second = await _files.GetRemoteAsync("https://artworks.thetvdb.com/a.jpg", CancellationToken.None);

        Assert.Equal(first, second);
        Assert.Equal(png, await File.ReadAllBytesAsync(first!));
        Assert.Single(_handler.Requests);
        // With its format's extension: Jellyfin's image processor goes by it.
        Assert.EndsWith(".png", first, StringComparison.Ordinal);
    }

    [Fact]
    public async Task What_isnt_an_image_or_isnt_there_or_isnt_http_is_not_kept()
    {
        _handler.RespondBytes(HttpStatusCode.OK, "<html>not an image</html>"u8.ToArray());
        _handler.RespondBytes(HttpStatusCode.NotFound, []);

        Assert.Null(await _files.GetRemoteAsync("https://example.org/page", CancellationToken.None));
        Assert.Null(await _files.GetRemoteAsync("https://example.org/gone.jpg", CancellationToken.None));
        Assert.Null(await _files.GetRemoteAsync("ftp://example.org/a.jpg", CancellationToken.None));
        Assert.Null(await _files.GetRemoteAsync("not a url", CancellationToken.None));
        Assert.Equal(2, _handler.Requests.Count);
        Assert.False(Directory.Exists(_folder) && Directory.EnumerateFiles(_folder).Any());
    }

    [Fact]
    public async Task An_image_over_the_limit_is_not_kept()
    {
        _handler.RespondBytes(HttpStatusCode.OK, UploadAndTermsControllerTests.Png(10, 10, ImageFiles.MaxBytes + 1));

        Assert.Null(await _files.GetRemoteAsync("https://example.org/huge.png", CancellationToken.None));
    }

    [Fact]
    public async Task An_upload_is_written_once_per_version()
    {
        static Func<CancellationToken, Task<byte[]?>> File(params byte[] data) => _ => Task.FromResult<byte[]?>(data);
        var a = await _files.GetUploadAsync("item|ja-JP|Logo|1", File(1, 2, 3), CancellationToken.None);
        // A copy on disk is enough: the database isn't read again.
        var again = await _files.GetUploadAsync("item|ja-JP|Logo|1", _ => throw new InvalidOperationException(), CancellationToken.None);
        var b = await _files.GetUploadAsync("item|ja-JP|Logo|2", File(4, 5, 6), CancellationToken.None);
        Assert.Null(await _files.GetUploadAsync("item|ja-JP|Logo|3", _ => Task.FromResult<byte[]?>(null), CancellationToken.None));

        Assert.Equal(a, again);
        Assert.Equal([1, 2, 3], await System.IO.File.ReadAllBytesAsync(a!));
        var png = await _files.GetUploadAsync("item|ja-JP|Primary|1", File(UploadAndTermsControllerTests.Png(10, 10, 100)), CancellationToken.None);
        Assert.EndsWith(".png", png, StringComparison.Ordinal);
        Assert.NotEqual(a, b);
    }

    [Fact]
    public async Task An_image_that_would_unpack_to_gigabytes_is_refused_and_an_uploaded_one_never_resized()
    {
        var bomb = UploadAndTermsControllerTests.Png(20_000, 20_000, 100);
        _handler.RespondBytes(HttpStatusCode.OK, bomb);
        _handler.RespondBytes(HttpStatusCode.OK, UploadAndTermsControllerTests.Png(7_680, 4_320, 100));

        Assert.Null(await _files.GetRemoteAsync("https://example.org/bomb.png", CancellationToken.None));
        var large = await _files.GetRemoteAsync("https://example.org/8k.png", CancellationToken.None);
        Assert.True(ImageFiles.CanResize(large!));

        var upload = await _files.GetUploadAsync("bomb", _ => Task.FromResult<byte[]?>(bomb), CancellationToken.None);
        Assert.False(ImageFiles.CanResize(upload!));
        Assert.Equal("image/png", ImageFiles.ContentType(upload!));
        // Found again the same way.
        Assert.Equal(upload, await _files.GetUploadAsync("bomb", _ => throw new InvalidOperationException(), CancellationToken.None));
    }

    [Fact]
    public async Task A_link_that_failed_is_tried_again_only_after_a_while()
    {
        _handler.RespondBytes(HttpStatusCode.NotFound, []);
        _handler.RespondBytes(HttpStatusCode.OK, UploadAndTermsControllerTests.Png(10, 10, 100));
        const string Url = "https://example.org/a.png";

        Assert.Null(await _files.GetRemoteAsync(Url, CancellationToken.None));
        Assert.Null(await _files.GetRemoteAsync(Url, CancellationToken.None));
        Assert.Single(_handler.Requests);

        _time.Now += ImageFiles.FailureLifetime;
        Assert.NotNull(await _files.GetRemoteAsync(Url, CancellationToken.None));
        Assert.Equal(2, _handler.Requests.Count);
    }

    [Fact]
    public async Task Requests_for_one_image_share_a_fetch_that_outlives_whoever_leaves()
    {
        var gate = new TaskCompletionSource();
        var handler = new GatedHandler(gate.Task, () => new ByteArrayContent(UploadAndTermsControllerTests.Png(10, 10, 100)));
        using var files = new ImageFiles(_folder, handler, NullLogger<ImageFiles>.Instance);
        using var leaves = new CancellationTokenSource();

        var left = files.GetRemoteAsync("https://example.org/a.png", leaves.Token);
        var others = Enumerable.Range(0, 20).Select(_ => files.GetRemoteAsync("https://example.org/a.png", CancellationToken.None)).ToList();
        await leaves.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => left);
        gate.SetResult();

        Assert.All(await Task.WhenAll(others), Assert.NotNull);
        Assert.Equal(1, handler.Count);
    }

    [Fact]
    public async Task At_most_four_fetches_run_at_once()
    {
        var gate = new TaskCompletionSource();
        var handler = new GatedHandler(gate.Task, () => new ByteArrayContent(UploadAndTermsControllerTests.Png(10, 10, 100)));
        using var files = new ImageFiles(_folder, handler, NullLogger<ImageFiles>.Instance);

        var all = Enumerable.Range(0, 12).Select(i => files.GetRemoteAsync($"https://example.org/{i}.png", CancellationToken.None)).ToList();
        Assert.Equal(4, handler.Count);
        gate.SetResult();

        Assert.All(await Task.WhenAll(all), Assert.NotNull);
        Assert.Equal((12, 4), (handler.Count, handler.Most));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_body_that_stalls_or_breaks_off_is_a_failure_within_the_time_limit(bool breaks)
    {
        var handler = new GatedHandler(Task.CompletedTask, () => new StreamContent(new StuckStream(breaks)));
        using var files = new ImageFiles(_folder, handler, NullLogger<ImageFiles>.Instance, timeout: TimeSpan.FromMilliseconds(200));

        Assert.Null(await files.GetRemoteAsync("https://example.org/a.png", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20)));
    }

    [Fact]
    public async Task What_a_crash_left_half_written_goes_with_the_next_write()
    {
        Directory.CreateDirectory(_folder);
        var old = Path.Combine(_folder, "remote-old.png.part");
        var recent = Path.Combine(_folder, "remote-new.png.part");
        await File.WriteAllBytesAsync(old, [1]);
        await File.WriteAllBytesAsync(recent, [1]);
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddHours(-2));
        _handler.RespondBytes(HttpStatusCode.OK, UploadAndTermsControllerTests.Png(10, 10, 100));

        await _files.GetRemoteAsync("https://example.org/a.png", CancellationToken.None);

        Assert.False(File.Exists(old));
        Assert.True(File.Exists(recent));
    }

    [Fact]
    public void Fetches_go_straight_to_the_address_checked_and_keep_no_cookies()
    {
        using var handler = ImageFiles.CreateHandler();

        Assert.False(handler.UseProxy);
        Assert.False(handler.UseCookies);
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch.AddYears(56);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>Answers once its gate opens, and counts the requests: all, and the most at one time.</summary>
    private sealed class GatedHandler(Task gate, Func<HttpContent> content) : HttpMessageHandler
    {
        private int _count;
        private int _running;

        public int Count => _count;

        public int Most { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _count);
            lock (this)
            {
                Most = Math.Max(Most, ++_running);
            }

            await gate;
            lock (this)
            {
                _running--;
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content() };
        }
    }

    /// <summary>A body that never goes on, or whose connection breaks.</summary>
    private sealed class StuckStream(bool breaks) : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (breaks)
            {
                throw new HttpIOException(HttpRequestError.ResponseEnded);
            }

            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }

    [Theory]
    [InlineData("8.8.8.8", true)]
    [InlineData("2606:4700::1111", true)]
    [InlineData("127.0.0.1", false)]
    [InlineData("10.1.2.3", false)]
    [InlineData("172.20.0.3", false)]
    [InlineData("192.168.8.190", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("0.0.0.0", false)]
    [InlineData("::1", false)]
    [InlineData("fe80::1", false)]
    [InlineData("fd00::1", false)]
    [InlineData("::ffff:192.168.1.1", false)]
    [InlineData("64:ff9b::a9fe:a9fe", false)]
    [InlineData("64:ff9b:1::1", false)]
    [InlineData("2002:c0a8:101::1", false)]
    [InlineData("2001:0:4136:e378:8000:63bf:3fff:fdd2", false)]
    [InlineData("2001:db8::1", false)]
    [InlineData("::192.168.1.1", false)]
    [InlineData("::ffff:0:192.168.1.1", false)]
    [InlineData("::", false)]
    [InlineData("ff02::1", false)]
    [InlineData("2001:4860:4860::8888", true)]
    [InlineData("203.0.113.5", false)]
    public void Only_public_addresses_are_fetched_from(string address, bool expected)
    {
        Assert.Equal(expected, ImageFiles.IsPublic(IPAddress.Parse(address)));
    }
}
