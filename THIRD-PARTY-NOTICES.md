# Third-party notices

This project's own code and assets (including the `WolHud` icons) are licensed under the MIT
License - see [LICENSE](LICENSE). It also redistributes the component below.

## LiteNetLib 0.9.5.2

`WolMultiplayer/lib/LiteNetLib.dll` (and every release zip) contains LiteNetLib,
https://github.com/RevenantX/LiteNetLib, used for the UDP network transport.

```
MIT License

Copyright (c) 2020 Ruslan Pyrch

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

## Steamworks.NET 2025.165.0

The separate Windows x64 bridge uses the paired managed wrapper and Steam API
redistributable from https://github.com/rlabrecque/Steamworks.NET/releases/tag/2025.165.0.
Steamworks.NET is MIT licensed; its complete notice is in
`WolSteamBridge/lib/LICENSE.txt`, also copied to `WolDuo/Steamworks.NET-LICENSE.txt`
in the package. Source archive and binary hashes are in `WolSteamBridge/lib/README.md`.
This SDK never replaces the game's original native Steam DLL.

## Packaged loader and runtime

The standalone Duo ZIP includes BepInEx 5.4.23.2 from
https://github.com/BepInEx/BepInEx/releases/tag/v5.4.23.2
(archive SHA-256 `F752CE4E838F4C305B9DA1404B6745F2CFF23B8BFD494F79F0C84D0A01F59B46`).
Its MIT license is included as `licenses/BepInEx-LICENSE.txt`.
An existing BepInEx 5 core is preserved by the installer.

The bridge is published with the Microsoft .NET 8 Windows x64 runtime.
The .NET license is included as `licenses/dotnet-LICENSE.txt`; source and notices
are available at https://github.com/dotnet/runtime.

## Not redistributed

The following are referenced at build time from **your own installation** and are never
included in this repository or in releases:

- *Wizard of Legend* game assemblies (`Assembly-CSharp.dll`, Unity, Rewired) - owned by their
  respective copyright holders. This project is an unofficial fan mod and is not affiliated with
  or endorsed by the developers or publishers of Wizard of Legend.

`WolMultiplayer/lib/System.Runtime.Serialization.dll` is a minimal stub built from this
repository's own source (`WolMultiplayer/lib/SrsStub/`, MIT); it exists only to satisfy a
reference inside LiteNetLib on the game's .NET 3.5 runtime.
