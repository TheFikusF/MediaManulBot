using System.Text.Json;
using System.Text.Json.Serialization;

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(BotRequest))]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(Movie))]
[JsonSerializable(typeof(MovieSearchResponse))]
[JsonSerializable(typeof(PersonExternalIds))]
[JsonSerializable(typeof(MdbListResponse))]

[JsonSerializable(typeof(TwitchToken))]
[JsonSerializable(typeof(Game[]))]
[JsonSerializable(typeof(GameTimeToBeat[]))]
[JsonSerializable(typeof(SteamReviewResponse))]
internal sealed partial class ApiJson : JsonSerializerContext;

sealed record BotRequest(long? Offset = null, int? Timeout = null, string[]? AllowedUpdates = null,
    int? InlineFeedbackShareDenominator = null, string? InlineQueryId = null, InlineArticle[]? Results = null,
    int? CacheTime = null, bool? IsPersonal = null, string? InlineMessageId = null, string? Text = null,
    string? ParseMode = null, InlineKeyboard? ReplyMarkup = null, RichContent? RichMessage = null,
    PhotoMedia? Media = null, JsonElement? ChatId = null, string? Photo = null,
    bool? DisableNotification = null, string? CallbackQueryId = null);

sealed record InlineArticle(string Id, string Title, string Description, string? ThumbnailUrl,
    InlineText InputMessageContent, InlineKeyboard ReplyMarkup)
{
    public string Type => "article";
}
sealed record InlineText(string MessageText, PreviewOptions LinkPreviewOptions);
sealed record PreviewOptions(bool IsDisabled);
sealed record InlineKeyboard([property: JsonPropertyName("inline_keyboard")] InlineButton[][] Rows);
sealed record InlineButton(string Text, DisabledButton? Disabled = null, string? SwitchInlineQuery = null);
sealed class DisabledButton;
sealed record RichContent(string Html, RichMedia[]? Media = null);
sealed record RichMedia(string Id, PhotoMedia Media);
sealed record PhotoMedia(string Media, string? Caption = null, string? ParseMode = null)
{
    public string Type => "photo";
}

sealed record MovieSearchResponse(Movie[] Results);
sealed record PersonExternalIds([property: JsonPropertyName("imdb_id")] string? ImdbId);
sealed record MdbListResponse(MdbListRating[]? Ratings);
sealed record MdbListRating(string? Source, JsonElement Value);
