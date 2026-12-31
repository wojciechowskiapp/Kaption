# Game manifests

One file per dialogue game, `games/<id>.json`, checked against `game.schema.json`. The file name is the wire id.

## Manual item lookups

The [Path of Exile glossary](../GI-Subtitles/Resources/QuickTranslate/poe.json) is shared by the two games in the series.
These lookups run only when the player presses [Quick translate](../docs/CONFIG.md#quick-translate-ctrlq).
They leave the selected dialogue game and its packs alone.

A game can also have whole descriptions, such as skill gems, in `TextMap.<game id>.json` (English to Polish). The public copy
of the source does not include these files. They hold the game's own text, and the app works without them.

Files in `GI-Subtitles/Resources/QuickTranslate/` are embedded separately. Each `games` entry pairs a stable ID with the
exact foreground window title. The executable must also match a name in `processNames`. Each `terms` entry
pairs a whole English modifier with its Polish explanation. Use one `#` for each number on both sides, in the
same order. Keep signs, units and conditions explicit. These profiles stay outside the dialogue catalogue.

## Bring a game to Kaption

Kaption has two halves. This repository is the client: it reads a game's manifest, reads the screen, finds the line and
shows the subtitle, and nothing in it is tied to one game. A server signs the player in and delivers the subtitle
packs, and for three of today's games the game's text too. Kaption's own server serves Polish for five games today.
A new dialogue game needs both halves.

### On the client: the manifest

1. **Copy the manifest of the game whose dialogue looks most like yours.** `genshin.json` or `starrail.json` if the
   speaker's name is in an accent colour, `zzz.json` or `endfield.json` if the name is a plain narrow row above the
   line, `wuwa.json` if the name tops a centred column of text. Save it as `games/<id>.json` and set `id` (lower case),
   `gameId` (the same word, any case: `id` is always `gameId` lower-cased), `name`, `shortName`, `publisher`, `order`
   (after the last game) and `"status": "beta"`.
2. **Say how to find the game:** `detect.processNames` (the process name without `.exe`) and `detect.windowTitles`.
   An executable name that many games share, such as Unreal's `Client-Win64-Shipping`, also needs
   `"requireTitle": true`.
3. **Measure the dialogue box.** Take screenshots of the game in a 16:9 window (1920x1080 borderless is easiest) on
   lines with a speaker name and on the longest lines you can find. `desktop.dialogue` is the box round the name and
   every row, with a margin, in fractions of the window: `x` is its left edge divided by the width, `y` its top divided
   by the height, `w` and `h` its size divided the same way. `text` inside it is the tight box round the letters of
   all the lines you measured. Note what you measured in `desktop.notes`.
4. **Pick the speaker rule:** `desktop.vision.classifier` can be `geometry`, `speaker-row`, `inline-speaker` or `centred-row`. Omit it
   to use the accent colour (`game.schema.json` says what each one expects). A game that shows its speaker in none of these ways needs a
   new classifier in `GI-Subtitles/Services/OCR/Classification/`.
5. **Name the game in the app:** add `Game_<gameId>` to `GI-Subtitles/Resources/Strings.en-US.xaml` and
   `Strings.pl-PL.xaml`; a test checks both.
6. **Make it your game's alone.** A copied manifest brings keys that were set for the game you copied:
   - Delete what was not measured for yours: `desktop.sample` (setup's preview line), `desktop.answers`,
     `desktop.assist`, `desktop.staminaScreen`, `stamina` and `resets`. Publishing a pack does not bring
     `desktop.sample` back: once your game's first pack is out, add one real line (`speaker` and `en` as the game shows
     them, `pl` from the pack, `source` for where you took them), which a `live` game must have.
   - Set `desktop.upstreamTextMap` to `"none"`. A copy of `genshin.json` or `starrail.json` keeps that game's value,
     and the client would download that game's text into your game's folder; with `none` the text comes from the
     server (below).
   - A copy of `genshin.json` brings five more. Set `desktop.displayModeTip` to `false`: `true` holds the first start
     until the player acknowledges a tip to play borderless or windowed, which only Genshin Impact asks for. Delete
     `desktop.vision.dialogueEvidence` (a line shows only when the game's dialogue data vouches for it) and
     `desktop.vision.fadedReadFilter` (a barely lit read counts as a line fading out): both filters are Genshin
     Impact's alone so far, and left out they stay off. Delete `desktop.vision.typingWatch` too: it is measured on
     Genshin Impact's typed lines only. Delete `desktop.endgameTeams`: it adds an Endgame teams button
     that reads the site's endgame guides for the game, which only Genshin Impact has.
   - Point `source` at your game's text (below), give `look.accent` your game's colour, and leave `site` out: it is
     optional, and its names, such as `site.hub` and `site.guessName`, must not repeat another game's. Keep `news` and
     `translation` in their copied shape; they are for Kaption's server, and we fill them in with you.
7. **Build and try it.** `dotnet build GI-Subtitles.sln -c Release`, then `dotnet test GI-Test/GI-Test.csproj -c Debug`
   (`GameRegistryTests`, `GameProfileGoldenTests` and `GameIdNamespaceTests` load the manifests the way the app does).
   Start the build, sign in, pick your game and open it: the Game and subtitles page should find its window and place
   the dialogue frame where you measured it, and Ctrl+Shift+D shows the frame over the game. Starting translation
   stops at "No subtitles loaded": the pack is the server's half.

In your request, say which keys you were unsure of.

### On the server: the game's text and the pack

Matching needs the game's dialogue in the language players read it in, as one JSON object from line id to line
(`TextMapEN.json` in `%APPDATA%\Kaption\<Game>\`), and the translation is a pack with the same ids: a line gets a
subtitle when both have it, so a trial can start with one quest. Kaption
never reads a game's files, so the text has to exist outside the game: Genshin Impact and Honkai: Star Rail use
Dimbreath's public game data, which the client downloads itself (`GameDataUpdateService`, which knows those two
sources only); the other three games get theirs in a bundle from Kaption's server. Record where your game's text comes
from in the manifest's `source` (for a public repository: its host, repository and branch). The packs come from the
server the client signs in to, encrypted for each PC, so a new game is served one of two ways:

- **With us.** You bring the manifest and say where the game's text comes from; we try the game with you and, if it
  works, Kaption's server serves its pack. Open a
  [feature request](https://github.com/wojciechowskiapp/Kaption/issues/new?template=feature.yml) with the manifest,
  two or three screenshots of its dialogue and the text's source, or come to the
  [Discord](https://discord.gg/zUAbXEZktw). We can't promise a date, or that every game fits.
- **From your own server.** A fork sets `ApiUrl` ([CONFIG](../docs/CONFIG.md)) and answers the calls the client makes,
  all in `GI-Subtitles/Services/Network/KaptionApiClient.cs`: the activation at sign-in and the hourly check (the client
  starts translating only for a signed-in player), the per-PC secret the packs are encrypted with, the pack list and
  the downloads. That server is not in this repository.

## Who reads the manifests

- **Desktop**: embedded into Kaption.exe at build time (`GI-Subtitles.csproj`). `Services/Games/GameRegistry`
  builds the per-game profiles (detection, regions, pacing, vision), the game pickers, the dialogue strategy and the
  colours from them. `beta` and `live` games appear; `planned` and `withdrawn` don't.
- **The website and its server** (kaption.one; their code is not in this repository) read the same files for the
  supported-games page, the site's game pages and tools, and the vote for the next game (`candidates.json`). The
  keys under `site` are theirs.

After a change, build the app and run the desktop tests (`dotnet test GI-Test/GI-Test.csproj -c Debug`):
`GameRegistryTests` and `GameProfileGoldenTests` load the embedded manifests the way the app does.

## The keys

Rules that keep the live games working: `id`, `gameId`, `site.hub`, `site.guideKey` and the guide paths never
change once a game ships. `id` is always `gameId` lower-cased. A key left out of `desktop.vision` or
`desktop.pacing` keeps the app's default. A candidate becomes a game by moving to `games/<key>.json` with the same
key as its id, which keeps its votes. While it is `planned` it also needs the candidate's `pitch`: without one the game
leaves the vote and the public catalogue.

`site.guessName` (optional) is the daily guessing game's own name on the site: Gendle, Stardle, Zendle, Wuwdle. It
titles the game's guess hub ("Gendle – daily Genshin Impact character guessing game") and starts every shared result
("Gendle #12"). One capitalised word, unique across games; without it the hub keeps its plain title.

`site.guessArt` (optional) says what the game's full art shows: `figure` (the default) is a standing figure, which
gives the guessing game Silhouette and Zoom; `scene` (Arknights: Endfield) is a figure in a scene with no cut-out, so
the game gets no Silhouette mode.

`desktop.sample` (required for a `live` game; a `beta` game adds it once its first pack is out) is the line setup's step 2 shows while the game is not on
screen yet: the speaker and the English line as the game shows them, the published pack's Polish for that line, and
`source`, where the pair was taken from (a recorded frame, the site's showcase feed, a launch picture). It is never
written for the purpose. The app draws it in a 208x117 preview, the English on a dark band at about the Polish line's
size, so pick a short line: the English must fit two rows (up to 70 characters; a test checks the real fit), the
Polish up to 90.

`stamina` (optional) is the game's stamina and how it refills: its English name, `max` (where natural refilling stops),
`regenSeconds` per point, `hold` (the most a player can hold through refills, where the data says) and `reserve` (a
second pool that fills only while the first is full). The site's stamina timers read it; a game without it gets no
timer. Every value is checked against the game data and `checked` says in which version and where (`version`,
`ref`): change the numbers only together with that line.

`resets` (optional) is when the game's day and week turn over: `servers` (id, English name, fixed `utcOffset` in
whole hours, and `uidPrefixes`, what a UID on it starts with; the default first), `dailyHour` and `weeklyDay` (0 Sunday to 6 Saturday), both in server time. The
desktop's Today card and its "once per game day" read it, and so does the site's today page. Nothing else may
hard-code a reset. `checked` names the publisher's own page (`at`, `ref`) and says what could not be confirmed.
A game whose reset is not confirmed on its publisher's pages leaves the block out: it then shows no reset countdown
and counts local days (Wuthering Waves today).

`desktop.assist` (optional) is what else the desktop may read off the game's screen for a player who switched a
reader on (the in-game helper, `GI-Subtitles/Services/Assist`). A game without the block gets nothing.

- `checked` is the record: the game version, the window shapes measured (`aspects`, like `"16:9"`) and the source.
  A window of a shape that is not listed gets no fixed place. That is the refusal rule, as data.
- `canvas` is the size the game draws its interface for and how it scales (`min`, `height` or `width`). Measure
  the rule for each game; it is required as soon as anything has a fixed place. Wuthering Waves draws for
  1920x1080 and scales by `min`, and pins HUD pieces to the window's own edges, so on a 21:9 window they sit
  outside the centred 16:9 band. That is why a place here is "this far from that corner" and never a fraction.
- `screens` maps a screen id to one or two anchors: a template (`GI-Subtitles/Assets/Assist/<game>/<template>.png`,
  exactly `w` x `h`, at most 64x64), the `edge` it is measured from (`topLeft` … `bottomRight`, `center`), `x` and
  `y` in canvas pixels from that point to the box's top-left corner (negative: left of it, above it), and a
  `threshold`. Pick pictures that do not change with the input device: a controller player sees other button
  glyphs than a keyboard player.
- `readers` maps a reader id to its `kind` (`fraction`, `count`, `names`, `packText`, `panel`, `table`) and how it is
  located: `"locate": "box"` with a `screen` and a `box`, or `"locate": "search"` with a `spec` naming the desktop
  block that describes the search. A fraction names its `cap` (`"stamina.max"`), names their `vocabulary`. A
  reader the desktop build has no code for stays off. Each reader id needs its words in both Strings dictionaries
  (`Assist_Reader_<id>_Title`, `Assist_Reader_<id>_Body`: one sentence saying exactly what is read); a test checks.

A `table` is a paged list at a fixed place (`locate: box`), described by its `table` block: every place in it is in
canvas pixels from the box's own top-left corner. `rows` (how many a page holds, the first one's top, their height),
the `name` and `time` columns, the `page` cell and, when the list has one, the `filter` cell. A row's rank is the
colour most of its name's ink has (`ranks`: hue as OpenCV counts it, 0 to 179, and saturation; `minShare`;
`inkContrast` says how far from the cell's background a pixel must be to be ink). Its time is recognised and must
be the declared `format` digit for digit. Its name is never read. **The page number must be on screen** (`page.format`:
`n` or `n/m`): a page skipped by a fast flip leaves no other trace, so a list without one gets no number. The
`filter` cell is compared as a picture, never read: when it changes, the pages read so far are dropped. `pulls`
says what the rows are counted for: the `top` rank the count stops at, the `next` rank, and what no real history
holds (`topRunMax`, `nextRunMax`: the pull on which that rank is certain; `groupSizes`: how many rows one pull adds).
A reader marked `experimental` is not listed on the in-game helper's card. **No listed game has a table reader yet**
(a test says so): the block goes into a game's manifest only with its history screen captured and measured.
`GI-Test/Fixtures/games/table-reader.json` is a fictional game's block for the tests; it lives outside this
folder, which has no subfolders, and is not embedded in the app.

The one reader today is `stamina`: `fraction`, located by `search` with `spec: "staminaScreen"`. It finds its own
icon in the top band (`desktop.staminaScreen`), so it is not bound to `checked.aspects`; where the icon is not
found nothing is read. A `desktop.staminaScreen` without that reader fails validation, because the screen watch
runs only what `desktop.assist.readers` lists.

`desktop.answers` (optional) is where the game draws the player's dialogue choices, so the desktop can translate
them with no setup (`GI-Subtitles/Services/Answers`). A game without the block gets no answers, and so does a window
whose shape is not in `checked.aspects`: the same refusal rule as `desktop.assist`, whose `canvas`, box and `checked`
shapes it reuses.

- `box` is the area every measured option stack lies in, plus margin, from a window `edge` in `canvas` pixels. Games
  pin the menu to a corner, so on a 21:9 window it sits outside the centred 16:9 band (Wuthering Waves: bottom-right,
  option text about 640 to 245 canvas px left of the right edge). It must lie inside its canvas; the validator
  checks that.
- `optionRoles` are the dialogue graph's roles (`rt` in the bundle) that mark a player's option, compared exactly
  (`WUWA_OPTION`, not `OPTION_MENU`). Leave it out when the game's data marks no options; rows then match only exact
  pack lines.
- `ink.level` is the brightness a letter's stroke is above while the option panel stays below it; `ink.lineHeight`
  is one line of option text from the tallest letter to a descender (not the distance between lines), in canvas px.
- `pillPad` is the distance from the top of an option's detected text box up to the top of its panel.
- `checked` is the record: version, window shapes and where the measurement is. Add a shape only after its menu was
  seen inside the box on real frames.

`desktop.study` (optional) says that the game's conversations can become a lesson on Kaption Learn
(`GI-Subtitles/Services/Study`). Add it after a try on the game's real screen; without it nothing is collected.
When you copy another game's manifest for a new game, delete its `desktop.study` block until that try.
`playerRole` is the dialogue graph's role of the player's own replies, when somebody checked it. It is apart from
`desktop.answers.optionRoles`, which switches on translating the choices on screen. `noticeLines` (150 when left out)
is how many lines a session needs before the app itself mentions the lesson.

`desktop.questGuides` (optional) says the site has quest guides for the game: Start offers them, and the quest search
reads `/data/quests/<id>.json`. It needs `site.hub`.

When the executable name is generic (Unreal's `Client-Win64-Shipping` is shared by many games), set
`"detect": { …, "requireTitle": true }`: the app then counts a process as the game only while one of its windows
has a title from `windowTitles`. Two manifests may share an executable only if both set it.

`site.upcoming` (optional) says how a character that is not out yet appears on kaption.one, in the Discord bot and
in the character data the app downloads. Every game leaves it out today, which means `full`. The code that applies
it belongs to the site and its server, outside this repository.

| Value | Before the character is out |
|---|---|
| `full` (default) | Announced with the whole kit: skills, numbers, ranks, build, materials, guide text, videos, story lines. |
| `teaser` | Name, portrait, element, weapon type and the day only (plus rarity and the version). No video, story line, share card or guess answer. A character without a known day is not shown at all. Other characters' pages keep it in their plain teammate lists (a name and a portrait), but a team that includes it, any guide, build or role line that names it, and any video whose title names it go: a program cannot tell a line that only names it from one that says what its kit does. A released character's official skills stay whole. |
| `hide` | Not shown anywhere: no page, no search or guess entry, no Discord card, no teammate entry, no team or prose that names it, no other character's video whose title names it. |
