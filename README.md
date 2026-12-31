# Kaption

**Kaption puts a translation in the place of a game's dialogue as you play. It reads each line from the screen, finds it in the game's own script and shows the translation prepared for that line.** The app is not tied to one game: a game is a data file that says where its dialogue sits, and a translation is a subtitle pack keyed to the game's own lines, delivered by a server. Today Kaption's server serves Polish for Genshin Impact, Honkai: Star Rail, Zenless Zone Zero, Wuthering Waves and Arknights: Endfield, with Silver Palace and Neverness to Everness in beta, and more games can follow. A free Windows app, in open beta.

[![Download for Windows](https://img.shields.io/badge/Download_for_Windows-free-2563eb?style=for-the-badge)](https://files.kaption.one/releases/stable/Kaption-stable-Setup.exe)
[![Questions? Join the Discord](https://img.shields.io/badge/Questions%3F-Join_the_Discord-5865F2?style=for-the-badge&logo=discord&logoColor=white)](https://discord.gg/zUAbXEZktw)

![The same moment of a Genshin Impact dialogue twice: on the left the game in English, on the right Kaption's Polish line in the same place, on a background in the colors of the scene](./docs/screenshots/hero-dialog.jpg)

<sub>Genshin Impact without Kaption and with it. Drag the line off the dialogue and it stays where you put it. Footage: <a href="https://www.youtube.com/watch?v=No5PCRbv0Mk">Zane</a>.</sub>

**Po polsku:** Kaption pokazuje polskie napisy w miejscu angielskich dialogów w Genshin Impact, Honkai: Star Rail, Zenless Zone Zero, Wuthering Waves i Arknights: Endfield, a w wersji beta także w Silver Palace i Neverness to Everness. To darmowa aplikacja na Windowsa, na razie w otwartej becie. Pobierz ją z [kaption.one/pl](https://kaption.one/pl/?src=github), a pytania zadawaj na [Discordzie](https://discord.gg/zUAbXEZktw).

**To play with it:** set the game's text to English and sign in once in the app with a free account (Google or Discord). Kaption downloads the Polish subtitles for your game, updates them after each game patch and starts by itself when the game is on screen. It never touches the game's files or memory. More at [kaption.one](https://kaption.one/?src=github).

[![CI](https://github.com/wojciechowskiapp/Kaption/actions/workflows/ci.yml/badge.svg)](https://github.com/wojciechowskiapp/Kaption/actions/workflows/ci.yml)
[![CodeQL](https://github.com/wojciechowskiapp/Kaption/actions/workflows/codeql.yml/badge.svg)](https://github.com/wojciechowskiapp/Kaption/actions/workflows/codeql.yml)
[![License: AGPL-3.0 OR Commercial](https://img.shields.io/badge/license-AGPL--3.0%20OR%20Commercial-blue.svg)](./LICENSE)

**[Install](#install)** · **[How it works](#how-it-works)** · **[Read the code](#read-the-code)** · **[Build and test](#build-and-test)** · **[Add a game](#games-and-languages)** · **[Help](#help-and-contact)**

## See it

<table>
  <tr>
    <td width="50%" valign="top">
      <img src="./docs/screenshots/in-game-hint-card.webp" alt="Honkai: Star Rail dialogue with the Polish line in the place of the English one, and a small Kaption card in the top right corner listing the shortcuts">
      <br><sub>In the game: the Polish line lies on the dialogue. A small card lists the shortcuts and, when no line appears, says why.</sub>
    </td>
    <td width="50%" valign="top">
      <img src="./docs/screenshots/app-home.png" alt="Kaption's Home page waiting for Genshin Impact, with the subtitle news, the newest characters and the game's active codes">
      <br><sub>Home. Kaption starts translating by itself once the game is on screen; a character opens the page with builds and teams.</sub>
    </td>
  </tr>
  <tr>
    <td width="50%" valign="top">
      <img src="./docs/screenshots/app-dialogue-frame.webp" alt="The Subtitles page with five games to choose from and the dialogue frame: a preview of the game with the frame around the dialogue, set automatically">
      <br><sub>The dialogue frame is found automatically and follows the game's window. You can still mark it by hand.</sub>
    </td>
    <td width="50%" valign="top">
      <img src="./docs/screenshots/app-fix-this-line.png" alt="The Fix this line window with the English line, the current Polish translation and a box for your own version">
      <br><sub>Ctrl+Shift+E fixes the last line. Your version shows at once and goes to other players after review.</sub>
    </td>
  </tr>
</table>

<sub>The app pictures are Kaption's own windows, drawn by its test suite with sample data. The two in-game pictures are frames of players' recordings (Genshin Impact by <a href="https://www.youtube.com/watch?v=No5PCRbv0Mk">Zane</a>, Honkai: Star Rail by <a href="https://www.youtube.com/watch?v=s5UpNCRytwM">Reivesle</a>), with the Polish line placed by Kaption's own reader and overlay.</sub>

## How it works

Kaption looks at the part of the screen where the game shows dialogue, several times a second. When the text holds still it reads the text on your PC, finds the same line in the game's own script, even with misread letters, and shows the translation prepared for it.

- **The line you see is the game's own line.** Kaption never translates while you play. It finds the exact line in the game's text and shows the translation made for it, so the subtitle matches what the character said and its wording is the same every time and across a quest.
- **Nothing in the game is touched.** Kaption never reads or changes the game's files or memory, never injects anything into it and never sends it input. It finds the game by its window and reads only what Windows shows on screen.
- **Kaption never sends screen images by itself.** Crash reports stay off unless you turn them on, and [docs/PRIVACY.md](./docs/PRIVACY.md) lists what the app sends and when.
- **It never reads its own subtitle:** its windows are blacked out of every frame before the frame is read.

<p align="center">
  <a href="https://www.youtube.com/watch?v=rsByQMuYKKw"><img src="https://i.ytimg.com/vi/rsByQMuYKKw/maxresdefault.jpg" width="520" alt="Watch the film on YouTube. The same frame before and after filtering for dialogue."></a>
  <br>
  <strong><a href="https://www.youtube.com/watch?v=rsByQMuYKKw">I Taught My Computer to Read Games</a></strong>
  <br>
  <sub>Woot In Prod · 27:52 · English audio · English and Polish subtitles</sub>
</p>

The film follows one line of dialogue from the screen to the subtitle: [reading pixels with OCR](https://www.youtube.com/watch?v=rsByQMuYKKw&t=369s), [searching half a million lines](https://www.youtube.com/watch?v=rsByQMuYKKw&t=822s) and [the bug that made Kaption read its own subtitles](https://www.youtube.com/watch?v=rsByQMuYKKw&t=1221s).

## What's in the app

<img src="./docs/screenshots/app-subtitle-style-light.webp" width="760" alt="Kaption's subtitle style settings in the light theme: three styles to choose from and a preview in actual size">

- **Auto-start:** Kaption starts translating when the game is on screen and stops when you close it.
- **On the dialogue or anywhere else:** the translation takes the place of the game's line, at its size and in the colors of the scene. Drag it off and it keeps your own place and look.
- **Subtitles you can read:** a clear typeface that stays readable over bright scenes, three looks to choose from, with a true-scale preview.
- **Ctrl+Q quick translate:** select any panel in the game and read it in Polish.
- **Characters:** skills, builds and materials for every character in Genshin Impact, Honkai: Star Rail and Zenless Zone Zero, with game terms in English and the Polish next to them.
- **Ctrl+Shift+E fixes a line:** your version replaces it on your PC at once and goes to the community for review.
- **English or Polish, dark or light:** the app follows your Windows theme unless you pick one.

## Install

1. Download **[Kaption-stable-Setup.exe](https://files.kaption.one/releases/stable/Kaption-stable-Setup.exe)** or get the portable ZIP from [GitHub Releases](https://github.com/wojciechowskiapp/Kaption/releases). Before opening the installer, compare its SHA-256 with **Verify** for the same version. If that release lists a Windows publisher, [check the digital signature](https://kaption.one/security/#verify) too. Stop if the expected signature is missing, invalid or the details differ.
2. Set the game to **Borderless** or **Windowed** (in exclusive full screen the subtitles flicker) and its text language to **English**.
3. Kaption's setup asks for your game, signs you in and downloads the subtitles. After that it starts by itself whenever the game is on screen.

The installer brings the .NET runtime with it, and Kaption updates itself.

**Requirements**

- Windows 10 version 2004 or later (or Windows 11), 64-bit
- A 64-bit processor with SSE4.2 (from about 2009 on); one with AVX2 (from about 2013 on, nearly every gaming PC) starts Kaption faster
- A DirectX 12 graphics card is recommended; without one, reading runs on the processor, more slowly
- About 500 MB of disk space for the subtitle packs

<details>
<summary>An older processor</summary>

Older processors with SSE4.2 but no AVX2 (Intel Core 1st to 3rd generation, AMD FX, Pentium, Celeron and Atom chips sold until about 2021) run Kaption but start it more slowly. Processors without SSE4.2 (Intel Core 2, AMD Phenom and Athlon II, the oldest Pentium, Celeron and Atom chips) cannot run versions after 2.6.0, which is built on .NET 10. On such a PC, install [Kaption-2.6.0-Setup.exe](https://github.com/wojciechowskiapp/Kaption/releases/download/v2.6.0/Kaption-2.6.0-Setup.exe) (from the [2.6.0 release](https://github.com/wojciechowskiapp/Kaption/releases/tag/v2.6.0); the big link at the top of that page gets the newest version, which won't run there), and don't install the updates it offers.

</details>

## Read the code

The app is C# and WPF on .NET 11. One line of dialogue passes through these files, in this order:

| Step | Open |
|---|---|
| Capture the dialogue area | [`Services/Capture/`](./GI-Subtitles/Services/Capture) |
| Read the text with OCR | [`PaddleOCRSharp/`](./PaddleOCRSharp), [`Services/OCR/`](./GI-Subtitles/Services/OCR) |
| Tell the speaker's name from the line | [`Services/OCR/Classification/`](./GI-Subtitles/Services/OCR/Classification) |
| Find the game's own line | [`OptimizedMatcher.cs`](./GI-Subtitles/Services/Translation/OptimizedMatcher.cs), [`SubtitleResolver.cs`](./GI-Subtitles/Services/Translation/SubtitleResolver.cs) |
| Place and draw the subtitle | [`Services/Rendering/`](./GI-Subtitles/Services/Rendering) |
| The loop that runs it all | [`MainWindow.xaml.cs`](./GI-Subtitles/Views/MainWindow.xaml.cs): `GetOCR`, `TriggerOcrAsync`, `UpdateText` |

- [How Kaption works](./docs/ARCHITECTURE.md): the same path in detail, with the timers, the threads and the matcher's stages.
- [Map of the app's folders](./GI-Subtitles/README.md): what each folder is for.
- [Every setting](./docs/CONFIG.md) and [what the app sends and when](./docs/PRIVACY.md).

| Folder | What's in it |
|---|---|
| [`GI-Subtitles/`](./GI-Subtitles) | The app, built as `Kaption.exe`. The folder keeps the name of the project Kaption grew out of. |
| [`PaddleOCRSharp/`](./PaddleOCRSharp) | The text-detection and recognition models on ONNX Runtime. |
| [`Screenshot/`](./Screenshot) | The window where you mark an area by hand. |
| [`games/`](./games) | One data file per game, with its schema. |
| [`native/`](./native) | How Kaption's own small OpenCV build is made. |
| [`GI-Test/`](./GI-Test) | The tests. |

## Use Kaption's game data

Codes, banners, builds and tier lists for Genshin Impact, Honkai: Star Rail, Zenless Zone Zero, Wuthering Waves and Arknights: Endfield, and quests for Genshin Impact, are open to your own projects, free with a Kaption account:

- **[API](https://kaption.one/developers/)** with JSON answers, a key in one press and examples in curl, JavaScript, Python and Google Sheets. The reference and the examples are in [kaption-gacha-api](https://github.com/wojciechowskiapp/kaption-gacha-api).
- **[MCP server](https://kaption.one/developers/mcp/)** for Claude, Codex, VS Code and Cursor, [open source](https://github.com/wojciechowskiapp/kaption-gacha-mcp). Ask your assistant which banner ends first.
- **[Stream overlays](https://kaption.one/developers/stream-overlay/)** you drag into OBS, and a **[Discord bot](https://kaption.one/developers/discord-bot/)** in one file.
- **[iPhone widget](https://kaption.one/developers/iphone-widget/)** that shows who is on the banner and how much time is left.

The only condition is to say that the data is from Kaption.

## Build and test

You need 64-bit Windows 10 or 11 and the [.NET 11 SDK](https://dotnet.microsoft.com/download), 11.0.100 or newer. NuGet restores everything else.

```
git clone https://github.com/wojciechowskiapp/Kaption.git
cd Kaption
dotnet build GI-Subtitles.sln -c Release
dotnet test GI-Test/GI-Test.csproj -c Debug
```

The app lands in `GI-Subtitles\bin\Release\Kaption.exe`. It talks to the same server as the released app (`ApiUrl` in [docs/CONFIG.md](./docs/CONFIG.md)) and has no crash-reporting address built in. If you share a fork, please give it its own name and icon.

Expect **0 failed** tests. Some are skipped: they need files that are not in this repository (game text, recorded footage, the website's data), a graphics card switched on for tests, or they draw pictures you ask for yourself.

## Games and languages

A game is a data file, and a translation is a subtitle pack keyed to the game's own lines, delivered by a server. Kaption's server serves Polish packs for seven games, two of them in beta, for players who keep the game's text in English:

| Game | Publisher | Polish | Data file |
|---|---|---|---|
| Genshin Impact | HoYoverse | Live | [`genshin.json`](./games/genshin.json) |
| Honkai: Star Rail | HoYoverse | Live | [`starrail.json`](./games/starrail.json) |
| Zenless Zone Zero | HoYoverse | Live | [`zzz.json`](./games/zzz.json) |
| Wuthering Waves | Kuro Games | Live | [`wuwa.json`](./games/wuwa.json) |
| Arknights: Endfield | GRYPHLINE | Live | [`endfield.json`](./games/endfield.json) |
| Silver Palace | Elementa | Beta | [`silverpalace.json`](./games/silverpalace.json) |
| Neverness to Everness | Perfect World Games | Beta | [`nte.json`](./games/nte.json) |

In Arknights: Endfield, conversations, story scenes and radio calls are translated; the dialogue choices are not yet. The two betas came with 2.9.3: their story is translated, the choices are not, and their dialogue area is measured for 16:9 screens.

**Add a game.** A new game needs a manifest in `games/`, the game's dialogue text and a subtitle pack for its lines. [Bring a game to Kaption](./games/README.md#bring-a-game-to-kaption) walks through it. Open a [feature request](https://github.com/wojciechowskiapp/Kaption/issues/new?template=feature.yml) to do it with us, or point `ApiUrl` at your own server in a fork. The next game is chosen in [a vote](https://kaption.one/supported-games/#next-game); nothing on its list is promised.

**Another language.** The subtitle can be in any language a pack exists for. The game's text is matched best in English; the app also offers Japanese for Genshin Impact and Honkai: Star Rail. Kaption's own windows are in English and Polish (`GI-Subtitles/Resources/Strings.*.xaml`).

<details>
<summary><strong>How it compares with other game translators</strong></summary>

Most tools translate each line the moment it appears. Kaption looks the line up instead. Each project below is described as it describes itself on its own page (read in December 2026):

| Tool | Gets the text from | The translation comes from | You need | Made for | Licence |
|---|---|---|---|---|---|
| **Kaption** | the screen: the dialogue area for subtitles, an area you select for Ctrl+Q | a translation prepared for that line of the game's script, downloaded as a pack | a free account; the game's text in English (Japanese is also offered for Genshin Impact and Honkai: Star Rail) | any game that shows its dialogue as text, given a manifest, its script and a pack (a dialogue layout none of its speaker rules handles needs code); five are served today | AGPL-3.0 or commercial |
| [Translumo](https://github.com/ramjke/Translumo) | the screen (Windows OCR, EasyOCR) | machine translation as the line appears: Google Translate, DeepL or Yandex | nothing for Google; an API key for DeepL or Yandex; an Nvidia GPU for EasyOCR | "PC games, but works anywhere on the screen with any application" | Apache-2.0 |
| [LunaTranslator](https://github.com/HIllya51/LunaTranslator) | mainly a hook injected into the game's process; also the screen, and games in an emulator | "almost all translation engines, including large language model translation, offline translation" | pick the game's process and its line of text; an API key for online language models | visual novels; NS, PSP, PSV and PS2 games in an emulator | GPL-3.0 |
| [Textractor](https://github.com/Artikash/Textractor) | a hook it injects into the game's process | none built in: extensions send the text to Google, Bing or DeepL | attach it to the game's process; a hook code for engines it does not hook by itself | video games and visual novels, on Windows 7 or later and Wine | GPL-3.0 |
| [XUnity.AutoTranslator](https://github.com/bbepis/XUnity.AutoTranslator) | a plugin installed into the game | online machine translation (some services need a key), translators from other projects, or translation files you write | the plugin in the game's folder (BepInEx, MelonLoader or its own patcher) | games built on Unity | MIT |

**Where Kaption is different.** It never translates while you play: it finds the exact line in the game's script and shows a translation prepared for that line, so the wording is the same every time and across a quest. It reads only the screen: nothing is injected into the game and nothing is installed in its folder. (Translumo reads only the screen too, and XUnity.AutoTranslator can also use translation files written by hand.)

**Where the others are stronger.** They need no prepared script and no pack, and they work on almost any game in their range and in many language pairs at once, so a new game costs them nothing (whether they need a network or an API key depends on the translation engine you pick). For Kaption a new game costs a manifest, the game's script and a translation prepared for its lines, served from a server: that is the price of showing a prepared translation of the exact line.

</details>

## How this repository is developed

Kaption is built in a private repository, together with the website, the server and the tools that prepare the subtitle packs. This one is the public copy of the desktop app's source: **one commit and one tag per released version**, with the installer and a portable zip in the [GitHub release](https://github.com/wojciechowskiapp/Kaption/releases) and the changes in [CHANGELOG.md](./CHANGELOG.md).

Issues and pull requests are read. The next release replaces this branch, so a pull request is not merged here directly: if we take your change, it ships with the next version. Open an issue first for anything bigger than a small fix. The [contributing guide](./.github/CONTRIBUTING.md) has the details.

## Help and contact

- **Questions, ideas, or a chat with other players:** the [Kaption Discord](https://discord.gg/zUAbXEZktw).
- **First setup:** the [setup guide](https://kaption.one/setup-guide/) and the [FAQ](https://kaption.one/faq/).
- **A wrong Polish line in a game:** press **Ctrl+Shift+E** while Kaption runs and fix the last line you saw.
- **Something in the app is broken:** [open a bug report](https://github.com/wojciechowskiapp/Kaption/issues/new/choose). To share your logs privately instead, use **Report a problem** at the bottom of the app and email the file it makes to the address on [kaption.one/contact](https://kaption.one/contact/), never in a Discord channel.
- **A security problem:** [report it privately](https://github.com/wojciechowskiapp/Kaption/security/advisories/new), never in a public issue.
- **Anything else** (press, rights, your account): [kaption.one/contact](https://kaption.one/contact/).

## Licence

Kaption is dual-licensed under [AGPL-3.0](./LICENSE-AGPL) or a [commercial licence](./LICENSE-COMMERCIAL); [LICENSE](./LICENSE) explains which applies. Third-party components and their licences are listed in [THIRD_PARTY_LICENSES.txt](./THIRD_PARTY_LICENSES.txt).

## Credits

Kaption began as a fork of [qew21/Genshin-Subtitles](https://github.com/qew21/Genshin-Subtitles) (Apache-2.0), where the idea of reading the dialogue and looking it up in the game's text came from. Lines from Genshin Impact, Honkai: Star Rail and Zenless Zone Zero are matched against game data maintained by [Dimbreath](https://www.patreon.com/c/dimbreath/posts): [AnimeGameData2](https://gitlab.com/Dimbreath/animegamedata2), [turnbasedgamedata](https://gitlab.com/Dimbreath/turnbasedgamedata) and [ZenlessData](https://git.mero.moe/dimbreath/ZenlessData). If that work helps you too, please support it. Kaption is built on PaddleOCR, ONNX Runtime, OpenCV, Velopack and Sentry.

Kaption is independent and not affiliated with HoYoverse, Cognosphere, miHoYo, Kuro Games, GRYPHLINE, Elementa or Perfect World Games.
