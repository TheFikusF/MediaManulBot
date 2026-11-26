| Data | IGDB fields | What you get |
|---|---|---|
| Identity | `id`, `name`, `slug`, `url`, `alternative_names` | Title, alternate names, and IGDB page |
| Description | `summary`, `storyline` | Game synopsis and plot summary |
| Images and trailers | `cover`, `screenshots`, `artworks`, `videos` | Cover art, screenshots, artwork, and YouTube video IDs |
| Release | `first_release_date`, `release_dates`, `platforms`, `game_status` | First release date, platform- and region-specific dates, and release status |
| Companies and engine | `involved_companies`, `game_engines` | Developers, publishers, porting and supporting studios, and engines |
| Classification | `genres`, `themes`, `keywords`, `game_modes`, `player_perspectives`, `game_type` | Genre, setting, play modes, camera perspective, and whether it’s a base game, DLC, remake, etc. |
| Co-op and multiplayer | `multiplayer_modes` | Online and local player limits, campaign co-op, split-screen, LAN, and drop-in support, potentially per platform |
| Ratings and languages | `age_ratings`, `language_supports`, `game_localizations` | Age classifications, supported audio/subtitle/interface languages, and regional titles or covers |
| Related games | `franchises`, `collections`, `similar_games`, `dlcs`, `expansions`, `ports`, `remakes`, `remasters` | Series, recommendations, add-ons, and alternate releases |
| External links | `websites`, `external_games` | Official sites, store links, and external catalog IDs where available |
| Time to beat | `/v4/game_time_to_beats` | `hastily`, `normally`, and `completely` in **seconds**, plus submission `count` |