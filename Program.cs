using System.Globalization;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Caching.Memory;

var fileSettings = new Dictionary<string, string>(StringComparer.Ordinal);
try
{
    foreach (var rawLine in File.ReadLines(".env"))
    {
        var line = rawLine.Trim();
        if (line.Length == 0 || line[0] == '#') continue;
        var separator = line.IndexOf('=');
        if (separator <= 0) continue;
        var key = line[..separator].Trim();
        var value = line[(separator + 1)..].Trim();
        if (value.Length >= 2 && (value[0] is '\'' or '"') && value[^1] == value[0])
            value = value[1..^1];
        fileSettings[key] = value;
    }
}
catch (FileNotFoundException) { }
catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
{
    Console.Error.WriteLine("Could not read .env. Check its permissions and try again.");
    return 1;
}

string? Setting(string key) => Environment.GetEnvironmentVariable(key) ?? fileSettings.GetValueOrDefault(key);
var telegramToken = Setting("TELEGRAM_BOT_TOKEN");
var tmdbToken = Setting("TMDB_READ_ACCESS_TOKEN");
if (string.IsNullOrWhiteSpace(telegramToken) || string.IsNullOrWhiteSpace(tmdbToken))
{
    Console.Error.WriteLine("Set TELEGRAM_BOT_TOKEN and TMDB_READ_ACCESS_TOKEN in .env or the environment before running.");
    return 1;
}

var whitelist = new HashSet<long>();
try
{
    foreach (var (line, index) in File.ReadLines("whitelist.txt").Select((line, index) => (line, index)))
    {
        var value = line.Split('#', 2)[0].Trim();
        if (value.Length == 0) continue;
        if (!long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
        {
            Console.Error.WriteLine($"Invalid Telegram user ID on whitelist.txt line {index + 1}.");
            return 1;
        }
        whitelist.Add(id);
    }
}
catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
{
    Console.Error.WriteLine("Could not read whitelist.txt; refusing to run without it.");
    return 1;
}
if (whitelist.Count == 0) Console.Error.WriteLine("whitelist.txt is empty; all users will be denied.");

using var stop = new CancellationTokenSource();
using var terminate = OperatingSystem.IsLinux() ? PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
{
    context.Cancel = true;
    stop.Cancel();
}) : null;
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
using var telegramHttp = new HttpClient { BaseAddress = new($"https://api.telegram.org/bot{telegramToken.Trim()}/"), Timeout = TimeSpan.FromSeconds(35) };
using var tmdbHttp = new HttpClient { BaseAddress = new("https://api.themoviedb.org/3/"), Timeout = TimeSpan.FromSeconds(5) };
tmdbHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tmdbToken.Trim());
using var mdbListHttp = new HttpClient { BaseAddress = new("https://api.mdblist.com/"), Timeout = TimeSpan.FromSeconds(2) };
using var musicHttp = new HttpClient { BaseAddress = new("https://ws.audioscrobbler.com/2.0/"), Timeout = TimeSpan.FromSeconds(5) };
using var cache = new MemoryCache(new MemoryCacheOptions());
var lastFmKey = Setting("LASTFM_API_KEY")?.Trim();
var music = string.IsNullOrEmpty(lastFmKey) ? null : new Music(musicHttp, lastFmKey, cache);
using var igdbHttp = new HttpClient { BaseAddress = new("https://api.igdb.com/v4/"), Timeout = TimeSpan.FromSeconds(5) };
using var steamHttp = new HttpClient { BaseAddress = new("https://api.steampowered.com/"), Timeout = TimeSpan.FromSeconds(2) };
var twitchClientId = Setting("TWITCH_CLIENT_ID")?.Trim();
var twitchClientSecret = Setting("TWITCH_CLIENT_SECRET")?.Trim();
using var games = !string.IsNullOrEmpty(twitchClientId) && !string.IsNullOrEmpty(twitchClientSecret)
    ? new Games(igdbHttp, steamHttp, twitchClientId, twitchClientSecret, cache) : null;
var telegram = new Telegram(telegramHttp);
var movies = new Movies(tmdbHttp, mdbListHttp, Setting("MDBLIST_API_KEY")?.Trim(), cache);
try
{
    var me = await telegram.Call("getMe", new(), stop.Token);
    var username = me.GetProperty("username").GetString()!;
    if (!me.TryGetProperty("supports_inline_queries", out var inline) || !inline.GetBoolean())
    {
        Console.Error.WriteLine("Enable inline mode for this bot in @BotFather with /setinline.");
        return 1;
    }
    await telegram.Call("setMySettings", new(InlineFeedbackShareDenominator: 1), stop.Token);
    musicHttp.DefaultRequestHeaders.UserAgent.ParseAdd($"MediaManulBot/1.0 (+https://t.me/{username})");
    Console.WriteLine($"@{username} is listening for movie and TV{(music == null ? "" : ", music")}{(games == null ? "" : ", games")} searches (cards are filled in after selection).");
    await new MediaBot(telegram, movies, music, games, username, cache, Setting("TELEGRAM_POSTER_CHAT_ID")?.Trim(), whitelist).Run(stop.Token);
}
catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
catch (Exception ex)
{
    Console.Error.WriteLine(ex is TelegramException ? ex.Message : $"Bot stopped ({ex.GetType().Name}).");
    return 1;
}
return 0;
