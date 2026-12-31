# Privacy

A short summary for people reading the source. The policy that applies is the one on the website, [kaption.one/privacy](https://kaption.one/privacy) (in Polish: [kaption.one/pl/privacy](https://kaption.one/pl/privacy/)). If this page and the website ever differ, the website is right.

Data controller: Michał Wojciechowski DEV, ul. Wałowa 3a/10, 37-450 Stalowa Wola, Poland, <contact@kaption.one>.

## What stays on your computer

- The app reads the part of the screen you chose and recognises the text on your PC. It never sends screen images by itself; a screenshot reaches us only if you add it to a note.
- `%APPDATA%\Kaption` holds your settings, the activation (protected with Windows DPAPI), the subtitle packs (encrypted for this machine) and `app.log`. We can't see these files unless you send them to us.
- **The in-game helper, only if you switch it on.** Each thing it can read off the game screen has its own switch (Napisy › Pomocnik w grze); all are off by default. Today that is one number: the game's stamina beside its icon, for a timer. It reads the frame the subtitles already captured, only while subtitles run, and keeps what it read in `%APPDATA%\Kaption\<Game>\assist.json` and in your settings. Nothing of it is sent to us or anyone else, and one button on the same card deletes it.
- The app does not read game memory or game files, record keystrokes, send any input to the game, or talk to the game's servers.

## What the app sends

- **Sign-in and activation.** You sign in with Google or Discord in your browser. When the app is activated on a PC, we store the Windows computer name and SHA-256 hashes of three hardware identifiers, computed on your PC.
- **The hourly check.** About once an hour the app confirms the activation and sends how many seconds the subtitles ran since the last check. That number is kept only for people who joined through a referral.
- **Subtitle pack downloads.** Each download is logged with the account, device, file, time and a hash of the IP address with a salt that changes daily. The entries are deleted after 90 days.
- **Play statistics for your account, on unless you switch them off, in versions after 2.9.2.** The app tells you about them before anything is sent. For each day and game: time with subtitles, lines shown, quick translations, the hours you played and how many lines each character spoke. Numbers only, never the text. They go with the hourly check and show on your account page, where you can switch them off and delete them. We keep them for 25 months. The switch in the app (Więcej › Pomoc › Prywatność, More › Help › Privacy) stops the sending. Days not yet sent wait in `%APPDATA%\Kaption\usage\v2` (`Services/Usage/AccountDays.cs`).
- **Crash reports, only if you turn them on.** They are off by default; the switch is in Więcej › Pomoc › Prywatność (More › Help › Privacy). A report has the error, recent error-level log lines (which can include a short piece of game text), the app and system versions and a random activation ID that our database links to your device, with no email and no screen image. If you agreed to the text shown since the version after 2.7.0, a report also says what your PC has (total and free memory, logical cores, processor and graphics card names) and how the text reader runs on it (CPU or graphics card, which model, warm-up time and median read time). With that consent, a PC whose reading cannot keep up sends one warning a day saying so. A yes given before that sends, from the version after 2.7.0, only what the earlier text named, until you answer the new question. Reports from 2.7.0 and older also carry the total and used memory and the number of logical processor cores, which the reporting library adds by itself. Sentry stores them in Germany (Frankfurt) and deletes them after 30 days. We received reports from app versions before 2.5.8 through GlitchTip until we closed that account on 8 December 2026, and no longer receive reports from those versions through any service.
- **A report on each use, with the same switch, in versions after 2.9.2.** Only after a yes to the text shown since then: what your PC has, the game, how reading went (counts and times), the settings that affect it and the newest warnings, with no game dialogue. Kaption sends it after ten minutes, every half hour and when subtitles stop, and each one replaces the one before, so one report per run stays with your account, for 30 days. The last numbers of a run, and of at most four before it, wait in `last-run-report.json` and go with the next start (`Services/Diagnostics/PlayerReport.cs`, `PlayerReportSender.cs`).
- **Feedback you send** from the app. Since the version after 2.9.2 it carries the same report whatever you answered about reports, plus up to ten of the last lines Kaption read in the game's dialogue area and could not translate, and any files you add (the diagnostic file is ticked at first; you can untick it). All of it is deleted from our database and file store after 90 days. A copy of your message alone, without your email, the report or the files, goes to our private Discord channel and stays there for as long as we need it.
- **Your Genshin UID, only if you save it** for the "Co dziś farmić" card. The app then reads that UID's public showcase through our server (the same read as the "Mój build" page) at most once a day and keeps the result, names and talent levels only, on your PC. "Usuń UID i dane" removes both.
- **Public game data and icons** come straight from gitlab.com, raw.githubusercontent.com (GitHub), enka.network, yatta.moe and nanoka.cc. Those servers see your IP address and get nothing else from us.
- **Build guides, in versions after 2.9.2.** When you open a character, the app reads that character's guide from our server with your device's session and keeps a copy on your PC. Per account we count only how many guides were read that minute and that day, to stop bulk downloads. The counts are gone after two days.

## The website

- Two cookies, both for signing in. No ads and no Google Analytics.
- Our own visit statistics keep nothing in your browser for good, and the entries are deleted after 90 days. Cloudflare Web Analytics runs without cookies.
- The "Mój build" ("My build") page asks Enka.Network for the public character showcase of the UID you type. The result is cached briefly and is never stored in a database or linked to an account.

## The Discord bot

When an admin sets preferences or turns on automatic posts, we store the server ID and the chosen language and game. For alerts we also store the channel ID and name, the topics and the ID of any role the admin chooses. To block spam, Cloudflare counts commands and button clicks per minute by Discord user ID. We store no other data about server members.

Admins can delete an alert with `/alerts remove`. We delete the server settings when an admin resets both the language and the game to their defaults in `/settings`. An admin can also email <contact@kaption.one> to request deletion for the server.

## Your rights

You can ask to see, correct, export or delete your data, object to processing, or withdraw consent at any time: write to <contact@kaption.one> from the email address on your account. Deleting the account also removes your devices, downloads, referrals and feedback. In Poland you can complain to UODO, the data protection authority; elsewhere in the EU, to your national authority.

## Checking the code

Calls to our server go through `GI-Subtitles/Services/Network/KaptionApiClient.cs`, crash reports through `Services/Observability/CrashReportingService.cs`, game data downloads through `Services/Translation/GameDataUpdateService.cs`, character icons through `Services/Characters/CharacterImageCache.cs` and build guides through `Services/Characters/BuildGuides.cs`. Searching for `HttpClient` and `SendAsync` finds every outbound request.
