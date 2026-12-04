# VN Hook Translator

Translates Japanese visual novels while you play. It hooks the game's text with LunaHook, sends each new line to an AI or machine translator, and either puts the translation back into the game or draws it over the game window.

Enjoy.

![The translation drawn in a box over the game](docs/images/overlay-box.png)

## Getting started

1. Download `VNHookTranslator.zip` from [Releases](../../releases) and unzip it anywhere you can write to.
2. Run `VNHookTranslator.exe`. It needs Windows 10/11 x64, .NET Framework 4.8 and the WebView2 runtime (both come with Windows 11).
3. Start your game, then press **Hook game** on the **Live** page and pick the game.
4. Advance the text once in the game. Lines start showing up on the Live page.
5. If nothing is translated, open **Text hooks** and tick the thread that carries the dialogue.

Your settings and translation files are kept in the `data` folder next to the exe.

## Features

### Welcome

![Welcome page with the Box and Hooking presets](docs/images/welcome.png)

- Shown when the app opens, with everything easing in: where to get started, and two presets. **Box preset** draws translations in a box over the game (the game never waits). **Hooking preset** replaces all the text inside the game. The Box preset has an **Include learning mode** switch, which also turns on the Learning page's reading aids in the game. It goes away once you open any other page.

### Live

![Live page: the line on screen and recent lines](docs/images/live.png)

- Shows the line currently on screen and a list of recent lines with their status (translating, done, failed), original and translation.
- **Hook game / Unhook**, and **Auto-hook**, which reattaches to the last game when it starts.
- Quick switch for **Change text in game**.

### Learning

![Learning page: furigana, word colours, a word card and the explanation of its type](docs/images/learning.png)

- Read the Japanese yourself. The line on screen and the lines before it are split into words, with **furigana** (the reading in small kana over the kanji only, e.g. 送(おく)って), and every word is **coloured by its type** (nouns, names, verbs, adjectives, adverbs, particles, auxiliaries…). A colour legend is on the page.
- **Hover any word** to see its reading, its type in English, its conjugation (e.g. "continuative, sound change before て/た · godan"), its dictionary form with reading, and **what it means in this line**.
- Readings and word types come from **UniDic 2.1.2**, a Japanese dictionary that ships with the app in the `unidic` folder. They work offline and cost nothing. The app reads UniDic with its own built-in MeCab-compatible word splitter, so nothing else has to be installed or downloaded.
- Meanings come from your AI model (Claude, or an AI model via API, as the engine or the fallback). The first word you hover in a line asks about every word of that line in one request, so the rest are instant. DeepL, Google and Microsoft can't do this; readings and word types still work with them.
- **Look up every new line**: meanings are fetched as each line arrives, so hovering is always instant (one request per line).
- **Hide the translation**: try reading the line first, then click the translation to show it.
- **Hover the word type** in a word's card (e.g. "Particle · sentence ending (tone)"), or any entry of the colour key, for a short explanation of what that type is, with examples.
- The word card opens below the word, or above it when there's no room below; it never goes past the window's edge.
- **Apply to game** (Overlay mode): the overlay box over the game shows the Japanese line the same way (furigana and word colours, following the switches above) with the translation under it. Hover a word in the game to get its card, drawn in the overlay box's own style (colour, background, blur, outline). The card sits above the word, or below it when there's no room. With **Hide the translation** on, hover the bottom of the box in the game to show the translation.
- A line the game draws again shows only once.

!["Apply to game": the overlay box shows the Japanese with furigana and colours; hovering a word shows its card](docs/images/learning-in-game.png)

### AI engine

![AI engine page: main engine, fallback, test and the Claude login](docs/images/engine.png)

- **Translate with** one engine, and **If it fails, use** a second one as a fallback (e.g. Claude first, Google when Claude's usage limit runs out).
- **Test** button to try the main engine or the fallback on a sentence without saving anything.
- Engines:
  - **Claude** (through the Claude CLI and your Claude plan): pick the model (Haiku, Sonnet, Opus, Fable or any model name) and the thinking effort. Shows login status and plan usage.
  - **AI model via API**: any OpenAI-compatible service. Presets for Ollama, LM Studio and llama.cpp (local, free, offline), Google Gemini, Groq, OpenRouter, or a custom URL. Fetch the model list, set the temperature. Each preset keeps its own key.
  - **DeepL** (free API key, 500,000 characters a month).
  - **Google Translate** (no setup).
  - **Microsoft Translator** (free Azure key, 2 million characters a month).
- AI engines get your game notes and the previous lines as context, DeepL gets the previous lines, Google and Microsoft only the line.

### Translator
- **Translate into** any language.
- **Translate new lines with AI**: untick to only use lines already in the translation file.
- **Context lines**: how many earlier lines (with their translations) are sent along with each new line.
- **Parallel requests**: how many lines are translated at once.
- **Game notes**: character names, genders, terms and style rules for this game. Sent with every line, saved in the game's translation file and included in exports.

### In-game text

![In-game text page: how translations appear in the game](docs/images/ingame.png)

- **Change text in game**: replace the game's own text with the translation. Off means the game keeps its text and never waits.
- **Show in game**:
  - Translation only
  - Original + translation
  - Translation + original
  - Original only (no replacement)
  - **Overlay**: the game keeps its own text and never waits; the translation is drawn in a click-through box over the game window. Use this for games that lag when their text is replaced.
- **Wait for translation**: how long the game waits for a new line before showing the original (the line is still translated and saved).
- **Wrap every N characters**, so English words don't get split across lines.
- **Overlay settings** (shown when Overlay is picked): font, position (bottom, middle, top), distance from the edge, width, text size (scales with the game window), text alignment (left by default, so it lines up with the game's text), text colour, background opacity, text outline, and showing the original line above the translation. The game's own line breaks are ignored; the box wraps the translation itself.
  - **Text speed**: the translation types itself out, in characters per second (0 = all at once). The lines don't re-wrap while it types.
  - **Animate box bounding**: the box glides and resizes to its new place instead of snapping.
  - **Find the text box automatically**: watches the game while you read and learns where its dialogue appears (the part of the picture that changes with every new line), then puts the box right over the game's own text. It works with any engine (it only looks at the picture), needs a few lines to learn, remembers the spot for each game, and has a **Find again** button. Until it finds the box, the manual position is used.
    - The box is sized to the current line's own text: it covers the Japanese, and is only as wide as the translation needs, never past the end of the game's text area.
    - It skips what can't help (scene changes, Ctrl skipping) and ignores pictures beside the text, like the speaker's face in a corner of the text box.
    - It also finds the game's **name box**, and the box hides while the game shows no dialogue (for example during a choice).
  - **Choices**: when a choice menu appears (2–5 options centred above each other), each option gets its own box with its translation, if the hook sent the options' text.
  - **Blur behind the box**: blurs the game behind the box like frosted glass instead of a plain fill, so it blends in with the scene (needs Windows' transparency effects on).
- **Game font** and **Scale text size** for replaced text.
- **Stop translating while Ctrl is held**: skipping with Ctrl doesn't spend requests. Lines already translated still show.
- **Character names**: a per-game list of `Japanese = English` names (several spellings: `愛実, あいみ = Aimi`).
  - Lines that are only a name (the game's name box) are swapped for the English name right away, with no request. With **Replace names in the game** on, this happens in every mode, even in Overlay mode or with Change text in game off.
  - The thread that carries the name box is found by itself (it only ever sends names) and marked "name box" on the Text hooks page. When the hook can't replace it, Overlay mode covers the game's name box with a small box showing the English name; names not in the list are translated once and remembered.
  - The translator always spells these names this way in the dialogue too (AI engines get the list; Google, DeepL and Microsoft get the names swapped in before translating).
  - Saved with the game's translation file and included in exports.

### Translations
- Every line in the game's translation file, with who translated it.
- Double-click a translation to edit it.
- **Retranslate** or **Delete** selected lines.
- **Import** a translation file (merges, and asks what to do with conflicts) and **Export** one to share. Exports include the game notes and chosen hooks, never your API keys.
- Lines already in the file show up instantly in the game, with no request.

### Text hooks
- Lists the game's text threads with how many lines each has, the last text and the hook code.
- Tick the dialogue thread. Threads that can be replaced in the game are translated there; others only on the Live page (or the overlay).
- Text sent several times over by the hook (「「真真…, 愛実愛実…) is cleaned up. Name-box threads are tagged "name box".
- LunaHook's in-game hooks are picked automatically the first time you hook a game. Your choice is remembered per game.
- **Custom hook code**: insert a hook code by hand.

### Automation

![Automation page: mode, collect pace and the LCTRL skip option](docs/images/automation.png)

Plays the game by itself so every line gets translated, e.g. to build a full translation file before you read.
- Modes:
  - Translate in the game as it plays
  - Read-only: translate in the background
  - Collect first, translate at the end (fastest, no lag, far fewer requests, sent in batches)
  - Read silently without playing (you play, it collects)
- Collect pace and lines per batch request, and a **Translate them** button for collected lines.
- **Use LCTRL instead** (collect mode): holds Left Ctrl so the game skips through everything by itself instead of being clicked line by line. It assumes the game uses Left Ctrl to skip, so it may not work in every game. Keys only reach the window in front, so keep the game in front; Ctrl is let go the moment another window is in front, so typing elsewhere is safe. At a choice it lets go, picks an option and carries on.
- **Mute program** (Windows volume mixer) and **Hide program**, which darkens the game and hides lines in the app so you don't spoil yourself. Adjustable dimness.
- Pause per line, and finish after N seconds without new text.
- **Choices**: the options are found in the picture of the game (up to 5, numbered top to bottom) and clicked directly. Pick the top, bottom or a random option, or **a new route each run**.
- **Route log**: every run logs the option it picked at each choice (e.g. 1 → 3 → 1) and whether it reached the end. With "a new route each run", each run takes a route no run has taken yet (2 → 1 → 1, then 1 → 2 → 1 …) until every route has been played to the end. Start each run from the same place so the choices line up. The log is kept per game and can be cleared.
- **Wait out usage limits**: if the AI's usage limit runs out, wait for it to reset and carry on.
- Saves the JSON every 25 new lines and when the run ends.
- Clicks go straight to the game window, so you can keep using your PC. Don't close or minimise the game.

### Log
- Everything the program does: hooking, threads, engine errors, saves. **Copy** and **Clear** buttons.

## Building from source

Needs Visual Studio 2022 or newer (or the Build Tools) for the C# compiler. Then, in PowerShell:

```powershell
.\build.ps1                                       # builds into .\dist
.\build.ps1 -Out .\release\VNHookTranslator -Zip  # release folder plus VNHookTranslator.zip
```

- `src` holds the C# code; `src\ui` holds the interface (HTML, CSS, JS) shown in WebView2.
- `lib\luna` holds the LunaHook binaries and `lib\webview2` the WebView2 DLLs. Use `-LunaDir <folder>` to build with another LunaHook copy.
- The UniDic dictionary for the Learning page is downloaded once by `build.ps1` into `deps\unidic` (46 MB download, about 260 MB unpacked; not in the repository) and copied into `unidic` next to the exe. UniDic is made by the UniDic Consortium and used under its BSD licence (its `BSD` and `COPYING` files ship with it).
