# EyeRest Blink Twice — v1.7.2

> Released: December 2026
> Builds on **v1.7.1** — https://github.com/rockyway/eye-rest/releases/tag/v1.7.1

A small fix release for Windows, macOS and Linux.

---

## Highlights

- **The "Eye Rest Starting Soon" warning follows your popup position** — set Popup Position to Right Middle (or any other spot) and the warning now appears there too, instead of always in the top-right corner.

---

## What changed

### Warning popup ignored the Popup Position setting

The eye rest warning that counts down before a reminder was always drawn in the top-right corner, whatever you picked under Eye Rest Configuration → Popup Position. It now uses the same position as the eye rest popup itself, so the warning and the reminder show up in the same place. If you keep the top-right of your screen clear, the warning no longer covers it. The break warning already worked this way.

---

## Install & Update

- **New install:** download for your platform from the release assets below: Windows
  (`EyeRest-win-Setup.exe`), macOS (`EyeRest-osx-Setup.pkg`) or Linux (`EyeRest.AppImage`). You
  can also get them from https://eyerest.net.
- **Existing users:** the app updates itself. Open **About → Check for Updates**, or wait for the
  silent update on next launch.
