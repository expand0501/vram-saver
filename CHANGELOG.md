# VRAM Saver changelog

## 1.0.0 (2026-12-28)
First public release. The same program as 0.1.3, with a new version number.

## 0.1.3 (2026-12-27)
All findings of three code reviews are fixed.

Packs
- A mod that was updated while VRAM Saver is open is read again before its pack is made. No more garbage textures.
- VRAM Saver stops when the game is started during a run.
- One locked file, a damaged pack or a full disk no longer spoils the rest of a run; finished packs stay listed.
- A renamed pack is found and used again. A second pack of the same mod is shown and can be switched off.
- Textures the encoder failed on are tried again, with a "Try again" button. Before, they stayed uncompressed without a word.
- Packs with nothing left in them are deleted. Before, some asked for an update forever.
- Data for shaders (Atmospherics' color table) is never changed. Interface pictures outside the `ui` folder are protected.
- 16K textures: Balanced now goes down to 4K, like Light.
- Files a player put into a pack stay, even with the same size as ours.

MO2
- A pack that is off although its original is on is shown, with "Enable" and "Leave off".
- Make packs offers to switch off packs of mods that are not ticked any more, or in which the settings change nothing.
- Mods folders with Cyrillic letters, and textures in MO2's Overwrite folder, are recognised.

Window
- Settings are also kept in `%APPDATA%\VRAM Saver`, so a new version in a new folder starts with them. A damaged file is reported.
- A warning when "Texture detail" is lowered in the game: the game then shrinks the textures itself, too.
- Clearer texts: what Light does with 6K, what can go wrong with interface pictures and maps, results of runs that failed.
- The suggestion counts textures that spilled into normal RAM. The size of the card is right after a card swap.
- Closing the window during a run now closes it after the current files. Cancelling a preview shows no error. Column titles stand above their numbers.

## 0.1.2 (2026-12-27)
- List: new column "Saves" with the saving in MB or GB, next to the percentage. It can be sorted like the others.
- The line between the list and the right pane can be dragged; the width is remembered. Double-click: the usual width.

## 0.1.1 (2026-12-26)
- List: sort by any column, search by name, "Recommended ticks", one row per mouse wheel step, tooltip that says why a mod
  is not ticked.
- Presets show what each one saves. After the first measurement VRAM Saver suggests one.
- Measuring in MB, with textures that spill into normal RAM; the second press is called "Measure again".
- My packs: remove packs.
- Preview from 2 and 4 times farther away.
- Reticles with unusual names (chevron, dot, EOTech) and scope glass are protected too.
- The names of the packs are shown before and after making them. "Copy report" with a tooltip.
- Settings: save to and load from a file, check for updates.
- The log says how long reading, making and checking took.

## 0.1.0 (2026-12-26)
First test build: presets and custom limits, packs per mod, optional compression, preview, placing in MO2 with backup and
undo, pack checks, VRAM measuring, English and Russian.
