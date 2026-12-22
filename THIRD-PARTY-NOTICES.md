# Third-party notices

BetterTablet uses the following third-party components.

## OpenTabletDriver.Configurations and OpenTabletDriver.Plugin

- Version 0.6.8.1, by the OpenTabletDriver contributors (InfinityGhost, X9VoiD and others)
- Source: <https://github.com/OpenTabletDriver/OpenTabletDriver>
- License: **LGPL-3.0-or-later**. The texts are in [licenses/LGPL-3.0.txt](licenses/LGPL-3.0.txt), and the GPL they build on is in [licenses/GPL-3.0.txt](licenses/GPL-3.0.txt).

BetterTablet uses these libraries for OpenTabletDriver's tablet database (tablet identifiers, sizes, init sequences) and its report parsers.
They are **not modified**. The release builds ship them as separate files next to `BetterTablet.exe`: `OpenTabletDriver.Configurations.dll` and `OpenTabletDriver.Plugin.dll`.
You may replace them with your own build of a compatible version, as the LGPL allows.

## HidSharp

- Version 2.6.4, Copyright 2010-2025 James F. Bellinger
- <https://software.seekye.com/hidsharp>
- License: **Apache License 2.0**. The text is in [licenses/HidSharp-LICENSE.txt](licenses/HidSharp-LICENSE.txt).

## Newtonsoft.Json

- Copyright © James Newton-King
- <https://www.newtonsoft.com/json>
- License: **MIT**. It is a dependency of the OpenTabletDriver libraries.

## JetBrains.Annotations

- Copyright © JetBrains
- License: **MIT**. It is a dependency of OpenTabletDriver.Plugin.

## System.ComponentModel.Annotations

- Copyright © .NET Foundation and contributors
- License: **MIT**. It is a dependency of OpenTabletDriver.Plugin.

---

BetterTablet is not affiliated with or endorsed by ppy (osu!), Wacom or the OpenTabletDriver project.
