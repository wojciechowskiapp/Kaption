# Kaption desktop configuration reference

Kaption keeps its settings in `%APPDATA%\Kaption\Config.json`. The file is created on first run and is safe to edit while the app is closed. Every key has a default that matches a normal install, so the file usually holds only what you changed.

You don't need this page to use Kaption. It is here for forks that point the app at their own servers, and so support can name a specific setting. Page names below are the app's Polish ones, with the English label in brackets the first time.

## Infrastructure overrides

The keys a private fork needs to stop talking to `api.kaption.one`.

| Key | Default | What it does |
|---|---|---|
| `ApiUrl` | `https://api.kaption.one` | Backend API host: activation, the hourly licence check, the subtitle pack catalog, feedback and referrals. |
| `AppUrl` | `https://kaption.one` | Website for account pages, sign-in and "open in browser" links. |
| `UpdateFeedUrl` | `https://files.kaption.one/releases/stable/` | Velopack update feed. The app polls `releases.stable.json` under this prefix. |
| `SentryDsn` | empty in the public source | Crash-report endpoint (Sentry SDK, a Sentry or GlitchTip server). Empty means crashes are only written to the local log. The official installer carries its own value. |

Change them while the app is closed; the next start picks them up.

## Crash reporting

Off by default. The setup window asks once; afterwards the switch is in Więcej › Pomoc › Prywatność (More › Help › Privacy). Every place that asks writes the answer through `Services/Observability/CrashConsent.cs`, which stamps it with the consent text it was given to. A yes to the first text (2.7.0 and older) sends only what that text named: the error and the Windows version, no PC facts. A yes to the second text (2.8 to 2.9.2) also sends memory, cores, processor and graphics card names, the reader and its read times. A yes to the current text (version 3) adds one report per run of the app: the PC, the game, how reading went, settings and the newest warnings, no game dialogue, kept with the account for 30 days. A note the player sends carries the same report whatever this switch says, with the last lines that were not translated, for 90 days. A profile that answered an older text, or never answered, gets the privacy question once from the main window: never in the tray start, never while subtitles run, all switches off. Closing it keeps the old answer. The same window asks about usage counts, once, when that was never asked.

| Key | Default | What it does |
|---|---|---|
| `CrashReportingEnabled` | `false` | Master switch. When `false`, crashes still go to `app.log` but nothing is sent. |
| `CrashReportingConsentVersion` | absent (read as 1 when the question was answered before versions were kept) | Which consent text the answer was given to. 2 and up, with `CrashReportingPcFacts`, sends PC facts with every report; 3 and up also sends one report per run, kept with the account for 30 days (`Services/Diagnostics/PlayerReport.cs`). |
| `CrashReportingPcFacts` | `false` | The answer to consent text 2 itself, written on every answer. Older versions write only `CrashReportingEnabled`, so a box ticked there after a no here sends only what their text said. |
| `CrashReportingPromptShown` | `false` | Set once the question has been answered. |
| `CrashReportingPromptShownAtUnix` | `0` | When the answer was given, in Unix seconds. |
| `PrivacyQuestion.AskedVersion` | absent | The privacy question's version last shown (answered or closed). It comes back only when the app's question has a higher version. |
| `SentryEnvironment` | `"production"` | Channel tag on crash events, for example `"beta"` in a fork. |

## Usage counts

Off by default, with its own switch beside the crash reports in Więcej › Pomoc › Prywatność (More › Help › Privacy). Setup asks once; a profile set up before that gets the row once in the privacy question. On, Kaption counts fixed things (`Services/Usage/UsageItems.cs` is the whole list) and adds them to the hourly licence call. Counts still waiting between runs are in `usage-counts/pending.json` under the data folder. Switching it off deletes that folder at once.

| Key | Default | What it does |
|---|---|---|
| `SendUsageCounts` | `false` | "Send usage counts". When `false`, nothing is counted, kept or sent. |
| `SendUsageCountsAsked` | `false` | The question was answered or closed. It is not asked again, with one exception in the next row. |
| `SendUsageCountsAskAfterPlay` | `false` | Usage counts were left off in the first setup, so Start asks once more after a good session. Any answer clears it. |
| `AfterPlay.NoFeedbackQuestions` | `false` | "Don't ask again" on the question how the subtitles were. |
| `AfterPlay.*` (the others) | none | Written by Kaption: how many sessions of 20 lines or more there were, which question waits on Start, and when a note was last asked for. The next one comes 10 sessions and 14 days later at the earliest. |

## PC check

Kaption watches how long each read of the game's text takes (`Services/Diagnostics/PcCheck.cs`). From a median read of 0.8 s over the last 40 reads it says some lines may come late; from 1.5 s, or a quarter of reads timing out, it says subtitles cannot keep up. It needs 20 reads of the current reader and session and skips the first 3 after each reader build. The tray and the report wait until the slowness lasted two full windows (80 reads), so a loading screen says nothing. A session is remembered by the share of its judgements (half or more), not its worst moment, and only a session of 80 reads or more can be remembered as slow; a shorter one that was not fast leaves the older verdict. Before the first judged session a PC under 8.5 GB of memory, or with 4 or fewer cores and no usable graphics card, gets a mild hint. The line on Start names the reason and what helps; the tray says it at most once a run and once a week. App.log gets one reading summary line when subtitles stop, when the app closes and every 30 minutes of a long session. These keys are Kaption's own memory, not switches.

| Key | Default | What it does |
|---|---|---|
| `PcCheck.Verdict` | absent | The last measured verdict: `Fine`, `MayLag` or `CannotKeepUp`. A fast session writes `Fine` and drops the hint. |
| `PcCheck.Reason` | absent | Why: `ReadingSlow`, `Timeouts`, `MemoryShort` or `RecoveryExhausted`. It picks the line's advice. |
| `PcCheck.Dismissed` | absent | The reason whose line the player closed. The line comes back when the reason changes or after a fast session. |
| `PcCheck.LastBalloonUtc` | absent | When the tray last showed it (at most once a week; a notice the tray could not show does not count). |
| `PcCheck.LastReportUtc` | absent | When the "reading cannot keep up on this PC" report was last sent (at most once a day, only with consent text 2). |

## Auto-start (2.5)

| Key | Default | What it does |
|---|---|---|
| `AutoStartTranslation` | `true` | Start translating by itself when the game is on screen, and stop when the game closes. The switch "Tłumacz sam, gdy gra jest na ekranie" ("Translate by itself when the game is on screen") is on Napisy (Subtitles). The setup window and the "Nowość w 2.5" card on Start write the same key. |
| `AutoSwitchGame` | `true` | When another supported game is in front for about four seconds and the loaded one is not running, Kaption restarts in the tray with that game's subtitles. It ends subtitles you started by hand. Never while a dialog, the fix window, the chat or the setup is open, a download runs, or the dialogue area is set to exactly as drawn; nor with subtitles on for a game streamed from the cloud. |
| `AutoStartRequireFocus` | `true` | Only start while the game window is active. Turn it off under Napisy › Zaawansowane (Advanced) if you play in a window next to other apps. |

Auto-start checks the same things as the Start button before it starts. If you stop translating yourself, it waits until you start again.

## Look and navigation (2.5)

| Key | Default | What it does |
|---|---|---|
| `Appearance.Theme` | `"Auto"` | `"Auto"` follows the Windows app theme, `"Dark"` and `"Light"` pin one. Set it under Więcej › Aplikacja (More › App). Windows high contrast always wins. |
| `Ui.AdvancedMode` | `false` | Więcej › Pomoc › Tryb zaawansowany (More › Help › Advanced mode): opens every Zaawansowane section and shows technical details on Start and in the status bar. |
| `Ui.Intro25Seen` | `false` | Set when the "Nowość w 2.5" card on Start is dismissed with "Rozumiem" ("Got it"). New installs never see that card. |
| `Ui.IntrosSeen` | none | Written by Kaption: the first-visit cards that are done with (`"Learn"`, `"Characters"`) and `"LessonBadge"`, the "1" on Nauka (Learn). A finished first setup writes `[]`. Without the key Kaption was set up before the cards existed and counts as `["Characters"]`. |
| `Ui.WhatsNewSeen` | none | The subtitle update whose "Co nowego" ("What's new") card was dismissed on Start. |

## Build card (2.5.1)

"Karta buildu" ("Build card") is the tile in Skróty (Shortcuts) on Start and the button in the Postacie (Characters) header. It opens the build card maker on kaption.one with your UID. The first time, Kaption reads the UID from the corner of the game screen and keeps it here, so the next click opens straight away. The line under the button says which UID the page opened with. Start › Zaawansowane › Zapomnij UID ("Forget UID") clears the UID of every game, also `ShowcaseUid_Genshin` and its showcase (below).

| Key | Default | What it does |
|---|---|---|
| `BuildCard.Uid.Genshin` | none | Written by Kaption: the last UID read from the Genshin Impact screen. Once you save `ShowcaseUid_Genshin` that one is used and this key goes. |
| `BuildCard.Uid.StarRail` | none | The same for Honkai: Star Rail. |
| `BuildCard.Uid.ZZZ` | none | The same for Zenless Zone Zero. |

Only 9 or 10 digits without a leading zero count; anything else in these keys is ignored. The UID leaves your PC only in the address the browser opens (`kaption.one/pl/moj-build/?game=genshin&uid=...`, or `/my-build/` with an English interface). The log never names it, and diagnostic bundles mask it.

## Farm today (2.5.5)

"Co dziś farmić" ("What to farm today") is a card over Genshin Impact: today's talent book series and, with a UID, which of your showcase characters can level a talent with them. It shows by itself the first time Genshin is in front in a new server day (after the 04:00 reset), and on demand from the tray menu and Postacie (Characters) › Co dziś farmić. Only Genshin rotates its domains by weekday, so the other games have no card.

| Key | Default | What it does |
|---|---|---|
| `FarmCardEnabled` | `true` | Shows the card when Genshin starts. "Nie pokazuj" ("Don't show") on the card sets it to `false`; the switch under Postacie › Co dziś farmić › Ustawienia turns it back on. |
| `ShowcaseUid_Genshin` | none | The UID you saved under Postacie › Co dziś farmić › Ustawienia. Kaption reads that UID's public showcase through `api.kaption.one/api/cards/genshin/<uid>` at most once per server day. "Usuń UID i dane" ("Remove UID and data") clears it, `BuildCard.Uid.Genshin` and the cached showcase, also in the copies of a damaged Config.json kept beside it. |
| `FarmCardRegion` | none | The server you chose, for the reset hour: `"europe"`, `"america"` or `"asia"`. Without a choice the server your UID is on counts, else Europe. |
| `FarmCardLastShownDay` | none | Written by Kaption: the server day the card last showed by itself. |

The domain schedule comes from `kaption.one/data/today/genshin.json` and is kept in `%APPDATA%\Kaption\Genshin\today.json`; the showcase is kept, trimmed to names, levels and talent levels, in `showcase.json` next to it. A UID the build card read from the game screen is offered in the field but saved only when you click Save. The log never names the UID, and diagnostic bundles mask it.

## Today card

The card "Co dziś farmić" grew into a Today card for every game: once per game day, the first time the selected game is in front, Kaption shows what it knows about today. Each part is there only when it has something to say: your stamina by the timer (from the number read off the game screen, when you switched that on, always with the time it was read), this week's daily and weekly reset, banners and events that end within seven days (from `kaption.one/data/today/week.json`, the same list as the site's today page, kept in `%APPDATA%\Kaption\today-week.json` and read again at most every six hours), and for Genshin the books and characters as before. A game with nothing but reset times gets no card by itself that day. The same content is a block on the Start page, and the tray has "Dzisiaj w grze" ("Today in the game"). Reset hours and servers come from each game's data (`games/<id>.json`, `resets`); Wuthering Waves has none yet, so its card shows no reset countdown.

| Key | Default | What it does |
|---|---|---|
| `FarmCardEnabled` | `true` | The one switch for every game's card ("Nie pokazuj" on the card turns it off). |
| `FarmCardRegion` | none | The server you chose, for every game: `"europe"`, `"america"` or `"asia"`. Without a choice the server your UID is on counts (the Genshin one first). A game without that server uses its first one. |
| `TodayCard.LastShownDay.<game>` | none | Written by Kaption: the game day that game's card last showed by itself (`<game>` is `genshin`, `starrail`, `zzz`, `wuwa`). |

## Notices

Kaption sends these tray notices on its own: the new story is in Polish (once per game version), someone passed you on a guess board (once a day), stamina is nearly full (once per fill), Kaption has been updated (once per release, only on a start with Windows), the notice of the day (once per game day), a restart that waits (once per request) and a sign-in that ended while Kaption ran (once per sign-out). All but the last two have a switch of their own. All of them pass one gate: never while subtitles run, never with a game in front, only when Windows accepts a notification, one at a time, and the story notice first when two wait. A notice that is turned away stays where it already is on the Start page.

| Key | Default | What it does |
|---|---|---|
| `Notices.MaxPerDay` | `2` | The most tray notices of these kinds in one day, all kinds together (0 to 20). `0` sends none; they stay on Start. The notice that this PC was signed out counts, but comes even when the day is full. |
| `Notices.GapSeconds` | `45` | The pause between two notices, so the second does not replace the first (0 to 600). |
| `Notices.Day`, `Notices.ShownToday` | none | Written by Kaption: the day the count belongs to, and the count. |

## New subtitles while Kaption is open

Kaption looks for new subtitles for the selected game while it runs, and again 2, 5, 15 and 30 minutes after a look that got no answer (a start without internet heals the same way). It never looks, downloads or swaps while subtitles run. What it finds is used without a restart when the PC has the memory for it, otherwise at the next start.

| Key | Default | What it does |
|---|---|---|
| `SubtitleCheck.IntervalMinutes` | `180` | Minutes between two looks (30 to 1440). |

## Game codes card (2.6.0)

Start shows a small card with the selected game's active redeem codes: the newest three, each with Copy and, for the HoYoLAB games, Odbierz (Redeem), which opens the publisher's own redeem page with the code filled in; for Wuthering Waves, whose codes are typed in the game, the menu path instead. "Wszystkie kody" ("All codes") opens the game's codes page on kaption.one (`/pl/kody/<game>/` with a Polish interface, `/codes/<game>/` otherwise). The list comes from `api.kaption.one/api/app/codes?game=<id>` (public, no sign-in, nothing about you is sent): about 3 seconds after the window opens, then every 30 minutes while the window is on screen, and again when you open the window or switch game if the last read is older than that. Nothing is read while Kaption sits in the tray. After an error it waits 5, then 15, then 30 minutes (a server's `Retry-After` can make a wait longer, up to 6 hours, never shorter). A list read earlier stays on the card through failed reads for two intervals (1 hour by default) and is then hidden, so an old list never sits there for days. The card is hidden when the game has no active codes, before its codes were ever checked, and before the first read succeeds; it never says "no codes". No notices, no sounds.

| Key | Default | What it does |
|---|---|---|
| `Ui.CodesCard.Folded` | `false` | The card's header folds the list away; Kaption remembers it. |
| `Codes.FirstDelaySeconds` | `3` | Seconds after the window opens before the first read (0 to 300). |
| `Codes.RefreshMinutes` | `30` | Minutes between reads while the window is on screen (10 to 360). The server caches the list for a minute and checks the games every 15 minutes, so faster buys nothing. |
| `Codes.RetryMinutes` | `[5, 15, 30]` | Waits after the 1st, 2nd and later failed reads in a row (each 1 to 360, up to 8 steps; the last repeats). |

Every new list leaves one line in `app.log` starting `Codes:` with the server's counts (active, expired in the last 30 days, when the game was last checked). A failure is one Warn line per kind (network, rate limited, server, bad answer) until a read works again, then one Info line; with `LogLevel=DEBUG` each read also logs its time in milliseconds.

## Guess game and Start notices

Kaption's guess game lives on kaption.one (Gendle, Stardle, Zendle, Wuwdle). The app can tell you, at most once a day, when someone passes you in this month's ranked leaderboard. It reads your place from `api.kaption.one/api/app/guess/standing` about 2 minutes after start and then every 4 hours (every 12 hours while you have played nothing this month; after an error it tries again in 15 minutes, then an hour, then 4 hours), and only while you are signed in. The server can change the two read intervals (`poll` in its answer); a key below pins a value on this PC instead. A drop on the selected game's board or on the overall board becomes one tray notice, never while subtitles run, while a game is in front, or while Windows is in a full-screen app, presentation mode or quiet time; a waiting notice is checked again every 60 seconds. A drop is measured from the newer of two places: the one Kaption last saw, and your place right after your last puzzle that scored, which the server works out from the month's results. So a pass made while Kaption was closed still becomes a notice the next time it runs. Notices count only once you have points this month, and only when the player now just ahead of you has more points than you (a tie-break at equal points is no notice). Start repeats the notice in a strip with "Zobacz swoje miejsce" ("See your place") and "Wyłącz" ("Turn off"); the switch is in Więcej › Pomoc › Społeczność (More › Help › Community). If the server turns the request down, Kaption only notes it in the log: your sign-in is never touched. Every read leaves one line in `app.log` starting `Guess standing`: each watched board's place, what it was measured from, the notice it found (if any) and when the next read is.

| Key | Default | What it does |
|---|---|---|
| `GuessNotify.Enabled` | `true` | Off stops the reads and the notices. The switch "Daj znać, gdy ktoś mnie wyprzedzi w rankingu" ("Tell me when someone passes me in the ranking") and "Wyłącz" on the Start strip write it. |
| `GuessNotify.LastShownDay` | none | Written by Kaption: the local day (`yyyy-MM-dd`) the last tray notice was shown. The strip on Start shows the same text while the tray notice waits; it never counts as the notice. |
| `GuessNotify.Baseline` | none | Written by Kaption: your place per board the last time it was accepted, as JSON (`{"global":{"period":"2026-11","rank":3,"points":140,"at":"2026-11-08T23:53:55.000Z"}}`; `at` is the server's time of that place, missing in files from 2.5.7 and 2.5.8). A drop is measured from here, or from your place after your last scoring puzzle when that is newer; a new month starts again. |
| `GuessNotify.FirstDelaySeconds` | `120` | Seconds after start before the first read (10 to 3600). |
| `GuessNotify.PollMinutes` | the server's, else `240` | Minutes between reads once you have played this month (15 to 1440). |
| `GuessNotify.IdlePollMinutes` | the server's, else `720` | Minutes between reads while you have played nothing this month (15 to 2880). |
| `GuessNotify.NoSessionRecheckMinutes` | `15` | Minutes between checks for a sign-in while signed out; nothing is sent (1 to 240). |
| `GuessNotify.RetryMinutes` | `[15, 60, 240]` | Waits after the 1st, 2nd and later failures in a row (each 1 to 1440, up to 8 steps; the last repeats). |
| `GuessNotify.GateRetrySeconds` | `60` | Seconds between checks while a notice waits for subtitles to stop, the game to leave the front or Windows to accept notices (10 to 900). |
| `GuessNotify.StandingUrl` | none | Debug builds only: a test server's address used instead of the standing endpoint, called without your session. Local `http` or any `https` address. Release builds ignore it. Never point `ApiUrl` at a test server for this. |
| `Ui.Seen.WuWaPolish` | `false` | The "Nowość w Kaption" ("New in Kaption") card's Wuthering Waves row was closed or used. The setup sets it for new installs. The row shows only while the server lists the Polish WuWa pack. |
| `Ui.Seen.EndfieldPolish` | `false` | The same card's Arknights: Endfield row was closed or used, or you had the game selected while its pack was public. The setup sets it for new installs. The row shows only while the server lists the Polish Endfield pack, and never with Endfield selected. |
| `Ui.Seen.GuessGame` | `false` | The same card's guess game row was closed or used. |
| `Ui.Spotlight.Shows.WuWaPolish`, `Ui.Spotlight.Shows.EndfieldPolish`, `Ui.Spotlight.Shows.GuessGame` | `0` | Written by Kaption: launches on which each row was on screen. A row retires after 3. |
| `Ui.DismissedAnnouncements` | none | Ids of the announcements you closed on Start (newest last, at most 50), so a closed one never comes back. |

## New story notice (2.6.0)

When a subtitle pack for a new game version installs (7.1 to 7.2), Kaption says so once: one line on Start and one tray notice, "Genshin Impact 7.2: nowa fabuła jest już po polsku" ("the new story is in Polish now"), linking that version's page on kaption.one. Once per game and version. Never for subtitle fixes of a version you already have, never for the first pack of a game you just added. The tray notice waits while subtitles run, a game is in front or Windows is in a full-screen app or quiet time; the line on Start stays until you close it, open its page, or 14 days pass. With two games updated at once, each gets its own tray notice, one after the other. Nothing is sent anywhere: the notice comes from the pack that was just installed on this PC.

| Key | Default | What it does |
|---|---|---|
| `NewStory.Enabled` | `true` | Off stops the line and the tray notice. The switch "Daj znać, gdy fabuła nowej wersji gry jest już po polsku" ("Tell me when a new game version's story is in Polish") under Napisy writes it. Turning it off also closes the line on Start; versions that arrive while it is off are not announced later. |
| `NewStory.Noticed` | none | Written by Kaption: per game, the highest game version already announced (`"genshin/7.2"`, one entry per game), so that version and any below it is never announced again. |
| `NewStory.Acknowledged` | none | Written by Kaption: per game, the highest game version whose notice you closed or opened (`"genshin/7.2"`). The "Co nowego" ("What's new") card for the same version's article then stays closed too. |
| `NewStory.Pending` | none | Written by Kaption: lines still on Start, one per game (`"genshin/7.2@1793891896"`: the version and when it was raised). |
| `NewStory.PartMissing` | none | Written by Kaption: per game, the version announced while part of its story was still in English (`"wuwa/4.0"`). When the rest arrives, the usual notice comes once and the entry goes. |

## Experiments

Things still being tried live in Więcej › Pomoc › Eksperymenty (More › Help › Experiments), each with its name, one sentence on what it reads and its own switch. Every experiment is off until you switch it on, and while it is off nothing of it shows or runs anywhere: no button, no look at the screen, no download, no shortcut, no timer, no notice. The first time you switch one on, its row asks once what it will do, with "Włącz" ("Turn on") and "Nie teraz" ("Not now"); "Not now" leaves it off and the next switch-on asks again, "Turn on" is remembered and later switches go straight through. Today there is one experiment, "Odczyt ekranu gry" ("Read game screen"): its button on the Postacie (Characters) page opens the scan, which reads the character names (for your roster) or, in Genshin Impact, the quest in your quest log (for its guide on kaption.one) when you start a read there. A reader of the in-game helper that a game's manifest marks experimental is listed here too, with the key it always had (`Assist.Reader.<id>`); no game has one yet.

| Key | Default | What it does |
|---|---|---|
| `Experiments.ScreenScan` | `false` (absent) | Read game screen on Characters. Off, the page has no such button, the endgame panel's "Pick your characters" is a plain list, no game window is looked for and the quest guide list is not downloaded. No migration writes it: it starts off for everyone, also on a PC that used the scan in a test build. |
| `Experiments.Agreed` | none | Written by Kaption: the experiments whose first switch-on you confirmed (`["screen-scan"]`), so they are not asked about again. Removing an item asks again. |

## Characters page

| Key | Default | What it does |
|---|---|---|
| `Characters.Last.<GameId>` | none | Written by Kaption: the character you had open last in that game; the page opens on it. |

## Tavern chat and subtitle time (2.6.6)

The Tavern (Ogólny and Party) opens over the game with Ctrl+K, the chat button on the status bar or the tray icon's menu. Chat is on unless you switch it off (the Czat switch at the top of its window, or Więcej › Pomoc › Prywatność / More › Help › Privacy, which the 2.6.6 news card's "Ustawienia czatu" button opens), and it sends nothing until its window is open. Off, Kaption sends no chat request and does not hold Ctrl+K. Reading needs a signed-in Kaption account; writing and listing yourself in Party need a verified email address.

| Key | Default | What it does |
|---|---|---|
| `PlayerChatEnabled` | `true` (absent) | The chat switch. On, the chat window reads its room every 5 seconds while it is open (nothing before it is opened), and the chat shortcut (`Ctrl+K`, id 9008 in the shortcut settings) is held while the game or Kaption is in front. |
| `PlayerChatLowPower` | `false` | Low power mode in the chat profile: avatars stay still and the room is read every 30 seconds instead of 5. |
| `PlayerChatAnimations` | `true` | Avatar animations in the chat. |
| `PlayerChatPosition` | none | Written by Kaption: where you left the chat window, as the centre's share of the monitor's work area. |
| `TrackSubtitleUsage` | `true` | "Play statistics on my account" in Help › Privacy: counts per day and game the time subtitles run while the game is in front, the lines shown, quick translations, the hours of play and the lines per character. The local history is in `usage/v1` under the data folder and shows in your chat profile. What waits for your account is in `usage/v2` and goes with the hourly licence call, numbers only, while the account's own switch is on. Nothing counted before this version is sent. Nothing is counted for the account before the player was told (`PlayStats.Told`). Off stops the counting and the sending; delete what your account has on the account page. |
| `PlayStats.Told` | `false` | Written by Kaption once the play statistics were on screen: their line in the privacy question, or their entry in "New in Kaption". Until then the numbers stay in the local history. |

## In-game helper

Besides the dialogue, Kaption can read a few things off the game screen for you. Each one is a "reader" with its own switch in Napisy › Pomocnik w grze (Subtitles › In-game helper), and every reader is off until you switch it on. Readers look only while subtitles run and the game is in front, they read the frame the subtitles already captured (the app never takes a second screenshot for them), and what they read stays on this PC. Nothing is sent anywhere, no key or click is ever sent to the game, and the game's files and memory are not touched. A reader that is not sure refuses: a number outside its range, a cap that is not the game's, or a window whose shape was not measured gives no reading. Today there is one reader, the stamina timer (next section).

What was read is kept per game in `%APPDATA%\Kaption\<Game>\assist.json`: the value, when it was seen, and for each reader when it last read anything and how many app sessions it has been switched on since (so a reader that a game update broke shows up in a diagnostic bundle as "not seen for N sessions"). "Usuń odczytane dane" ("Delete what was read") on the same card removes that file, the stamina timer's reading and any sample pictures for the selected game.

| Key | Default | What it does |
|---|---|---|
| `Assist.Reader.<id>` | `false` | A reader's switch (`<id>` as in the game's manifest). The stamina reader uses `Stamina.Enabled` instead, the key it shipped with; the switch on the Start card and the one in Settings write the same key. |
| `Assist.SaveSamples` | `false` | Testing aid; the checkbox is in Więcej › Pomoc › Zaawansowane (More › Help › Advanced). Keeps a small cut-out of every read, every refused read and every near miss of a screen anchor, never a whole screen: the stamina reader's go to `%APPDATA%\Kaption\<Game>\stamina-samples\`, screen anchors' to `%APPDATA%\Kaption\assist-samples\<Game>\`. Send the folder when a read is wrong. |
| `Assist.SampleLimit` | `200` | The most pictures kept per folder, oldest out first (10 to 5000). |
| `Assist.SampleMegabytes` | `20` | The most a sample folder may hold, in megabytes (1 to 500). |

While a reader is on, `app.log` gets one line every ten minutes of looking: `In-game helper cost: N copies on the capture tick, … ms each (worst …); N reader looks off the UI thread, … ms each (worst …); N text reads, … ms each; N screen probes, … ms each (worst …).`

## Stamina from the screen

Kaption can keep a timer for the selected game's stamina (Original Resin, Trailblaze Power, Waveplates) by reading the number off the game screen. It is off until you switch it on, on the Start page's card or in Settings under "Pomocnik w grze" ("In-game helper"); both switches are the same setting. While subtitles run and the game is in front, Kaption looks every few seconds at the top band of the game picture for the game's stamina icon and reads the `121/200` beside it; it reads nothing else there, and the reading stays in this file. Nothing is sent anywhere, and the game's files and memory are not touched. A number that differs from what the timer expects is believed only after it shows on two looks in a row (three when it is higher than regeneration explains). One tray notice says when the pool is almost full, never while subtitles run, a game is in front, or Windows is in a full-screen app or quiet time. "Otwórz licznik" ("Open the timer") opens the game's timer on kaption.one with the reading (the value, when it was read, the seconds to the next point and when it was last seen on screen) in the part of the address after `#`, which browsers do not send to a server. Games whose screen is not measured yet (Zenless Zone Zero) have no card.

| Key | Default | What it does |
|---|---|---|
| `Stamina.Enabled` | `false` | Read the number off the game screen. The switch on the Start card writes it. |
| `Stamina.Notice` | `true` | The "almost full" tray notice; "Daj znać, gdy będzie prawie pełne" ("Tell me when it is almost full") on the card writes it. |
| `Stamina.NoticeLeadMinutes` | `30` | How long before the pool fills the notice is due (0 to 600). |
| `Stamina.GateRetrySeconds` | `60` | Seconds between checks while a notice waits for subtitles to stop, the game to leave the front or Windows to accept notices (15 to 3600). |
| `Stamina.Reading.<game>` | none | Written by Kaption: the reading the timer runs from, as `value|moment in Unix milliseconds|seconds to the next point` (`<game>` is `genshin`, `starrail`, `wuwa`). |
| `Stamina.Seen.<game>` | none | Written by Kaption: when the number on screen last agreed with the timer, in Unix milliseconds (the card's "read … ago"). |
| `Stamina.NoticeArmed.<game>` | `false` | Written by Kaption: a notice is still owed for the current fill. |
| `Stamina.SaveSamples` | `false` | Testing aid, the older key for the same pictures as `Assist.SaveSamples`: while it is `true` the checkbox in Więcej › Pomoc › Zaawansowane shows ticked, and unticking it removes this key. Keeps a small picture of every number read, every refused read and, once a minute, the strip where no icon was found, in `%APPDATA%\Kaption\<Game>\stamina-samples\`. Send the folder when a read is wrong. |
| `Stamina.SampleLimit` | `200` | The most pictures kept per game; the oldest are deleted first (10 to 5000). |

Where the icon is looked for and how the number is checked comes with the app per game (`games/<id>.json`, `desktop.staminaScreen`), not from this file. Every ten minutes of looking leaves one line in `app.log` starting `Stamina reader cost`.

## In-game hints

A small card over the game: the four shortcuts a player needs most, each with your own key combination, one sentence when a key did something you may not have meant (subtitles hidden, translation stopped), and one sentence when no subtitle shows and Kaption knows why (no dialogue seen yet; text is read but the line is not found, so check that the game's text is in English; someone is talking while subtitles are hidden). That last kind is said once per run of translation, in the game instead of the tray balloon: the balloon still goes out when the card cannot say it (hints are off, the card has no free place, or thirty seconds pass without a free moment), and always for a game in exclusive full screen, where nothing can be drawn over the game. Two shortcuts are also taught unasked, quick translate and "fix this line": each at most twice in the life of the install, one a day, and never once you have used that shortcut. The sheet shows by itself when translation starts with the game in front, on the first three days of a new install and once for an install that already had Kaption; after that only when you ask for it with the shortcut that shows the dialogue frame (Ctrl+Shift+D by default) or with "Pokaż teraz" ("Show it now") on the Skróty (Shortcuts) tab, where the switch is. The card never takes a click or the keyboard from the game: clicks go through it, and its three buttons (keep on screen, move, hide) appear only after a visible pointer has rested on it. It is placed at the left above the dialogue area or at the top, and never on the dialogue, a subtitle or anything Kaption reads. **On Windows 10 the card is visible in recordings and streams**, a pinned sheet included: the card asks Windows to keep it out of screen capture whatever "Show subtitles in recordings" says, and Windows 10 refuses that for this kind of window. Kaption then blacks the card out of its own reads, so translation is not disturbed; where Windows accepts the request, the card is in no recording. Unpin or hide the sheet before you record if you do not want it in the picture. Everything stays on this PC.

| Key | Default | What it does |
|---|---|---|
| `Hints.Enabled` | `true` (absent) | The card shows on its own. "Podpowiedzi w grze" on the Skróty tab and "Nie pokazuj więcej" on the card write it. Off, nothing shows unasked, the answers to keys included; asking for the sheet still works. |
| `Hints.Pinned` | `false` | The sheet stays up while translation runs and the game is in front (the pin on the card). Hiding a pinned sheet unpins it. |
| `Hints.Place.<game>` | `left` | Where the card goes first for that game (`left` or `top`); the move button writes it. `<game>` is the wire id (`genshin`, `starrail`, `zzz`, `wuwa`, `endfield`, `silverpalace`, `nte`). |
| `Hints.State` | none | Written by Kaption: the days the welcome sheet showed, which shortcuts you have ever used, and how often each of the two tips that teach a shortcut showed. A day or a showing counts once the sheet or the tip has been up for three seconds, or you hid it yourself; one that a new line took down sooner is not counted and comes again. Removing it starts the card over as on an install that already had Kaption. |
| `Hints.InE2E` | `false` | Testing: lets the card out in the end-to-end test mode, where it is otherwise silent. |

When translation stops, `app.log` gets one line of counts: `Hints: sheet N (welcome N, asked N, pinned N), pinned yes|no; echoes N (hidden N, back N, stopped N, undone N); tips N (no-match N, quick-translate N, key used within 60 s: N); place left N, top N, none N; strip opened N, hidden N, never-again N.` The brackets after `tips` name each tip that appeared with how often it did (also one taken down before it counted), then how often a tip's shortcut was pressed within 60 seconds of it. `undone` is a second press of the hide shortcut within ten seconds of its answer, and `place none` a moment when the card had no free place and was not shown.

## New in Kaption

On the first start after an update the Start page leads with the two or three new things that matter for the selected game, each in a sentence or two. Where a thing is yours to switch on (the stamina notice, subtitles in recordings) the card asks: "Włącz" ("Turn on"), "Nie teraz" ("Not now") or "Nie pytaj więcej" ("Don't ask again"). Whatever you answer, Kaption does not ask about that thing again on its own, in this release or a later one; a thing that is already on is not offered at all. Starting with Windows is the exception since 2.6.5: it is on by default, so the card announces it and offers one button, "Switch off start with Windows" (an older "Turn on" question about it, answered "not now" or "never", is still respected: the setting then stays off). The card is shown once per release: after the start on which it was on screen, later starts do not lead with it, also if you closed Kaption without answering. A new install starts from the current release and is shown nothing. Started with Windows, Kaption opens no window: the tray says once that there is news, and the card waits on Start until you open the window. Więcej › "Nowości w Kaption" ("What's new in Kaption") opens the whole list at any time, each row with its switch, questions you left open included.

| Key | Default | What it does |
|---|---|---|
| `WhatsNew.Enabled` | `true` | Show the card after an update; "Pokazuj nowości po aktualizacji" on Napisy writes it. Off, a release still counts as shown, so switching it on later brings no old news. |
| `WhatsNew.SeenThrough` | none | Written by Kaption: the newest release whose card was shown (`"2.6.1"`). |
| `WhatsNew.Answers` | none | Written by Kaption: what you answered, one item per thing (`"stamina-notice=on"`, `"start-with-windows=later"`, `"show-in-recordings=never"`). Removing an item lets a later release ask about that thing again. |
| `WhatsNew.TrayTold` | none | Written by Kaption: the release the tray announced on a start with Windows. |

The entries come with the app (one per feature and release, in English and Polish), not from this file.

## Notice of the day

On the first start of a game day Kaption sends one tray notice with what is worth doing today in the games you play with it, built from the same data as the Today card: for Genshin Impact the talent books that are open, named with which of your characters need them once your UID is saved; for any game whose stamina Kaption reads, a pool that is at its cap or reaches it before the day ends; and an event or banner on its last day. "The games you play" are the selected game and any other whose stamina was read in the last 14 days. A game whose Today card already came up by itself that day is left out, and a day with nothing to say sends nothing. A click opens the selected game's card of the day (Start when the notice is about another game). It is one of the notices under *Notices* above: never while subtitles run or a game is in front, inside `Notices.MaxPerDay` for all of them together, and after any that waited longer. A start gives at most one notice of its own: on the first start after an update the "New in Kaption" card is that notice, and the notice of the day comes at the next start. The day counts as told only once the notice really went out, and only a later day than the last one told gets a notice (a clock set back repeats nothing). The notice is built for the game, server, UID and game day saved at that moment; when one of them changes while its data loads, it is not sent and is built again. A game day turns at the selected game's reset on your server (`FarmCardRegion`). While Kaption keeps running into a new game day, that day's notice comes when the screen allows it.

| Key | Default | What it does |
|---|---|---|
| `DayNotice.Enabled` | `true` | Send the notice; "Przy pierwszym uruchomieniu dnia powiedz, co dziś warto zrobić" on Napisy writes it. |
| `DayNotice.LastDay` | none | Written by Kaption: the game day the notice last went out (`"2026-11-11"`). |
| `DayNotice.DelaySeconds` | `20` | Seconds after the start before the first look (5 to 600). |
| `DayNotice.RetrySeconds` | `60` | Seconds between checks while the notice waits for subtitles to stop, the game to leave the front or Windows to accept notices (15 to 3600). |

## OCR and translation

The per-game defaults come from `GameRegionProfile`. Override them only for specific hardware or custom text.

| Key | Default | What it does |
|---|---|---|
| `Game` | `"Genshin"` | Active game: `"Genshin"`, `"StarRail"`, `"ZZZ"`, `"WuWa"`, `"Endfield"`, `"SilverPalace"` or `"NTE"` (the manifests' `gameId`). Also names the per-game data folder (`%APPDATA%\Kaption\ZZZ\` and so on), created with exactly this spelling. |
| `Input` | `"EN"` | Language the game text is read in. |
| `Output` | `"PL"` | Language shown in the overlay. |
| `OcrInterval` | per game | Milliseconds between reads, clamped to 50 to 1000. 60, Arknights: Endfield 100 (`desktop.pacing` in `games/*.json`). |
| `StabilityWindow` | per game | Frames that must match before a read counts. Honkai: Star Rail and Zenless Zone Zero 2, every other game 5. |
| `UseSymSpell` | `true` | Fast spelling-correction step in the matcher. |
| `OcrWeightedDistance` | `true` | Cheaper edit distance for common misreads such as `l` and `1`. |
| `OcrModelProfile` | `"ppocr-v6-small"` | Text recognition model: the recommended `"ppocr-v6-small"` or the older `"ppocr-v4-mobile"`. Więcej › Pomoc › Zaawansowane › Model rozpoznawania tekstu (Text recognition model). |
| `UseGpuOcr` | `true` | Read on the graphics card through DirectML, with an automatic fallback to the processor. The checkbox sits in the same card; ticking it also gives the graphics card a fresh try. |
| `OcrGpuStrikes` | none | Written by Kaption: slow graphics-card starts counted in a row. Two in a row set the quarantine below. |
| `OcrGpuStrikesVersion` | none | App version the strikes belong to. |
| `OcrGpuRuntimeStrikeVersion` | none | Written by Kaption: the app version in which the graphics card last stalled while reading. A second session of the same version that stalls sets the quarantine below. |
| `OcrGpuQuarantine` | none | Written by Kaption: `true` means the graphics card was too slow or unstable here, so reading runs on the processor. Cleared by ticking the GPU checkbox, and ignored after an app update. |
| `OcrGpuQuarantineVersion` | none | App version that set the quarantine; it applies only while this matches the running build. |
| `OcrGpuQuarantineReason` | none | Why, in words, also written to `app.log`. |
| `OcrGpuQuarantineUtc` | none | When the quarantine started, ISO 8601 in UTC. |

## Quick translate (Ctrl+Q)

Ctrl+Q freezes the screen as you press the shortcut. Drag over the text you want to read. Ctrl+Shift+Q
reads the last area for that game from a new frame. With no saved area it opens the picker.

In **Path of Exile** and **Path of Exile 2**, hover over an item first. Select its English modifiers, including
any conditions that wrap onto the next line. The popup shows common modifiers in Polish alongside the English
read by OCR. Check the numbers against the game. Unrecognized phrases stay in English. You can leave your
usual dialogue game selected. The item glossary works on demand and provides no dialogue subtitles.

| Key | Default | What it does |
|---|---|---|
| `QuickTranslateCloseMode` | `"Auto"` | How the popup closes: `"Auto"` after a reading time based on the text, `"Timed"` after a fixed time, `"Manual"` only when you close it. |
| `QuickTranslateSeconds` | `8` | Seconds for `"Timed"`, 2 to 120. |
| `QuickTranslateFontSize` | `16` | Popup text size, 12 to 28. |
| `QuickTranslateAutoGuide` | `true` | Since 2.6.5: when the selected text is one character's name or an exact skill title, the popup opens that character's guide by itself, with the translation underneath. `false`: the popup shows the translation and a "Show guide" button. The box is "Open the guide when a character or skill is recognized" on the Subtitles › Look page. |
| `QuickTranslateLastArea.<GameId>` | none | The last selection for the current dialogue game or the detected item game, such as `Genshin`, `StarRail`, `PoE` or `PoE2`. |
| `QuickTranslateLastArea` | none | Kept from older versions. A dialogue game can use it until you make a selection for that game. |

## Overlay and layout

Napisy › Wygląd (Subtitles › Look) sets these with a true-scale preview. Its three styles write a set of values at once: Klasyczny (Classic) is size 22, panel 176 and outline 1; Kontrast (Contrast) is size 22, panel 230 and outline 2; Kino (Cinema) is size 26, panel 179, outline 1 and letter spacing 0.03, placed low and centred above the dialogue. Changing a value afterwards makes the style custom. The exact numbers sit under Napisy › Wygląd › Zaawansowane.

| Key | Default | What it does |
|---|---|---|
| `Region` | `""` | Dialogue area as `x,y,width,height` in screen pixels. Empty on a new install: Kaption places the game's measured frame on the game's window when it first sees it. |
| `Region.Mode` | absent | How the area is kept. `"auto"`: the game's own frame (`games/<id>.json`, `desktop.dialogue`), placed again when the game's window moves or changes size (reading pauses until the window has been still for about half a second). `"hand"`: drawn with the picker; once a session, when the game's window is seen, Kaption checks it against the game's measured text and widens it only when it cuts the text, never shrinks or moves it. `"exact"`: typed under Zaawansowane, never changed. Absent (an older install): `"auto"` when nothing is saved or `Region` equals `RegionAutoFilled`, otherwise `"hand"`. "Ustaw automatycznie" on Napisy switches back to `"auto"`. Nothing is placed under `DevSkipGameGate` or after "Continue anyway" for cloud gaming. |
| `RegionAutoFilled` | absent | The last area Kaption saved by itself; an older install whose `Region` equals it reads as automatic. |
| `Region.Previous` | absent | The drawing a widen replaced, for the way back. |
| `Region.Widened` | absent | The area a widen saved; while `Region` is still that one the Start card says Kaption adjusted the frame and offers "Keep it" (clears this and `Region.Previous`) or "Keep exactly my frame" (brings `Region.Previous` back). |
| `Region.Accepted` | absent | The frame the player kept after the too-big or outside-the-game warning ("Keep mine"); that frame is not warned about again. |
| `Area.FirstRunPending` | absent | Set when setup finishes the first time; the first stop of translation after it writes the first-run report into `area.json` and clears it. |
| `Region2` | `""` | Second area for two-box layouts. Empty means one area. |
| `Size` | `22` | Subtitle size, 10 to 36. |
| `Overlay.Font` | `"Source Sans 3"` | Subtitle typeface. Source Sans 3 and Inter Tight come with the app; any installed font name works too. |
| `FontFamily` | none | The font key of 2.4 and 2.5. Read only when `Overlay.Font` is missing, and `"Segoe UI"` there means the old default, so it becomes Source Sans 3. |
| `Overlay.Outline` | `1.0` | Outline thickness around the letters, 0 to 4. |
| `Overlay.LetterSpacing` | `0` | Extra letter spacing in em, -0.05 to 0.12. |
| `Overlay.AutoDarken` | `true` | Darken the panel when the scene behind the subtitle is bright, like snow or sky. |
| `Overlay.PadBeforeCinema` | none | Written by Kaption: your position before you picked Kino, put back when you leave it. |
| `SubtitleBgOpacity` | `176` | Panel opacity, 0 to 255. |
| `MaxOverlayHeight` | `0` | Maximum overlay height in pixels; `0` means no limit. |
| `MaxOverlayWidth` | `900` | Maximum overlay width in pixels. |
| `AutoShrinkText` | `true` | Make the text smaller when a line would need more than two rows. |
| `Pad` | per game | `[vertical, horizontal]` offset from the dialogue area. Negative vertical puts the overlay above the game text: -140 for Genshin and Honkai: Star Rail, -180 for Zenless Zone Zero, whose lines often wrap to four or five rows. Put on the game text itself, the overlay stays there with a darker background once Kaption has checked that its own screen read misses it. |
| `PlayerName` | `""` | Your name, used where the dialogue addresses the Traveler. |

Kaption keeps local numbers about the dialogue area per game in `%APPDATA%\Kaption\<Game>\area.json`: how each area came to be (placed, followed, widened, drawn, typed), the window shape at each placement (16:9, 16:10, 21:9, 4:3, other), why it was placed again (moved, resized), what the check of a drawing found, and once, for the first session after setup, a first-run report (how the area came to be, the shape, whether the picker was opened, matched lines, how soon the first line came, whether the Start card had to explain anything). Counts and buckets only: no text, no coordinates, no window title. Nothing is sent; the "Translation stopped" log line carries a summary.

## Overlay cards

| Key | Default | What it does |
|---|---|---|
| `ShowQuestBanner` | `true` | Show the quest title above the dialogue. |
| `ShowNpcInfo` | `false` | Show an info card for the speaking character. |
| `PredictivePreDisplay` | `false` | Show the likely next line before it is read. Off while it is being tested. |

## Startup and application

| Key | Default | What it does |
|---|---|---|
| `UILang` | Windows display language | App language: `"pl-PL"` or `"en-US"`. Japanese and Chinese still load for old settings but are no longer offered. |
| `AutoStart` | `false` in code; written `true` once for a profile that never chose | Start Kaption with Windows. Since 2.6.5 a profile that never chose (the key absent, and the "New in Kaption" question not answered "not now" or "don't ask again") is switched on once (`ConfigMigrations` v6), new installs included: the setup window's last step shows the box ticked. Switching it off: one click on the button of the "New in Kaption" card that announces it; or right-click the tray icon and click the ticked "Uruchamiaj z systemem Windows"; or the box in the setup window's last step; or under Napisy › Zaawansowane › Uruchamianie (Startup). All of them write this one setting; a choice made before, on or off, is kept. On, Kaption keeps one entry named `Kaption` in your Windows start-up list (`HKCU\Software\Microsoft\Windows\CurrentVersion\Run`) that starts it in the tray (`--tray`): the icon appears next to the clock, the window stays closed, and translation starts by itself when the game is on screen. The entry is checked at every start and repaired if an older version left a broken one. Off, the entry is removed at once, along with any left by older versions. |
| `SetupCompleted` | `false` | Set when the setup window has been finished. |
| `SetupDismissed` | `false` | Left by the setup wizard of 2.4 and earlier. Like `SetupCompleted`, it keeps the setup window from opening by itself. |
| `FullscreenTipAcknowledged` | `false` | Set once the Genshin display-mode tip has been read, in the setup window or on Start. |
| `ReferralCodeAttributedOrSkipped` | `false` | Keeps the referral-code question from coming back. |
| `UiRefreshInterval` | `150` | Interface timer in milliseconds, separate from the reading interval. |

## Licence and update

| Key | Default | What it does |
|---|---|---|
| `HeartbeatHours` | `1` | How often the app confirms the activation with the server. |
| `UpdateSkippedVersion` | none | The last version you chose to skip, so the update banner waits 24 hours. |
| `UpdateSkippedAtUnix` | `0` | When it was skipped, in Unix seconds. |

## Developer and testing flags

Don't turn these on in builds for players. While `DevSkipGameGate` is `true`, every start writes a warning to the log so the flag cannot hide in a fork.

| Key | Default | What it does |
|---|---|---|
| `Debug` | `false` | Extra debug output in the app and the log. |
| `LogLevel` | none | Log level override: `DEBUG`, `INFO`, `WARN`, `ERROR`, `FATAL` or `OFF`. |
| `DevSkipGameGate` | `false` | Skip the "the game must be running" check when starting. Testing only. |
| `SubtitleDebugMode` | `false` | Stop the video subtitle exporter after the first quick pass, to measure timings. |
| `SubtitleDetectionFps` | `5` | Frames per second the video subtitle exporter samples. |
| `SubtitleMinDurationMs` | `200` | Shortest subtitle the exporter writes, in milliseconds. |

For tests there is also the `KAPTION_CONFIG_DIR` environment variable: it moves `Config.json` to another folder (see [CONTRIBUTING](../.github/CONTRIBUTING.md)).

## Internal and legacy

Still read by old code paths, or kept as bookkeeping.

| Key | Default | Why it exists |
|---|---|---|
| `Token` | `"ENGI"` | Token of an old translation service. Not part of the Kaption backend. |
| `Server` | `"https://mp3.2langs.com/download"` | Endpoint of the same old service. Not part of the Kaption backend. |
| `Distant` | `3` | Old spacing value, waiting for clean-up. |
| `Update` | unread | Update address from before Velopack, to be removed. |
| `ConfigMigrationVersion` | set by the app | Which settings migrations have run. Don't edit it by hand. |

## How to override a key

Close Kaption, edit `%APPDATA%\Kaption\Config.json`, then start it again:

```json
{
  "ApiUrl": "https://api.fork.example.com",
  "UpdateFeedUrl": "https://cdn.fork.example.com/releases/",
  "SentryDsn": "",
  "Game": "StarRail"
}
```

The log in Więcej › Pomoc › Dziennik (More › Help › Log) shows the values in effect at start-up, so you can check that the change took.

## What this page is not

It is not a backend API reference. Forking the app is easy, running the backend is not: the app expects a `POST /api/app/file-protection-key` endpoint that issues a per-device secret, plus the calls in `GI-Subtitles/Services/Network/KaptionApiClient.cs`: the activation at sign-in, the hourly check that confirms it (`HeartbeatHours`), the pack list and the downloads. If you need a fully self-hosted setup, open an issue and we will help.
