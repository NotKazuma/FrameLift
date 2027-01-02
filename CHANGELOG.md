# Changelog

The release build uses the section for its version as the release notes, and the app shows them on its Updates page.

## 0.4.0

**New Performance page**
- FPS test for Boost: turns Boost off and on by itself while you play, then tells you if it really helps that game or if the difference is just normal variation
- Before and after test for any setting or tweak, with a button to undo what you changed if it did not help
- Game history: FPS, 1% low, CPU and GPU temperatures and throttling for every boosted session, and a note when a game runs slower than usual. It stays on your PC
- FPS measuring is now set up with one button

## 0.3.0

**A proper installer and updates inside the app**
- FrameLift-Setup installs to Program Files, adds a Start menu entry, can start FrameLift in the tray at sign-in, and uninstalls from Windows Settings
- Updates page: looks for a new version once a day (you can turn that off), shows what is new, and installs it with one click
- Each update is checked against the checksum GitHub lists for it before it runs

**New pages**
- Games: finds your Steam, Epic and GOG games and changes their settings files safely, with NVIDIA driver profile tweaks
- Scaler (experimental): its own frame generation and upscaling. Not yet checked in real games
- Profiles, Memory and a much deeper Cleanup, including a big-file finder for every drive

**Better**
- New red and black look
- Choose which apps to boost, and chat apps such as Discord stay responsive while boosting

Windows SmartScreen warns about the installer because it is not code-signed: choose More info, then Run anyway.
