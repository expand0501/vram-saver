# VRAM Saver

A small Windows program for S.T.A.L.K.E.R. Anomaly G.A.M.M.A. players. It makes smaller copies of the large textures of
your installed mods and puts them into separate Mod Organizer 2 mods ("packs"), one per source mod, so the game needs
less VRAM. The original mods are only read. [На русском](#vram-saver-по-русски)

**Download:** [latest release](https://github.com/expand0501/vram-saver/releases/latest)

## How to use it
1. Start the exe and choose your MO2 profile.
2. Pick a preset (Light, Balanced, Strong or Custom) and check the ticked mods.
3. Close the game and MO2, then press **Make packs**.
4. Start the game and see how it looks.

## Good to know
- Preview the biggest textures, put textures or folders on the **Never change** list.
- UI, maps, sky, loading screens, scopes and reticles are protected by default.
- **Measure** shows the VRAM in use before and after.
- **My packs** finds outdated, misplaced or damaged packs, undoes the MO2 change and removes packs.
- Packs contain only textures: add or remove them at any point of a playthrough.
- Windows 10 or 11 and MO2. English and Russian. The exe is not signed, so Windows may warn you the first time
  (More info → Run anyway).
- You make the packs yourself because the textures belong to their authors.

## Building from source
Uses the C# compiler that ships with Windows; nothing to install.

```powershell
powershell -ExecutionPolicy Bypass -File build.ps1
```

Tests: `build.ps1 -Findings`, `-Fuzz 60`, `-Test -Mods "<MO2 mods folder>"`.

## Credits
Compression is based on [ATAK](https://github.com/noisethanks/atak) by **mrchocolate**, used with permission.
Encoder: [Texconv](https://github.com/matyalatte/Texconv-Custom-DLL) by matyalatte with Microsoft DirectXTex; license
texts in `third_party/atak/licenses`.

## VRAM Saver по-русски

Небольшая программа для Windows для игроков S.T.A.L.K.E.R. Anomaly G.A.M.M.A. Она делает уменьшенные копии крупных
текстур из ваших модов и складывает их в отдельные моды Mod Organizer 2 («наборы»), по одному на каждый исходный мод,
чтобы игре требовалось меньше видеопамяти. Оригинальные моды только читаются.

**Скачать:** [последняя версия](https://github.com/expand0501/vram-saver/releases/latest)

1. Запустите программу и выберите профиль MO2.
2. Выберите пресет (Слабый, Средний, Сильный или Свой) и проверьте отмеченные моды.
3. Закройте игру и MO2, нажмите **Создать наборы**.
4. Запустите игру и посмотрите, как всё выглядит.

Наборы можно добавлять и удалять посреди прохождения: в них только текстуры. Нужны Windows 10 или 11 и MO2. Программа не
подписана, поэтому Windows может предупредить при первом запуске (Подробнее → Выполнить в любом случае).
