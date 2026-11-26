using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;

sealed partial class MediaBot
{
    private readonly SemaphoreSlim uploadSlots = new(4);

    private async Task HandleChosen(JsonElement chosen, CancellationToken ct)
    {
        try
        {
            if (!IsAllowed(chosen) || !chosen.TryGetProperty("inline_message_id", out var messageId) ||
                chosen.GetProperty("result_id").GetString() is not { } resultId)
                return;
            var parts = resultId.Split('_', 3);
            if (music != null && parts is ["pick", "lastfm", var releaseId] && releaseId.Length == 32 && releaseId.All(char.IsAsciiHexDigit))
            {
                var queryParts = (chosen.GetProperty("query").GetString() ?? "").Trim().Split(' ', 2, StringSplitOptions.TrimEntries);
                var query = queryParts.Length == 2 && MusicPrefixes.Contains(queryParts[0]) ? queryParts[1] : "";
                await FillCoverCard(messageId.GetString(), "album", async token =>
                {
                    var release = await music.Get(releaseId, query, token);
                    return release.ToCard();
                }, ct);
                return;
            }
            if (games != null && parts is ["pick", "game", var gameId] &&
                int.TryParse(gameId, NumberStyles.None, CultureInfo.InvariantCulture, out var igdbId) && igdbId > 0)
            {
                await FillCoverCard(messageId.GetString(), "game", async token =>
                {
                    var game = await games.Get(igdbId, token);
                    return game.ToCard();
                }, ct);
                return;
            }
            if (parts is not ["pick", ("movie" or "tv") and var kind, var rawId] ||
                !int.TryParse(rawId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
                return;

            var inline_message_id = messageId.GetString();
            var replyMarkup = new InlineKeyboard([]);
            MovieCard card;
            try { card = await movies.Get(kind, id, ct); }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or JsonException or OperationCanceledException)
            {
                Log(ex);
                await telegram.Call("editMessageText", new(InlineMessageId: inline_message_id, Text: "Could not load this title. Please search again.", ReplyMarkup: replyMarkup), ct);
                return;
            }

            var poster = card.Movie.Poster("w500");
            var posterTask = GetImageFile(poster, ct);
            var personIdsTask = movies.GetPersonImdbIds(card, ct);
            await Task.WhenAll(posterTask, personIdsTask);
            var posterFileId = await posterTask;
            card = card with { PersonImdbIds = await personIdsTask };
            await RenderCoverCard(inline_message_id, card.ToCard(), posterFileId, replyMarkup, null, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { Log(ex); }
    }

    private async Task FillCoverCard(string? messageId, string label,
        Func<CancellationToken, Task<CoverCard>> load, CancellationToken ct)
    {
        var replyMarkup = new InlineKeyboard([]);
        CoverCard card;
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(TimeSpan.FromSeconds(7));
            card = await load(budget.Token);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or JsonException or OperationCanceledException)
        {
            Log(ex, $"Loading {label} card");
            await telegram.Call("editMessageText", new(InlineMessageId: messageId, Text: $"Could not load this {label}. Please search again.", ReplyMarkup: replyMarkup), ct);
            return;
        }

        var fileId = await GetImageFile(card.Artwork, ct);
        await RenderCoverCard(messageId, card, fileId, replyMarkup, label, ct);
    }

    private async Task RenderCoverCard(string? messageId, CoverCard card, string? fileId,
        InlineKeyboard replyMarkup, string? label, CancellationToken ct)
    {
        try
        {
            await telegram.Call("editMessageText", new(InlineMessageId: messageId, RichMessage: card.RichMessage(fileId), ReplyMarkup: replyMarkup), ct);
            return;
        }
        catch (TelegramException ex) when (ex.Status == 400) { Log(ex, label == null ? "Request" : $"Rendering {label} rich card"); }

        if ((fileId ?? card.Artwork) is { } image)
        {
            try
            {
                await telegram.Call("editMessageMedia", new(InlineMessageId: messageId,
                    Media: new PhotoMedia(image, card.Caption, "HTML"), ReplyMarkup: replyMarkup), ct);
                return;
            }
            catch (TelegramException ex) when (ex.Status == 400) { Log(ex, label == null ? "Request" : $"Rendering {label} photo fallback"); }
        }
        await telegram.Call("editMessageText", new(InlineMessageId: messageId, Text: card.Caption,
            ParseMode: "HTML", ReplyMarkup: replyMarkup), ct);
    }

    private async Task<string?> GetImageFile(string? photo, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(posterChat) || photo == null) return null;
        if (cache.TryGetValue<string>(photo, out var cached)) return cached;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            var chatId = long.TryParse(posterChat, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id)
                ? JsonSerializer.SerializeToElement(id, ApiJson.Default.Int64)
                : JsonSerializer.SerializeToElement(posterChat, ApiJson.Default.String);
            await uploadSlots.WaitAsync(budget.Token);
            try
            {
                if (cache.TryGetValue<string>(photo, out cached)) return cached;
                var sent = await telegram.Call("sendPhoto", new(ChatId: chatId, Photo: photo, DisableNotification: true), budget.Token);
                var fileId = sent.GetProperty("photo").EnumerateArray().Last().GetProperty("file_id").GetString();
                return cache.Set(photo, fileId, TimeSpan.FromDays(1));
            }
            finally { uploadSlots.Release(); }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is TelegramException or HttpRequestException or JsonException or OperationCanceledException)
        {
            Log(ex);
            return null;
        }
    }
}
