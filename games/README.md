# Game manifests

One file per game, `games/<id>.json`, checked against `game.schema.json`. The file name is the wire id.

Who reads them:

- **Desktop**: embedded into Kaption.exe at build time (`GI-Subtitles.csproj`). `Services/Games/GameRegistry`
  builds the per-game profiles (detection, regions, pacing, vision), the game pickers, the dialogue strategy and the
  colours from them. `beta` and `live` games appear; `planned` and `withdrawn` don't.
- **The website and its server** (kaption.one; their code is not in this repository) read the same files for the
  supported-games page, the site's game pages and tools, and the vote for the next game (`candidates.json`). The
  keys under `site` are theirs.

After a change, build the app and run the desktop tests (`dotnet test GI-Test/GI-Test.csproj -c Debug`):
`GameRegistryTests` and `GameProfileGoldenTests` load the embedded manifests the way the app does.

Rules that keep the live games working: `id`, `gameId`, `site.hub`, `site.guideKey` and the guide paths never
change once a game ships. `id` is always `gameId` lower-cased. A key left out of `desktop.vision` or
`desktop.pacing` keeps the app's default. A candidate becomes a game by moving to `games/<key>.json` with the same
key as its id, which keeps its votes.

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
whole hours, the default first), `dailyHour` and `weeklyDay` (0 Sunday to 6 Saturday), both in server time. The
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

The old `desktop.answer` rectangle (fractions of the 16:9 band) is still required and read by nothing; it goes once
the answers card ships.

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
