# The app's folders

`Kaption.exe` is built from here. [How Kaption works](../docs/ARCHITECTURE.md) follows one line of dialogue through these
folders; this page says what each one is for.

| Folder | What it does |
|---|---|
| `App.xaml.cs` | Start-up: one copy at a time, settings, sign-in, the update check, then the windows |
| `Views/` | Windows and pages. `MainWindow` is the subtitle overlay and the reading loop, `SettingsWindow` the app's window; both are split into files by subject (`MainWindow.AutoStart.cs`) |
| `Views/Shell/` | The frame around the pages: menu, cards, state messages, motion |
| `Themes/`, `Resources/` | Colours, styles, icons and the two string files, English and Polish |
| `Models/`, `Common/` | Shared data types and small helpers |
| `Core/` | Settings, logging, the tray icon, shortcuts, reused picture buffers |
| `Services/` | Everything that is not a window, one folder per subject (below) |

## Services

**From the screen to the subtitle**

| Folder | What it does |
|---|---|
| `Capture` | Copies the dialogue area from the screen and blacks out Kaption's own windows |
| `Detection` | Finds the game's window, places the dialogue area and follows it |
| `OCR` | Decides when to read, prepares the picture, tells the speaker's name from the line |
| `Translation` | Finds the game's own line and its translation, keeps the packs up to date |
| `Rendering` | Size, place and look of the subtitle |
| `Games` | Reads the manifests in `games/` |
| `Text`, `Validation` | Player names in a line; a subtitle that would cover the dialogue |

**Around the subtitle**

| Folder | What it does |
|---|---|
| `QuickTranslate` | Ctrl+Q: read and translate an area the player selects |
| `Community` | Fixes players send and share |
| `Hints`, `Notices` | The small card in the game, notices by the clock, what is new |
| `Characters`, `Cards`, `Codes`, `Today`, `Guess`, `Chat` | Character pages, the build card, gift codes, today's events, the daily puzzle, the players' chat |
| `Assist`, `Stamina` | Optional readers of other numbers on the screen, off until switched on |
| `Study` | Collects the lines of a session for a lesson, when the player asks for one |
| `Answers` | Matching the player's dialogue choices; not used by the app yet |

**The app itself**

| Folder | What it does |
|---|---|
| `Network`, `Security` | Calls to the server, sign-in, file protection |
| `Update`, `Startup`, `Data` | Updates, one copy at a time, starting with Windows, where files live |
| `Diagnostics`, `Observability`, `Usage` | The diagnostic file, crash reports and usage counts, off until the player agrees; play statistics for the player's own account, on until they switch them off |
| `Automation`, `Experiments`, `Referrals` | Starting with the game, switches for trials, invitations |
