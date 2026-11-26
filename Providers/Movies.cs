using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Memory;

sealed class Movies(HttpClient tmdb, HttpClient mdbList, string? mdbListKey, IMemoryCache cache)
{
    private readonly SemaphoreSlim personLookupSlots = new(8);

    public async Task<IReadOnlyDictionary<int, string>> GetPersonImdbIds(MovieCard card, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(3));
        var people = card.Cast.Concat((card.Movie.Credits?.Crew ?? [])
            .Where(person => person.Job is "Director" or "Producer")).Concat(card.Movie.Creators);
        var ids = people.Select(person => person.Id).Where(id => id > 0).Distinct();
        var matches = await Task.WhenAll(ids.Select(async id => (Id: id, ImdbId: await GetPersonImdbId(id, budget.Token))));
        ct.ThrowIfCancellationRequested();
        return matches.Where(person => person.ImdbId != null).ToDictionary(person => person.Id, person => person.ImdbId!);
    }

    private async Task<string?> GetPersonImdbId(int id, CancellationToken ct)
    {
        var key = ("person-imdb", id);
        if (cache.TryGetValue<string>(key, out var cached)) return cached;
        try
        {
            await personLookupSlots.WaitAsync(ct);
            try
            {
                if (cache.TryGetValue<string>(key, out cached)) return cached;
                var response = await tmdb.GetFromJsonAsync($"person/{id}/external_ids", ApiJson.Default.PersonExternalIds, ct);
                var imdbId = response?.ImdbId is { } value && Regex.IsMatch(value, @"\Anm[0-9]+\z") ? value : null;
                return cache.Set(key, imdbId, imdbId == null ? TimeSpan.FromHours(1) : TimeSpan.FromDays(7));
            }
            finally { personLookupSlots.Release(); }
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException)
        {
            return null;
        }
    }

    public async Task<Movie[]> Search(string query, string? kind, CancellationToken ct)
    {
        var key = (kind, query);
        if (cache.TryGetValue<Movie[]>(key, out var cached)) return cached!;
        var response = await tmdb.GetFromJsonAsync(
            $"search/{kind ?? "multi"}?include_adult=false&query={Uri.EscapeDataString(query)}", ApiJson.Default.MovieSearchResponse, ct);
        var results = (response?.Results ?? []).Select(m => kind == null ? m : m with { MediaType = kind })
            .Where(m => m.MediaType is "movie" or "tv" && m.Id > 0 && !string.IsNullOrWhiteSpace(m.Title))
            .DistinctBy(m => (m.MediaType, m.Id)).Take(8).ToArray();
        cache.Set(key, results, TimeSpan.FromMinutes(5));
        return results;
    }

    public async Task<MovieCard> Get(string kind, int id, CancellationToken ct)
    {
        var key = (kind, id);
        if (cache.TryGetValue<MovieCard>(key, out var cached)) return cached!;
        var extra = kind == "tv" ? "content_ratings,external_ids" : "release_dates";
        var details = await tmdb.GetFromJsonAsync($"{kind}/{id}?append_to_response=credits,{extra}", ApiJson.Default.Movie, ct)
            ?? throw new JsonException("Missing title details");
        var movie = details with { MediaType = kind };
        var ratings = new List<CardRating>();
        if (movie.VoteCount > 0 && movie.VoteAverage is >= 0 and <= 10)
            ratings.Add(new(FormattableString.Invariant($"🎬 TMDB {movie.VoteAverage:0.0}/10"), (decimal)movie.VoteAverage));
        var lifetime = TimeSpan.FromHours(1);
        if (!string.IsNullOrWhiteSpace(mdbListKey))
        {
            try
            {
                var response = await mdbList.GetFromJsonAsync(
                    $"tmdb/{(movie.IsTv ? "show" : "movie")}/{id}?apikey={Uri.EscapeDataString(mdbListKey)}", ApiJson.Default.MdbListResponse, ct);
                if (response?.Ratings == null) lifetime = TimeSpan.FromMinutes(5);
                foreach (var rating in response?.Ratings ?? [])
                {
                    if (rating.Value.ValueKind is not (JsonValueKind.Number or JsonValueKind.String) ||
                        !decimal.TryParse(rating.Value.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
                        continue;

                    CardRating? score = rating.Source switch
                    {
                        "imdb" when value is >= 0 and <= 10 => new(FormattableString.Invariant($"🌟 IMDb {value:0.0}/10"), value),
                        "tomatoes" when value is >= 0 and <= 100 => new(FormattableString.Invariant($"🍅 Rotten Tomatoes {value:0.#}%"), value / 10),
                        "popcorn" when value is >= 0 and <= 100 => new(FormattableString.Invariant($"🍿 Audience {value:0.#}%"), value / 10),
                        "metacritic" when value is >= 0 and <= 100 => new(FormattableString.Invariant($"Ⓜ️ Metacritic {value:0.#}/100"), value / 10),
                        "letterboxd" when value is > 0 and <= 5 => new(FormattableString.Invariant($"📽️ Letterboxd {value:0.0#}/5"), value * 2),
                        _ => null
                    };
                    if (score != null) ratings.Add(score);
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or JsonException or OperationCanceledException)
            {
                Console.Error.WriteLine($"MDBList lookup failed ({ex.GetType().Name}); using TMDB only.");
                lifetime = TimeSpan.FromMinutes(5);
            }
        }

        var cast = (movie.Credits?.Cast ?? []).Where(p => !string.IsNullOrWhiteSpace(p.Name)).OrderBy(p => p.Order).Take(MovieCard.CastLimit).ToArray();
        var card = new MovieCard(movie, ratings, cast);
        return cache.Set(key, card, lifetime);
    }

}

sealed record Movie(int Id, [property: JsonPropertyName("title")] string? MovieTitle,
    [property: JsonPropertyName("release_date")] string? ReleaseDate,
    [property: JsonPropertyName("poster_path")] string? PosterPath,
    [property: JsonPropertyName("vote_average")] double VoteAverage,
    [property: JsonPropertyName("vote_count")] int VoteCount,
    [property: JsonPropertyName("imdb_id")] string? ImdbId, Credits? Credits, string? Overview, Genre[]? Genres,
    int? Runtime, MovieReleaseDates? ReleaseDates, string? MediaType, string? Name, string? FirstAirDate,
    int[]? EpisodeRunTime, TvContentRatings? ContentRatings, PersonExternalIds? ExternalIds, long? Budget, long? Revenue,
        Person[]? CreatedBy, int? NumberOfSeasons, TvSeason[]? Seasons)
{
    public bool IsTv => MediaType == "tv";
    [JsonIgnore]
    public IEnumerable<Person> Creators => (CreatedBy ?? []).Where(person => !string.IsNullOrWhiteSpace(person.Name))
        .DistinctBy(person => person.Id);
    public string TypeLabel => IsTv ? "TV Show" : "Movie";
    public string Icon => IsTv ? "📺" : "🎬";
    [JsonIgnore]
    public string Title => (IsTv ? Name : MovieTitle) ?? "";
    public string Year => DateOnly.TryParseExact(IsTv ? FirstAirDate : ReleaseDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
        ? date.Year.ToString(CultureInfo.InvariantCulture) : "Year unknown";

    public string? AgeRating
    {
        get
        {
            if (IsTv)
            {
                var rating = (ContentRatings?.Results ?? []).FirstOrDefault(result => result.Iso31661 == "US")?.Rating;
                return string.IsNullOrWhiteSpace(rating) ? null : $"US {rating}";
            }

            var certification = (ReleaseDates?.Results ?? []).Where(region => region.Iso31661 == "US")
                .SelectMany(region => region.ReleaseDates ?? [])
                .Where(release => !string.IsNullOrWhiteSpace(release.Certification) && release.Certification is not ("NR" or "UR"))
                .OrderBy(release => release.Type == 3 ? 0 : 1) // Prefer the theatrical certification.
                .FirstOrDefault()?.Certification;
            return certification switch
            {
                "PG-13" => "US PG-13 (13+ guidance)",
                "R" => "US R (17+ unaccompanied)",
                "NC-17" => "US NC-17 (18+)",
                null => null,
                _ => $"US {certification}"
            };
        }
    }

    public string InlineDescription
    {
        get
        {
            var header = $"{Icon} {TypeLabel} · {Year}";
            if (string.IsNullOrWhiteSpace(Overview)) return header;
            var synopsis = Regex.Replace(Overview.Trim(), @"\s+", " ");
            return $"{header} · {MovieCard.Limit(synopsis, 140)}";
        }
    }

    public string? Poster(string size) => ImageUrl(PosterPath, size);

    private static string? ImageUrl(string? path, string size) => path != null && Regex.IsMatch(path, @"\A/[A-Za-z0-9_-]+\.jpg\z")
        ? $"https://image.tmdb.org/t/p/{size}{path}" : null;
}

sealed record TvSeason(int SeasonNumber, int? EpisodeCount);
sealed record TvContentRatings(TvContentRating[]? Results);
sealed record TvContentRating([property: JsonPropertyName("iso_3166_1")] string Iso31661, string? Rating);
sealed record MovieReleaseDates(RegionalReleases[]? Results);
sealed record RegionalReleases([property: JsonPropertyName("iso_3166_1")] string Iso31661, ReleaseCertification[]? ReleaseDates);
sealed record ReleaseCertification(string? Certification, int Type);
sealed record Credits(Person[] Cast, Person[] Crew);
sealed record Genre(string Name);
sealed record Person(int Id, string Name, string? Job, int Order, string? Character);

sealed record CardRating(string Label, decimal OutOfTen);

sealed record MovieCard(Movie Movie, IReadOnlyList<CardRating> Ratings, IReadOnlyList<Person> Cast, IReadOnlyDictionary<int, string>? PersonImdbIds = null)
{
    internal const int CastLimit = 20;
    public const string TagCallbackData = "movie_tag";

    private static string Escape(string text) => WebUtility.HtmlEncode(text);
    internal static string Limit(string text, int max) => text.Length <= max ? text
        : text[..(char.IsHighSurrogate(text[max - 1]) ? max - 1 : max)] + "…";

    private IEnumerable<Person> CrewWithJob(string job) => (Movie.Credits?.Crew ?? [])
        .Where(person => person.Job == job && !string.IsNullOrWhiteSpace(person.Name)).DistinctBy(person => person.Id);

    private string Heading
    {
        get
        {
            var people = Movie.IsTv ? Movie.Creators : CrewWithJob("Director");
            var names = string.Join(", ", people.Select(person => person.Name));
            var byline = names.Length > 0 ? $" by {Limit(names, 60)}" : "";
            return $"{Limit(Movie.Title, 120)} ({Movie.Year}){byline}";
        }
    }
    internal static string ScoreText(IReadOnlyList<CardRating> ratings) => ratings.Count == 0 ? "Score: Not yet rated"
        : FormattableString.Invariant($"Score: {ratings.Average(rating => rating.OutOfTen):0.0}/10");
    internal static string RichScores(IReadOnlyList<CardRating> ratings) =>
        string.Join(" ", new[] { $"<b>{ScoreText(ratings)}</b>" }.Concat(ratings.Select(rating => Tag(rating.Label))));
    internal static string Tag(string text) => $"<tg-button type=\"callback_data\" data=\"{TagCallbackData}\">{Escape(Limit(text, 32))}</tg-button>";
    private string PersonLink(Person person, int maxLength)
    {
        var url = PersonImdbIds != null && PersonImdbIds.TryGetValue(person.Id, out var imdbId)
            ? $"https://www.imdb.com/name/{imdbId}/"
            : $"https://letterboxd.com/search/cast-crew/{Uri.EscapeDataString(person.Name)}/";
        return $"<a href=\"{url}\">{Escape(Limit(person.Name, maxLength))}</a>";
    }
    private string CrewLine(int maxPerGroup, int maxNameLength)
    {
        var directors = CrewWithJob("Director").ToArray();
        var producers = CrewWithJob("Producer").ToArray();
        var directorIds = directors.Select(person => person.Id).ToHashSet();
        var producerIds = producers.Select(person => person.Id).ToHashSet();
        var groups = new List<string>();
        void Add(string label, IEnumerable<Person> people)
        {
            var links = people.Take(maxPerGroup).Select(person => PersonLink(person, maxNameLength)).ToArray();
            if (links.Length > 0) groups.Add($"<b>{label}</b> {string.Join(", ", links)}");
        }
        if (Movie.IsTv) Add("Created by", Movie.Creators);
        Add("Produced and directed by", directors.Where(person => producerIds.Contains(person.Id)));
        Add("Directed by", directors.Where(person => !producerIds.Contains(person.Id)));
        Add("Produced by", producers.Where(person => !directorIds.Contains(person.Id)));
        return string.Join(" · ", groups);
    }
    private string? Overview => string.IsNullOrWhiteSpace(Movie.Overview) ? null : Movie.Overview.Trim();
    private string CastLine => Cast.Count == 0 ? "Unknown" : string.Join("\n", Cast.Take(5).Select(person =>
        $"{PersonLink(person, 32)} — {Escape(Limit(Character(person), 40))}"));
    private static string Character(Person person) => string.IsNullOrWhiteSpace(person.Character) ? "Unknown role" : person.Character;
    private IEnumerable<(string Label, string Url)> Sources()
    {
        if ((Movie.ExternalIds?.ImdbId ?? Movie.ImdbId) is { } imdbId && Regex.IsMatch(imdbId, @"\Att[0-9]+\z"))
            yield return ("IMDb", $"https://www.imdb.com/title/{imdbId}/");
        yield return ("TMDB", $"https://www.themoviedb.org/{(Movie.IsTv ? "tv" : "movie")}/{Movie.Id}");
        yield return ("Movielinks", $"https://movielinks.ai/{(Movie.IsTv ? "tv" : "movie")}/{Movie.Id}/");
        if (Movie.IsTv) yield break;
        yield return ("Letterboxd", $"https://letterboxd.com/tmdb/{Movie.Id}/");
    }


    private IEnumerable<string> DetailLines(int maxPerGroup, int maxNameLength)
    {
        var crew = CrewLine(maxPerGroup, maxNameLength);
        if (crew.Length > 0) yield return crew;
        if (Movie.Budget is > 0 and var budget)
            yield return FormattableString.Invariant($"<b>Budget:</b> ${budget:N0} USD");
        if (Movie.Revenue is > 0 and var revenue)
            yield return FormattableString.Invariant($"<b>Worldwide box office:</b> ${revenue:N0} USD");
    }

    private string Caption
    {
        get
        {
            var lines = DetailLines(1, 30).ToList();
            if (Overview is { } overview) lines.Add($"<blockquote>{Escape(Limit(overview, 135))}</blockquote>");
            var details = lines.Count > 0 ? $"\n\n<b>Details</b>\n{string.Join("\n", lines)}" : "";
            var links = string.Join(" · ", Sources().Select(source => $"<a href=\"{source.Url}\">{source.Label}</a>"));
            var scores = string.Join(" · ", new[] { ScoreText(Ratings) }.Concat(Ratings.Select(rating => rating.Label)));
            return $"<b>{Movie.Icon} {Escape(Heading)}</b>\n{Escape(scores)}\n{Escape(string.Join(" · ", MetadataTags()))}{details}\n\n<b>Cast</b>\n{CastLine}\n\n{links}";
        }
    }

    private IEnumerable<string> MetadataTags()
    {
        if (Movie.IsTv)
        {
            if (Movie.NumberOfSeasons is > 0 and var seasonCount)
                yield return FormattableString.Invariant($"{seasonCount} {(seasonCount == 1 ? "season" : "seasons")}");

            var runtimes = (Movie.EpisodeRunTime ?? []).Where(minutes => minutes > 0).ToArray();
            if (runtimes.Length > 0)
                yield return FormattableString.Invariant($"Avg {runtimes.Average():0.#} min/ep");

            var episodeCounts = (Movie.Seasons ?? []).Where(season => season.SeasonNumber > 0 && season.EpisodeCount > 0)
                .Select(season => season.EpisodeCount!.Value).ToArray();
            if (episodeCounts.Length > 0)
                yield return FormattableString.Invariant($"Avg {episodeCounts.Average():0.#} eps/season");
        }
        else if (Movie.Runtime is > 0 and var minutes)
            yield return FormattableString.Invariant($"{minutes} min");
        yield return Movie.TypeLabel;
        if (Movie.AgeRating is { } ageRating) yield return ageRating;
    }

    public CoverCard ToCard()
    {
        var rows = string.Concat(Cast.Select(person =>
            $"<tr><td>{PersonLink(person, 80)}</td><td>{Escape(Limit(Character(person), 100))}</td></tr>"));
        var castCount = Movie.Credits?.Cast?.Length > CastLimit ? $"{CastLimit}+" : Cast.Count.ToString(CultureInfo.InvariantCulture);
        var credits = rows.Length == 0 ? "" : $"<details><summary>Cast · <b>{castCount}</b></summary><table striped compact><tr><th>Actor</th><th>Character</th></tr>{rows}</table></details>";
        var detailBody = string.Concat(DetailLines(4, 80).Select(line => $"<p>{line}</p>"));
        if (Overview is { } overview) detailBody += $"<blockquote><p>{Escape(overview)}</p></blockquote>";
        var tags = (Movie.Genres ?? []).Select(genre => genre.Name).Where(name => !string.IsNullOrWhiteSpace(name))
            .Take(8).Concat(MetadataTags()).ToArray();
        return new CoverCard(Movie.Poster("w500"), Caption, Heading, tags, [], null, Sources().ToArray(), Ratings,
            Movie: new(detailBody, credits));
    }
}
