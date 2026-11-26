using System.Net.Http.Json;
using System.Text.Json;


sealed class Telegram(HttpClient http)
{
    public async Task<JsonElement> Call(string method, BotRequest payload, CancellationToken ct)
    {
        using var response = await http.PostAsJsonAsync(method, payload, ApiJson.Default.BotRequest, ct);
        var json = await response.Content.ReadFromJsonAsync(ApiJson.Default.JsonElement, ct);
        if (json.GetProperty("ok").GetBoolean()) return json.GetProperty("result");
        var retry = json.TryGetProperty("parameters", out var parameters) && parameters.TryGetProperty("retry_after", out var seconds)
            ? seconds.GetInt32() : 0;
        var detail = json.TryGetProperty("description", out var description) && description.ValueKind == JsonValueKind.String
            ? description.GetString()?.ReplaceLineEndings(" ") : null;
        throw new TelegramException(method, (int)response.StatusCode, retry, detail);
    }
}

sealed class TelegramException(string method, int status, int retryAfter, string? detail)
    : Exception($"Telegram {method} failed (HTTP {status}){(string.IsNullOrEmpty(detail) ? "." : $": {detail}")}")
{
    public int Status => status;
    public int RetryAfter => retryAfter;
}
