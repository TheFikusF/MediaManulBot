using System.Globalization;
using System.Text.Json;

sealed partial class MediaBot
{
    private static readonly HashSet<string> MoviePrefixes = new(StringComparer.OrdinalIgnoreCase)
        { "movie", "movies", "film", "films", "kino" };
    private static readonly HashSet<string> TvPrefixes = new(StringComparer.OrdinalIgnoreCase)
        { "tv", "show", "shows", "series" };
    private static readonly HashSet<string> MusicPrefixes = new(StringComparer.OrdinalIgnoreCase)
        { "music", "album", "albums", "track", "tracks" };
    private static readonly HashSet<string> GamePrefixes = new(StringComparer.OrdinalIgnoreCase)
        { "game", "games", "videogame", "videogames", "vidya" };

    private readonly object gate = new();
    private readonly Dictionary<long, CancellationTokenSource> searches = new();
    private readonly SemaphoreSlim searchSlots = new(6);

    private async Task HandleInline(JsonElement update, CancellationToken ct)
    {
        var userId = update.GetProperty("from").GetProperty("id").GetInt64();
        if (!whitelist.Contains(userId))
        {
            try { await telegram.Call("answerInlineQuery", new(InlineQueryId: update.GetProperty("id").GetString(), Results: [], CacheTime: 0, IsPersonal: true), ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex) { Log(ex); }
            return;
        }
        using var request = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lock (gate)
        {
            if (searches.TryGetValue(userId, out var previous)) previous.Cancel();
            searches[userId] = request;
        }
        var token = request.Token;
        var queryId = update.GetProperty("id").GetString();
        var operation = "Inline search";
        try
        {
            var title = (update.GetProperty("query").GetString() ?? "").Trim();
            var parts = title.Split(' ', 2, StringSplitOptions.TrimEntries);
            var prefix = parts[0];
            var kind = MoviePrefixes.Contains(prefix) ? "movie" :
                TvPrefixes.Contains(prefix) ? "tv" :
                music != null && MusicPrefixes.Contains(prefix) ? "music" :
                games != null && GamePrefixes.Contains(prefix) ? "game" : null;
            if (kind != null) title = parts.Length == 2 ? parts[1] : "";
            operation = kind switch { "music" => "Last.fm search", "game" => "IGDB search", _ => "TMDB search" };
            InlineArticle[] results = [];
            if (title.Length >= 2)
            {
                await Task.Delay(400, token);
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
                budget.CancelAfter(TimeSpan.FromSeconds(7));
                await searchSlots.WaitAsync(budget.Token);
                try
                {
                    results = kind switch
                    {
                        "music" when music != null => (await music.Search(title, budget.Token)).Select(InlineResult).ToArray(),
                        "game" when games != null => (await games.Search(title, budget.Token)).Select(InlineResult).ToArray(),
                        _ => (await movies.Search(title, kind, budget.Token)).Select(InlineResult).ToArray()
                    };
                }
                finally { searchSlots.Release(); }
            }
            operation = $"{operation}: sending results to Telegram";
            await telegram.Call("answerInlineQuery", new(InlineQueryId: queryId, Results: results, CacheTime: 30, IsPersonal: true), token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Log(ex, operation);
            try { await telegram.Call("answerInlineQuery", new(InlineQueryId: queryId, Results: [], CacheTime: 0, IsPersonal: true), token); }
            catch (Exception failed) when (failed is not OperationCanceledException || !token.IsCancellationRequested) { Log(failed); }
            catch (OperationCanceledException) { }
        }
        finally
        {
            lock (gate)
                if (searches.TryGetValue(userId, out var current) && current == request) searches.Remove(userId);
        }
    }

    private static InlineArticle InlineResult(Movie movie) => new(
        $"pick_{movie.MediaType}_{movie.Id}", movie.Title, movie.InlineDescription, movie.Poster("w185"),
        new InlineText(movie.InlineDescription, new PreviewOptions(true)),
        // Telegram only supplies an inline_message_id for chosen results with an inline keyboard.
        PreparingCard);

    private static InlineArticle InlineResult(MusicRelease release) => new(
        $"pick_lastfm_{release.Id}", release.Heading, release.Description, release.Artwork,
        new InlineText($"{release.Heading}\n{release.Description}", new PreviewOptions(true)), PreparingCard);

    private static InlineArticle InlineResult(Game game) => new(
        $"pick_game_{game.Id.ToString(CultureInfo.InvariantCulture)}", game.Heading, game.Description, game.Artwork("cover_small"),
        new InlineText($"{game.Heading}\n{game.Description}", new PreviewOptions(true)), PreparingCard);

    private static readonly InlineKeyboard PreparingCard =
        new([[new InlineButton("Preparing card…", Disabled: new DisabledButton())]]);
}
