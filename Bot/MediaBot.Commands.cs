using System.Text.Json;

sealed partial class MediaBot
{
    private async Task HandleMessage(JsonElement message, CancellationToken ct)
    {
        try
        {
            if (!IsAllowed(message)) return;
            var chat = message.GetProperty("chat");
            if (chat.GetProperty("type").GetString() is not ("private" or "group" or "supergroup") ||
                !message.TryGetProperty("text", out var text)) return;
            var parts = (text.GetString() ?? "").Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length == 0) return;
            var address = parts[0].Split('@', 2);
            if (address.Length == 2 && !address[1].Equals(username, StringComparison.OrdinalIgnoreCase)) return;
            var command = address[0].ToLowerInvariant();
            var chatId = chat.GetProperty("id");
            if (command == "/help")
            {
                var examples = new List<string> { $"@{username} Sicario — movies and TV", $"@{username} movie Arrival — movies only",
                    $"@{username} tv Severance — TV only" };
                if (music != null) examples.Add($"@{username} music Meshuggah — albums by title or artist");
                if (games != null) examples.Add($"@{username} game Doom — games by title");
                await telegram.Call("sendMessage", new(ChatId: chatId,
                    Text: "Search in any chat, or use /start to choose a category. Enter at least two characters after the category prefix, then pick a result to share its card.\n\n" +
                        string.Join("\n", examples) + "\n\n/credits — data sources"), ct);
                return;
            }
            if (command == "/credits")
            {
                var sources = new List<string> { "• TMDB — movie and TV data and artwork",
                    "• MDBList — additional movie and TV ratings when configured" };
                if (music != null) sources.Add("• Last.fm — album data, artwork, tags, and listening statistics");
                if (games != null)
                {
                    sources.Add("• IGDB — game data, artwork, ratings, and time-to-beat estimates");
                    sources.Add("• Steam — user review summaries for games with a Steam listing");
                }
                await telegram.Call("sendMessage", new(ChatId: chatId,
                    Text: "MediaManulBot — data sources\n\n" + string.Join("\n", sources) +
                        "\n\nThis product uses the TMDB API but is not endorsed or certified by TMDB."), ct);
                return;
            }
            if (command != "/start") return;
            List<InlineButton[]> rows = [[new InlineButton("Search movies", SwitchInlineQuery: "movie "),
                new InlineButton("Search TV shows", SwitchInlineQuery: "tv ")]];
            var extra = new List<InlineButton>();
            if (music != null) extra.Add(new InlineButton("Search music", SwitchInlineQuery: "music "));
            if (games != null) extra.Add(new InlineButton("Search games", SwitchInlineQuery: "game "));
            if (extra.Count > 0) rows.Add(extra.ToArray());
            await telegram.Call("sendMessage", new(ChatId: chatId,
                Text: $"Choose a category, or type @{username} followed by a movie or TV title in any chat." +
                    (music == null ? "" : " Use the music prefix for an album title or artist.") +
                    (games == null ? "" : " Use the game prefix for a video game title."),
                ReplyMarkup: new InlineKeyboard(rows.ToArray())), ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { Log(ex); }
    }

    private async Task HandleCallback(JsonElement callback, CancellationToken ct)
    {
        if (!callback.TryGetProperty("data", out var data) || data.GetString() != MovieCard.TagCallbackData) return;
        try
        {
            await telegram.Call("answerCallbackQuery", new(CallbackQueryId: callback.GetProperty("id").GetString(), CacheTime: IsAllowed(callback) ? 60 : 0), ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { Log(ex); }
    }
}
