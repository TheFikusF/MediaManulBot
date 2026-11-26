using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;

sealed class Music(HttpClient http, string apiKey, IMemoryCache cache)
{
    public async Task<MusicRelease[]> Search(string query, CancellationToken ct)
    {
        var encoded = Uri.EscapeDataString(query);
        var titles = Read("album.search", $"&album={encoded}&limit=8", ct);
        var artists = Read("artist.getTopAlbums", $"&artist={encoded}&autocorrect=1&limit=4", ct, allowMissingArtist: true);
        await Task.WhenAll(titles, artists);
        var byTitle = Items(Field(Field(await titles, "results"), "albummatches"), "album").Select(ParseAlbum).OfType<MusicRelease>().ToArray();
        var byArtist = Items(Field(await artists, "topalbums"), "album").Select(ParseAlbum).OfType<MusicRelease>();
        var results = byTitle.Where(album => album.Title.Equals(query, StringComparison.OrdinalIgnoreCase))
            .Concat(byArtist).Concat(byTitle).DistinctBy(album => album.Id).Take(8).ToArray();
        foreach (var album in results) cache.Set(("lastfm-search", album.Id), album, TimeSpan.FromHours(1));
        return results;
    }

    public async Task<MusicRelease> Get(string id, string query, CancellationToken ct)
    {
        if (cache.TryGetValue<MusicRelease>(("lastfm-details", id), out var details) && details != null) return details;
        if (!cache.TryGetValue<MusicRelease>(("lastfm-search", id), out var match) || match == null)
            match = query.Length < 2 ? null : (await Search(query, ct)).FirstOrDefault(release => release.Id == id);
        if (match == null) throw new JsonException("Last.fm album selection expired.");

        var selector = $"&artist={Uri.EscapeDataString(match.Artist)}&album={Uri.EscapeDataString(match.Title)}";
        var album = Field(await Read("album.getInfo", selector, ct), "album");
        var release = ParseAlbum(album) ?? throw new JsonException("Last.fm did not return album details.");
        release = release with { Artwork = release.Artwork ?? match.Artwork };
        return cache.Set(("lastfm-details", id), release, TimeSpan.FromHours(1));
    }

    private async Task<JsonElement> Read(string method, string parameters, CancellationToken ct, bool allowMissingArtist = false)
    {
        using var response = await http.GetAsync($"?method={method}&api_key={Uri.EscapeDataString(apiKey)}&format=json{parameters}", ct);
        JsonElement json;
        try { json = await response.Content.ReadFromJsonAsync(ApiJson.Default.JsonElement, ct); }
        catch (JsonException) when (!response.IsSuccessStatusCode)
        {
            response.EnsureSuccessStatusCode();
            throw;
        }
        if (Field(json, "error") is { ValueKind: JsonValueKind.Number } error && error.TryGetInt32(out var code))
        {
            if (allowMissingArtist && code is 6 or 7) return default;
            throw new LastFmException(method, code);
        }
        response.EnsureSuccessStatusCode();
        if (json.ValueKind != JsonValueKind.Object) throw new JsonException("Invalid Last.fm response.");
        return json;
    }

    private static MusicRelease? ParseAlbum(JsonElement album)
    {
        var title = Text(album, "name");
        var artistValue = Field(album, "artist");
        var artist = artistValue.ValueKind == JsonValueKind.String ? artistValue.GetString() : Text(artistValue, "name");
        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(artist)) return null;
        var images = Items(album, "image").Select(image => Text(image, "#text"))
            .Where(url => url != null && !url.Contains("2a96cbd8b46e442fc41c2b86b821562f", StringComparison.OrdinalIgnoreCase));
        var artwork = images.LastOrDefault(url => CoverCard.FindLink([url], "lastfm.freetls.fastly.net") != null);
        var source = CoverCard.FindLink([Text(album, "url")], "www.last.fm") ??
            $"https://www.last.fm/music/{Uri.EscapeDataString(artist)}/{Uri.EscapeDataString(title)}";
        var year = DateTime.TryParse(Text(album, "releasedate"), CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var date)
            ? date.Year.ToString(CultureInfo.InvariantCulture) : null;
        var tags = Items(Field(album, "tags"), "tag").Concat(Items(Field(album, "toptags"), "tag"))
            .Select(tag => Text(tag, "name")).OfType<string>().Where(tag => !string.IsNullOrWhiteSpace(tag))
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(8).ToArray();
        var tracks = Items(Field(album, "tracks"), "track").Select(track => Text(track, "name"))
            .OfType<string>().Where(track => !string.IsNullOrWhiteSpace(track)).ToArray();
        return new(title, artist, year, artwork, source, tags, tracks, Count(album, "listeners"), Count(album, "playcount"));
    }

    private static JsonElement Field(JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var value) ? value : default;

    private static string? Text(JsonElement obj, string key) => Field(obj, key) is { ValueKind: JsonValueKind.String } value
        ? value.GetString() : null;

    private static long? Count(JsonElement obj, string key)
    {
        var value = Field(obj, key);
        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt64(out var count) => count,
            JsonValueKind.String when long.TryParse(value.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var count) => count,
            _ => null
        };
    }

    private static IEnumerable<JsonElement> Items(JsonElement obj, string key) => Field(obj, key) switch
    {
        { ValueKind: JsonValueKind.Array } array => array.EnumerateArray(),
        { ValueKind: JsonValueKind.Object } single => [single],
        _ => []
    };
}

sealed class LastFmException(string method, int code) : HttpRequestException($"Last.fm {method} returned API error {code}.");

sealed record MusicRelease(string Title, string Artist, string? Year, string? Artwork, string SourceUrl,
    string[] Tags, string[] Tracks, long? Listeners, long? Plays)
{
    public string Id { get; } = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{Artist.ToUpperInvariant()}\0{Title.ToUpperInvariant()}"))).Substring(0, 32);
    public string Heading => CoverCard.FormatTitle(Title, Year, Artist);
    public string Description => string.Join(" · ", Tags.Prepend(Artist));

    public CoverCard ToCard()
    {
        var query = Uri.EscapeDataString(Shorten($"{Artist} {Title}", 150));
        (string Label, string Url)[] links = [("Last.fm", SourceUrl),
            ("Spotify search", $"https://open.spotify.com/search/{query}"),
            ("YouTube Music search", $"https://music.youtube.com/search?q={query}"),
            ("Deezer search", $"https://www.deezer.com/search/{query}"),
            ("Apple Music search", $"https://music.apple.com/us/search?term={query}")];
        var caption = $"<b>{WebUtility.HtmlEncode(Shorten(Heading, 250))}</b>\n" +
            $"{WebUtility.HtmlEncode(Shorten(string.Join(" · ", Tags), 300))}\n{CoverCard.CaptionLinks(links)}";
        var tracklist = Tracks.Length == 0 ? null : string.Join(" · ", Tracks.Take(8));
        if (Tracks.Length > 8) tracklist += " · …";
        return new(Artwork, caption, Heading, Tags,
            [("Listeners", Listeners?.ToString("N0", CultureInfo.InvariantCulture)),
             ("Scrobbles", Plays?.ToString("N0", CultureInfo.InvariantCulture)),
             (Tracks.Length == 0 ? "Tracks" : $"Tracks ({Tracks.Length})", tracklist)], null, links);
    }

    private static string Shorten(string value, int limit) => value.Length <= limit ? value :
        value[..(char.IsHighSurrogate(value[limit - 1]) ? limit - 1 : limit)] + "…";
}
