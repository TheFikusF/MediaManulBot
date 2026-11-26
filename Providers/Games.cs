using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Caching.Memory;

sealed class Games(HttpClient http, HttpClient steamHttp, string clientId, string clientSecret, IMemoryCache cache) : IDisposable
{
    private const string SearchFields = "name,slug,first_release_date,cover.image_id,genres.name,platforms.abbreviation," +
        "involved_companies.developer,involved_companies.company.name";
    private const string DetailFields = SearchFields + ",url,summary,game_status.status,game_type.type," +
        "game_engines.name,themes.name,keywords.name,game_modes.name,player_perspectives.name," +
        "age_ratings.organization.name,age_ratings.rating_category.rating," +
        "websites.url,websites.type.type,external_games.url," +
        "multiplayer_modes.platform.abbreviation,multiplayer_modes.campaigncoop,multiplayer_modes.dropin,multiplayer_modes.lancoop," +
        "multiplayer_modes.offlinecoop,multiplayer_modes.offlinecoopmax,multiplayer_modes.offlinemax," +
        "multiplayer_modes.onlinecoop,multiplayer_modes.onlinecoopmax,multiplayer_modes.onlinemax," +
        "multiplayer_modes.splitscreen,multiplayer_modes.splitscreenonline,rating,rating_count,aggregated_rating,aggregated_rating_count";
    private readonly SemaphoreSlim requests = new(1);
    private TwitchToken? token;
    private DateTimeOffset refreshAt;
    private long lastRequest;

    public async Task<Game[]> Search(string query, CancellationToken ct)
    {
        var escaped = query.Replace('\r', ' ').Replace('\n', ' ').Replace("\\", "\\\\").Replace("\"", "\\\"");
        return await Read("games", $"fields {SearchFields}; search \"{escaped}\"; limit 8;", ApiJson.Default.GameArray, ct);
    }

    public async Task<Game> Get(int id, CancellationToken ct)
    {
        if (cache.TryGetValue<Game>(("igdb", id), out var cached) && cached != null) return cached;
        var rawId = id.ToString(CultureInfo.InvariantCulture);
        var results = await Read("games", $"fields {DetailFields}; where id = {rawId}; limit 1;", ApiJson.Default.GameArray, ct);
        var game = results.FirstOrDefault(game => game.Id == id) ?? throw new JsonException("IGDB game not found.");
        var time = GetTimeToBeat(id, rawId, ct);
        var reviews = game.SteamAppId is { } appId ? GetSteamReviews(appId, ct) : Task.FromResult<SteamReviewSummary?>(null);
        await Task.WhenAll(time, reviews);
        return cache.Set(("igdb", id), game with { TimeToBeat = await time, SteamReviews = await reviews }, TimeSpan.FromHours(1));
    }

    private async Task<GameTimeToBeat?> GetTimeToBeat(int id, string rawId, CancellationToken ct)
    {
        using var timeBudget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeBudget.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            var times = await Read("game_time_to_beats", $"fields game_id,hastily,normally,completely,count; where game_id = {rawId}; limit 1;",
                ApiJson.Default.GameTimeToBeatArray, timeBudget.Token);
            return times.FirstOrDefault(time => time.GameId == id);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException ||
            ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            var reason = ex is HttpRequestException { StatusCode: { } status } ? $"HTTP {(int)status}" : ex.GetType().Name;
            Console.Error.WriteLine($"IGDB time-to-beat lookup failed: {reason}");
            return null;
        }
    }

    private async Task<SteamReviewSummary?> GetSteamReviews(uint appId, CancellationToken ct)
    {
        try
        {
            var filters = FormattableString.Invariant($$"""{"appid":{{appId}},"languages":["all"],"day_range":0,"num_per_page":1}""");
            var path = $"IUserReviewsService/GetAppReviews/v1/?input_json={Uri.EscapeDataString(filters)}";
            var response = await steamHttp.GetFromJsonAsync(path, ApiJson.Default.SteamReviewResponse, ct);
            return response?.Response?.QuerySummary is { TotalReviews: > 0 } summary &&
                summary.TotalPositive >= 0 && summary.TotalPositive <= summary.TotalReviews ? summary : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException ||
            ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            var reason = ex is HttpRequestException { StatusCode: { } status } ? $"HTTP {(int)status}" : ex.GetType().Name;
            Console.Error.WriteLine($"Steam review lookup failed: {reason}");
            return null;
        }
    }

    private async Task<T[]> Read<T>(string endpoint, string query, JsonTypeInfo<T[]> jsonType, CancellationToken ct)
    {
        await requests.WaitAsync(ct);
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                if (token == null || DateTimeOffset.UtcNow >= refreshAt)
                {
                    using var form = new FormUrlEncodedContent(new Dictionary<string, string>
                    {
                        ["client_id"] = clientId, ["client_secret"] = clientSecret, ["grant_type"] = "client_credentials"
                    });
                    using var auth = await http.PostAsync("https://id.twitch.tv/oauth2/token", form, ct);
                    auth.EnsureSuccessStatusCode();
                    token = await auth.Content.ReadFromJsonAsync(ApiJson.Default.TwitchToken, ct);
                    if (string.IsNullOrWhiteSpace(token?.AccessToken)) throw new JsonException("Missing Twitch access token.");
                    refreshAt = DateTimeOffset.UtcNow.AddSeconds(Math.Max(0, token.ExpiresIn - 60));
                }

                // IGDB allows four requests per second; serialize calls and space their starts.
                if (lastRequest != 0)
                {
                    var remaining = TimeSpan.FromMilliseconds(250) - Stopwatch.GetElapsedTime(lastRequest);
                    if (remaining > TimeSpan.Zero) await Task.Delay(remaining, ct);
                }
                using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new StringContent(query) };
                request.Headers.Add("Client-ID", clientId);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.AccessToken);
                lastRequest = Stopwatch.GetTimestamp();
                using var response = await http.SendAsync(request, ct);
                if (response.StatusCode == HttpStatusCode.Unauthorized)
                {
                    token = null;
                    if (attempt == 0) continue;
                }
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadFromJsonAsync(jsonType, ct) ?? [];
            }
        }
        finally { requests.Release(); }
    }

    public void Dispose() => requests.Dispose();
}

sealed record TwitchToken(string AccessToken, int ExpiresIn);
sealed record GameCover(string ImageId);
sealed record GameGenre(string Name);
sealed record GamePlatform(string? Abbreviation);
sealed record GameCompany(string Name);
sealed record GameInvolvedCompany(bool Developer, GameCompany? Company);
sealed record GameNamed(string? Name);
sealed record GameWebsite(string? Url, GameType? Type);
sealed record GameType(string? Type);
sealed record GameStatus(string? Status);
sealed record GameAgeCategory(string? Rating);
sealed record GameAgeRating(GameNamed? Organization, GameAgeCategory? RatingCategory);
sealed record GameExternal(string? Url);
sealed record GameTimeToBeat(int GameId, int? Hastily, int? Normally, int? Completely, int? Count);
sealed record SteamReviewResponse(SteamReviewResult? Response);
sealed record SteamReviewResult(SteamReviewSummary? QuerySummary);
sealed record SteamReviewSummary(string? ReviewScoreDesc, int TotalPositive, int TotalReviews)
{
    public decimal PositiveShare => (decimal)TotalPositive / TotalReviews;
    public CardRating Rating => new(FormattableString.Invariant($"Steam {PositiveShare * 10:0.0}/10"), PositiveShare * 10);
    public string Description => (string.IsNullOrWhiteSpace(ReviewScoreDesc) ? "" : $"{ReviewScoreDesc} · ") +
        FormattableString.Invariant($"{PositiveShare:P0} positive ({TotalReviews:N0} reviews)");
}
sealed record GameMultiplayer(GamePlatform? Platform, bool Campaigncoop, bool Dropin, bool Lancoop,
    bool Offlinecoop, int? Offlinecoopmax, int? Offlinemax, bool Onlinecoop, int? Onlinecoopmax, int? Onlinemax,
    bool Splitscreen, bool Splitscreenonline)
{
    public string Features => string.Join(" · ", new[] {
        Limit("Online", Onlinemax), Limit("Local", Offlinemax),
        Onlinecoop || Onlinecoopmax > 0 ? Limit("Online co-op", Onlinecoopmax) ?? "Online co-op" : null,
        Offlinecoop || Offlinecoopmax > 0 ? Limit("Local co-op", Offlinecoopmax) ?? "Local co-op" : null,
        Campaigncoop ? "Campaign co-op" : null, Splitscreen ? "Split-screen" : null,
        Splitscreenonline ? "Online split-screen" : null, Lancoop ? "LAN co-op" : null, Dropin ? "Drop-in" : null
    }.OfType<string>());

    private static string? Limit(string label, int? players) => players > 0 ? $"{label}: up to {players}" : null;
}
sealed record Game(int Id, string Name, string Slug, long? FirstReleaseDate, GameCover? Cover,
    GameGenre[]? Genres, GamePlatform[]? Platforms, string? Summary, GameInvolvedCompany[]? InvolvedCompanies,
    GameWebsite[]? Websites)
{
    public string? Url { get; init; }

    public GameStatus? GameStatus { get; init; }
    public GameType? GameType { get; init; }
    public GameNamed[]? GameEngines { get; init; }
    public GameNamed[]? Themes { get; init; }
    public GameNamed[]? Keywords { get; init; }
    public GameNamed[]? GameModes { get; init; }
    public GameNamed[]? PlayerPerspectives { get; init; }
    public GameAgeRating[]? AgeRatings { get; init; }
    public GameExternal[]? ExternalGames { get; init; }
    public GameMultiplayer[]? MultiplayerModes { get; init; }
    public double? Rating { get; init; }
    public int? RatingCount { get; init; }
    public double? AggregatedRating { get; init; }
    public int? AggregatedRatingCount { get; init; }
    public GameTimeToBeat? TimeToBeat { get; init; }
    public SteamReviewSummary? SteamReviews { get; init; }

    private IEnumerable<string?> StoreUrls => (Websites ?? []).Select(website => website.Url)
        .Concat((ExternalGames ?? []).Select(game => game.Url));

    public uint? SteamAppId
    {
        get
        {
            foreach (var url in StoreUrls)
            {
                if (CoverCard.FindLink([url], "store.steampowered.com") == null) continue;
                var parts = new Uri(url!).AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2 && parts[0] == "app" &&
                    uint.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0) return id;
            }
            return null;
        }
    }

    public string? Artwork(string size) => Cover?.ImageId is { Length: > 0 } imageId
        ? $"https://images.igdb.com/igdb/image/upload/t_{size}/{Uri.EscapeDataString(imageId)}.jpg" : null;

    private DateTimeOffset? ReleaseDate => FirstReleaseDate is >= -62135596800 and <= 253402300799 and var date
        ? DateTimeOffset.FromUnixTimeSeconds(date) : null;
    private string Year => ReleaseDate?.ToString("yyyy", CultureInfo.InvariantCulture) ?? "";
    private IEnumerable<string> PlatformTags => (Platforms ?? []).Select(platform => platform.Abbreviation).OfType<string>()
        .Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.OrdinalIgnoreCase);
    private string PlatformList => string.Join(", ", PlatformTags);
    private string SourceUrl => CoverCard.FindLink([Url], "www.igdb.com") ?? $"https://www.igdb.com/games/{Uri.EscapeDataString(Slug)}";
    public string Description => string.Join(" · ", new[] { Year,
        string.Join(", ", (Genres ?? []).Select(genre => genre.Name).Take(3)), PlatformList
    }.Where(value => value.Length > 0));

    private string Developers => string.Join(", ", (InvolvedCompanies ?? []).Where(company => company.Developer)
        .Select(company => company.Company?.Name).Where(name => !string.IsNullOrWhiteSpace(name)).Distinct());
    public string Heading => CoverCard.FormatTitle(Name, Year, Developers);

    public CoverCard ToCard()
    {
        var tags = (Genres ?? []).Select(genre => genre.Name).Take(8).Concat(MetadataTags())
            .Where(tag => !string.IsNullOrWhiteSpace(tag)).Distinct(StringComparer.OrdinalIgnoreCase).Take(16).ToArray();
        var urls = StoreUrls.ToArray();
        var links = new List<(string Label, string Url)> { ("IGDB", SourceUrl) };
        if (SteamAppId is { } appId)
            links.Add(("Steam", $"https://store.steampowered.com/app/{appId.ToString(CultureInfo.InvariantCulture)}/"));
        if (CoverCard.FindLink(urls, "www.gog.com") is { } gog) links.Add(("GOG", gog));
        if (CoverCard.FindLink(urls, "store.epicgames.com") is { } epic) links.Add(("Epic Games Store", epic));
        var official = (Websites ?? []).FirstOrDefault(site =>
            site.Type?.Type?.Contains("official", StringComparison.OrdinalIgnoreCase) == true &&
            Uri.TryCreate(site.Url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
            uri.IsDefaultPort && uri.UserInfo.Length == 0);
        if (official?.Url is { } officialUrl) links.Add(("Official site", officialUrl));
        var ratings = new[] { RatingTag("IGDB community", Rating, RatingCount),
            RatingTag("IGDB critics", AggregatedRating, AggregatedRatingCount), SteamReviews?.Rating }.OfType<CardRating>().ToArray();
        var scores = string.Join(" · ", ratings.Select(rating => rating.Label).Prepend(MovieCard.ScoreText(ratings)));
        var caption = $"<b>{Encode(Heading, 185)}</b>" +
            $"\n{Encode(scores, 100)}" +
            (tags.Length == 0 ? "" : $"\n{Encode(string.Join(" · ", tags), 145)}") +
            (string.IsNullOrWhiteSpace(Summary) ? "" : $"\n\n{Encode(Summary, 450)}") +
            $"\n{CoverCard.CaptionLinks(links)}";
        return new(Artwork("cover_big"), caption, Heading, tags, Details().ToArray(), Summary, links.ToArray(),
            ratings, TimeToBeatDetail());
    }

    private IEnumerable<string> MetadataTags()
    {
        if (GameType?.Type?.Trim().Split(' ', 2)[0].Equals("DLC", StringComparison.OrdinalIgnoreCase) == true)
            yield return "DLC";
        foreach (var rating in (AgeRatings ?? []).Where(rating =>
            string.Equals(rating.Organization?.Name, "ESRB", StringComparison.OrdinalIgnoreCase)))
            if (rating.RatingCategory?.Rating is { } label && !string.IsNullOrWhiteSpace(label)) yield return $"ESRB {label}";
        foreach (var entry in (GameEngines ?? []).Concat(GameModes ?? []).Concat(PlayerPerspectives ?? []))
            if (entry.Name is { } tag) yield return tag;
        foreach (var platform in PlatformTags) yield return platform;
    }

    private IEnumerable<(string Label, string? Value)> Details()
    {
        yield return ("Status", GameStatus?.Status);
        yield return ("Themes", Names(Themes));
        yield return ("Keywords", Names(Keywords, 10));
        if (SteamReviews is { } reviews) yield return ("Steam reviews", reviews.Description);

        foreach (var mode in (MultiplayerModes ?? []).Where(mode => mode.Features.Length > 0).Take(8))
            yield return (mode.Platform?.Abbreviation is { Length: > 0 } platform ? $"Multiplayer ({platform})" : "Multiplayer", mode.Features);
    }

    private (string Label, string Value)? TimeToBeatDetail()
    {
        if (TimeToBeat is not { } time) return null;
        var durations = string.Join(" · ", new[] { Duration("Main story", time.Hastily), Duration("Typical", time.Normally),
            Duration("Completionist", time.Completely) }.OfType<string>());
        return durations.Length == 0 ? null : ("Time to beat", durations + (time.Count > 0 ? $" ({time.Count} submissions)" : ""));
    }

    private static string Names(GameNamed[]? entries, int limit = 8) => string.Join(", ", (entries ?? [])
        .Select(entry => entry.Name).Where(name => !string.IsNullOrWhiteSpace(name)).Distinct().Take(limit));

    private static CardRating? RatingTag(string label, double? rating, int? votes)
    {
        if (votes is not > 0 || rating is not (>= 0 and <= 100)) return null;
        var score = (decimal)rating.Value / 10;
        return new(FormattableString.Invariant($"{label} {score:0.0}/10"), score);
    }

    private static string? Duration(string label, int? seconds)
    {
        if (seconds is not > 0) return null;
        var minutes = (seconds.Value + 30L) / 60;
        if (minutes == 0) return $"{label}: <1m";
        if (minutes < 60) return $"{label}: {minutes}m";
        return minutes % 60 == 0 ? $"{label}: {minutes / 60}h" : $"{label}: {minutes / 60}h {minutes % 60}m";
    }

    private static string Encode(string value, int limit) => WebUtility.HtmlEncode(value.Length <= limit ? value :
        value[..(char.IsHighSurrogate(value[limit - 1]) ? limit - 1 : limit)] + "…");
}
