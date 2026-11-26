using System.Net;

sealed record CoverCard(string? Artwork, string Caption, string Heading, string[] Tags,
    (string Label, string? Value)[] Details, string? Overview, (string Label, string Url)[] Links, IReadOnlyList<CardRating>? Ratings = null,
        (string Label, string Value)? FinalDetail = null, CoverCard.MovieLayout? Movie = null)
{
    public sealed record MovieLayout(string DetailBodyHtml, string CastHtml);

    public RichContent RichMessage(string? fileId)
    {
        var mediaId = Movie == null ? "cover" : "poster";
        var cover = fileId == null ? "" : $"<img src=\"tg://photo?id={mediaId}\"/>";
        var tags = string.Join(" ", Tags.Where(tag => !string.IsNullOrWhiteSpace(tag)).Take(16).Select(MovieCard.Tag));
        static string Detail(string label, string value) => $"<p><b>{Encode(label, 32)}:</b> {Encode(value, 250)}</p>";
        var body = string.Concat(Details.Where(detail => !string.IsNullOrWhiteSpace(detail.Value))
            .Select(detail => Detail(detail.Label, detail.Value!)));
        if (!string.IsNullOrWhiteSpace(Overview)) body += $"<blockquote><p>{Encode(Overview, 1500)}</p></blockquote>";
        if (FinalDetail is { } final) body += Detail(final.Label, final.Value);
        if (Movie is { } movie) body = movie.DetailBodyHtml;
        var details = body.Length == 0 ? "" : $"<details><summary>Details</summary>{body}</details>";
        var links = string.Join(" · ", Links.Select(link =>
            $"<tg-button type=\"url\" url=\"{WebUtility.HtmlEncode(link.Url)}\">{Encode(link.Label, 32)}</tg-button>"));
        var scores = Ratings == null ? "" : $"<p>{MovieCard.RichScores(Ratings)}</p>";
        var html = $"{cover}<h1>{Encode(Heading, 250)}</h1>{scores}" + (tags.Length == 0 ? "" : $"<p>{tags}</p>") +
            $"<hr/>{details}{Movie?.CastHtml}<p>{links}</p>";
        return new RichContent(html, fileId == null ? null : [new RichMedia(mediaId, new PhotoMedia(fileId))]);
    }

    public static string FormatTitle(string title, string? year, string? creator) => title +
        (string.IsNullOrWhiteSpace(year) ? "" : $" ({year})") +
        (string.IsNullOrWhiteSpace(creator) ? "" : $" by {creator}");

    public static string? FindLink(IEnumerable<string?> urls, string host) => urls.FirstOrDefault(url =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
        uri.IsDefaultPort && uri.UserInfo.Length == 0 && uri.Host.Equals(host, StringComparison.OrdinalIgnoreCase));

    public static string CaptionLinks(IEnumerable<(string Label, string Url)> links) => string.Join(" · ", links.Select(link =>
        $"<a href=\"{WebUtility.HtmlEncode(link.Url)}\">{Encode(link.Label, 32)}</a>"));

    private static string Encode(string value, int limit) => WebUtility.HtmlEncode(value.Length <= limit ? value :
        value[..(char.IsHighSurrogate(value[limit - 1]) ? limit - 1 : limit)] + "…");
}
