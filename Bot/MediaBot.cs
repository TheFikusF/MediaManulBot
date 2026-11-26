using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;

sealed partial class MediaBot(Telegram telegram, Movies movies, Music? music, Games? games, string username, IMemoryCache cache, string? posterChat, IReadOnlySet<long> whitelist)
{
    public async Task Run(CancellationToken ct)
    {
        long offset = 0;
        var pending = new HashSet<Task>();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                JsonElement batch;
                try
                {
                    batch = await telegram.Call("getUpdates", new(Offset: offset, Timeout: 25, AllowedUpdates: ["inline_query", "chosen_inline_result", "message", "callback_query"]), ct);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested &&
                    (ex is HttpRequestException or JsonException or OperationCanceledException || ex is TelegramException { Status: 429 or >= 500 }))
                {
                    Log(ex);
                    await Task.Delay(TimeSpan.FromSeconds(ex is TelegramException { RetryAfter: > 0 } limit ? limit.RetryAfter : 3), ct);
                    continue;
                }

                pending.RemoveWhere(task => task.IsCompleted);
                foreach (var update in batch.EnumerateArray())
                {
                    offset = Math.Max(offset, update.GetProperty("update_id").GetInt64() + 1);
                    if (update.TryGetProperty("inline_query", out var query)) pending.Add(HandleInline(query, ct));
                    else if (update.TryGetProperty("chosen_inline_result", out var chosen)) pending.Add(HandleChosen(chosen, ct));
                    else if (update.TryGetProperty("message", out var message)) pending.Add(HandleMessage(message, ct));
                    else if (update.TryGetProperty("callback_query", out var callback)) pending.Add(HandleCallback(callback, ct));
                }
            }
        }
        finally { await Task.WhenAll(pending); }
    }

    private bool IsAllowed(JsonElement update) => update.TryGetProperty("from", out var sender) &&
        sender.TryGetProperty("id", out var id) && id.TryGetInt64(out var userId) && whitelist.Contains(userId);

    private static void Log(Exception ex, string operation = "Request")
    {
        var detail = ex switch
        {
            TelegramException telegramError => telegramError.Message,
            LastFmException lastFmError => lastFmError.Message,
            HttpRequestException { StatusCode: { } status } => $"HTTP {(int)status} ({status})",
            HttpRequestException httpError => $"{httpError.HttpRequestError} ({httpError.InnerException?.GetType().Name ?? httpError.GetType().Name})",
            JsonException { Path: { } path } json => $"Invalid JSON at {path} (line {json.LineNumber}, byte {json.BytePositionInLine})",
            OperationCanceledException => "Request timed out or exceeded its processing budget",
            _ => $"{ex.GetType().Name}{Environment.NewLine}{ex.StackTrace}"
        };
        Console.Error.WriteLine($"{operation} failed: {detail}");
    }
}
