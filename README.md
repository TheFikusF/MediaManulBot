# MediaManulBot

A C# / .NET 10 Telegram bot for searching and sharing movie, TV, music release, and video game cards.

## Setup

1. Create a bot with [@BotFather](https://t.me/BotFather) and enable `/setinline`. Set its placeholder to `Search movies, TV, or music`.
2. Get a [TMDB API Read Access Token](https://developer.themoviedb.org/docs/getting-started). Use the read access token, not the short API key.
3. Create or fill in the Git-ignored `.env` file in the project directory:

   ```dotenv
   TELEGRAM_BOT_TOKEN=your BotFather token
   TMDB_READ_ACCESS_TOKEN=your TMDB read access token
   # Optional: IMDb, Rotten Tomatoes critics’ and audience scores, Metacritic, and Letterboxd
   MDBLIST_API_KEY=your MDBList key
   # Optional: enable Last.fm music search
   LASTFM_API_KEY=your Last.fm API key
   # Optional: enable IGDB game search (both values are required)
   TWITCH_CLIENT_ID=your Twitch app client ID
   TWITCH_CLIENT_SECRET=your Twitch app client secret
   ```

4. If `whitelist.txt` doesn't exist, copy `whitelist.example.txt` to `whitelist.txt`. Add one numeric Telegram **user ID** per line to the Git-ignored `whitelist.txt` (not a username or group chat ID). Blank lines and `#` comments are ignored. An empty whitelist denies all users; a missing or invalid file prevents startup. Restart the bot after editing the file. The whitelist gates bot usage, not who can see cards shared in a chat.

   For local development, run `dotnet run` from the project directory. The bot reads `.env` and `whitelist.txt` from its working directory. Environment variables take precedence over `.env` values.

   Run only one instance per bot token. If this token was previously used with a webhook, remove that webhook first; this bot uses long polling.

5. To register the command menu, send `/setcommands` to [@BotFather](https://t.me/BotFather), select your bot, and paste:

   ```text
   start - Choose a search category
   help - Learn how to search and share cards
   credits - See the data sources
   ```

   Whitelisted users can run commands in private chats, groups, and supergroups. In groups, use `/help@YourBotUsername` (or the same suffix on `/start` or `/credits`) to make sure Telegram delivers the command to the right bot even with privacy mode enabled.

## Self-contained Linux service

On Linux x64, publish a Native AOT executable with the .NET 10 SDK, Clang, and the system development libraries installed:

```sh
./build.sh
```

The script uses `Properties/PublishProfiles/LinuxX64Aot.pubxml`. The executable is `bin/Release/net10.0/linux-x64/publish/MediaManulBot`. It doesn't require a separately installed .NET runtime. Keep `.env` and `whitelist.txt` in the working directory rather than in the publish directory.

Copy `MediaManulBot.service.example` to `~/.config/systemd/user/MediaManulBot.service` and replace `/absolute/path/to/media-display-bot` in both `WorkingDirectory` and `ExecStart` with your checkout path. If you keep a customized `MediaManulBot.service` in the project directory, Git ignores it. Once `.env` and `whitelist.txt` are ready, reload the user units and enable the service:

```sh
systemctl --user daemon-reload
systemctl --user enable --now MediaManulBot.service
journalctl --user -u MediaManulBot.service -f
```

## Use

- In the bot's DM, send `/start`, choose a search category, choose a chat, and type a title. An unprefixed inline query searches movies and TV. Use `movie Arrival` or `tv Severance` to limit results by type, or `music Abbey Road` / `music The Beatles` to search music releases by title or artist.
- Category prefixes are case-insensitive. Aliases: `movies`, `film`, `films`, `kino` for `movie`; `show`, `shows`, `series` for `tv`; and `album`, `albums` for `music`. `album` is an alias for music search, not an album-only filter.
- Searches wait for a 400 ms pause per user and cancel the previous request when a new query arrives. Type at least two characters. The first eight matches supply a poster thumbnail (if available), title, release year, and a short synopsis when available. Telegram clients control the result layout.
- Selecting a result sends a short placeholder and then edits that same message into a [Rich Message](https://core.telegram.org/bots/api#rich-message-formatting-options). The bot enables 100% inline selection feedback at startup so it can receive the message ID. A temporary loading button is removed when the card is ready.
- To embed the poster in the rich card, set `TELEGRAM_POSTER_CHAT_ID` in `.env` to the numeric ID of a dedicated private channel where the bot can post. Inline Rich Messages require previously uploaded files, so the bot silently posts posters to that channel after selection and caches their file IDs in memory for up to a day. Without an uploaded poster, the card still uses rich formatting, and artwork remains visible in the search picker when available.
- If Telegram rejects the rich response, the picker keeps the same thumbnail, title, year and synopsis. The bot tries to replace the placeholder with a poster and caption, then with formatted text if needed.

TMDB supplies artwork, credits, its user rating, runtime, and US age certification when available. Optional [MDBList](https://mdblist.com/) requests use the title's TMDB ID and media type for IMDb, Rotten Tomatoes critics’ and audience scores, Metacritic, and Letterboxd. `MDBLIST_API_KEY` replaces `OMDB_API_KEY`; an OMDb key does not work with MDBList. Missing scores are omitted. Search titles are sent to TMDB and only TMDB IDs and media types are sent to MDBList for ratings.

To enable music, [create a Last.fm API account](https://www.last.fm/api/account/create), set `LASTFM_API_KEY`, and restart the bot. Only the API key is needed. The bot sends the title or artist to Last.fm to find albums; it does not search individual tracks. Cards show Last.fm cover art, tags, listener counts, scrobbles, and a tracklist preview when available. The release year is shown only when Last.fm supplies a release date. Cards link to Last.fm and to searches on Spotify, YouTube Music, Deezer, and Apple Music.

To enable games, register an app in the [Twitch Developer Console](https://dev.twitch.tv/console/apps), generate a client secret, and set both Twitch values above. Restart the bot, then tap **Search games** in `/start` or type `@YourBot game Hades`. `games`, `videogame`, and `videogames` are aliases. The bot obtains a Twitch app access token and sends game searches to [IGDB](https://api-docs.igdb.com/). Game cards use the movie-style score row: a combined score out of 10 with separate IGDB community and critic badges when available. Tags cover genres, individual platforms, engines, game modes, perspectives, ESRB ratings, and DLC. The Details section shows status, themes, keywords, and multiplayer features where available, with time-to-beat estimates last. Cards link to IGDB, plus Steam, GOG, Epic Games Store, and the official site when supplied. A Steam app listing enables a review badge based on the share of positive Steam-purchaser reviews, plus the review count in Details. If there is no Steam listing, no Steam button or search fallback is shown.

This product uses the TMDB API but is not endorsed or certified by TMDB.

## License

The bot's source code is licensed under the [MIT License](LICENSE). Third-party APIs, data, and artwork remain subject to their respective terms.
