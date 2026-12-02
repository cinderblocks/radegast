```
██████╗  █████╗ ██████╗ ███████╗ ██████╗  █████╗ ███████╗████████╗    
██╔══██╗██╔══██╗██╔══██╗██╔════╝██╔════╝ ██╔══██╗██╔════╝╚══██╔══╝    
██████╔╝███████║██║  ██║█████╗  ██║  ███╗███████║███████╗   ██║       
██╔══██╗██╔══██║██║  ██║██╔══╝  ██║   ██║██╔══██║╚════██║   ██║       
██║  ██║██║  ██║██████╔╝███████╗╚██████╔╝██║  ██║███████║   ██║       
╚═╝  ╚═╝╚═╝  ╚═╝╚═════╝ ╚══════╝ ╚═════╝ ╚═╝  ╚═╝╚══════╝   ╚═╝     
```
Radegast Metaverse Client (http://radegast.life/)

[![License: LGPL v3](https://img.shields.io/badge/License-LGPL%20v3-blue.svg)](https://github.com/cinderblocks/radegast/blob/master/LICENSE.txt)
[![Latest version downloads](https://img.shields.io/github/downloads-pre/cinderblocks/radegast/latest/total)](https://radegast.life/downloads/)  
[![Tests](https://github.com/cinderblocks/radegast/actions/workflows/test.yml/badge.svg)](https://github.com/cinderblocks/radegast/actions/workflows/test.yml)  
[![Commits per month](https://img.shields.io/github/commit-activity/m/cinderblocks/radegast)](https://www.github.com/cinderblocks/radegast/)  
[![ZEC](https://img.shields.io/keybase/zec/cinder)](https://keybase.io/cinder) [![BTC](https://img.shields.io/keybase/btc/cinder)](https://keybase.io/cinder) 

## Getting started

Radegast is a virtual world client compatible with Second Life and OpenSimulator.
Its main purpose is to provide an alternative client to Linden Lab derived virtual world viewers.
There is a strong focus on accessability and non-3D interaction.

This repository builds two clients:

* **Radegast** (aka "Legacy") - the original WinForms client, Windows-only.
* **RadegastVeles** (aka "Veles") - a cross-platform Avalonia-based rewrite, for Windows, macOS, and Linux.

### Prerequisites

Radegast (Legacy) requires .NET Framework 4.8 or compatible Mono version to build and run.

RadegastVeles (Veles) requires the .NET 10 runtime and builds/runs on Windows, macOS, and Linux.

### macOS notes

The macOS build of Veles is ad-hoc signed (no Apple Developer ID certificate, no notarization),
since a signing certificate isn't currently available for this project. macOS will show a
"cannot verify the developer" / "unidentified developer" warning on first launch. To run the app:
right-click (or Control-click) the app in Finder and choose **Open**, then confirm in the dialog
that appears. On some macOS versions Gatekeeper's quarantine flag blocks the app outright instead
(it quits immediately, or prints "Permission denied" from a terminal); if that happens, clear the
flag once per download:

    xattr -dr com.apple.quarantine /Applications/RadegastVeles.app

Alternatively, the `.tbz` archive on the same release runs without this step if you extract it
with command-line `tar` rather than by double-clicking. See the
[Veles User Guide](docs/VelesUserGuide.md#macos) for details.

### Documentation

See [docs/](docs/README.md) for the Veles user guide, plugin catalog, and
plugin developer guide.

### Contributing

Pull requests are nice. Try not to be a dick, and we will all get along just fine.

## Authors

### Project founder:

* **Latif Khalifa**

### Current maintainer and lead developer:

* **Cinder Roxley** (email cinder sdf.org)

### Contributors:

* **nooperation**
* **Luminous Luminos**

### Alumni Contributors:

* **Douglas R. Miles**
* **Mojito Sorbet**
* **Robin Cornelius**
* **Revolution Smythe**

## License

**Radegast Metaverse Client**
* Copyright © 2009-2018, Radegast Development Team
* Copyright © 2017-2026, Sjofn, LLC.
* All rights reserved.

 Radegast is free software: you can redistribute it and/or modify it under the terms of the GNU Lesser General Public License as published by the Free Software Foundation, either version 3 of the License, or (at your option) any later version.

 This program is distributed in the hope that it will be useful, but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE. See the GNU General Public License for more details.

## Contributors

<a href="https://github.com/cinderblocks/Radegast/graphs/contributors">
  <img src="https://contrib.rocks/image?repo=cinderblocks/Radegast" />
</a>

## Acknowledgments

Based on SLeek
Copyright © 2006-2008, Paul Clement (a.k.a. Delta)
All rights reserved.

PrimMesher
Copyright © 2010 Dahlia Trimble
http://forge.opensimulator.org/gf/project/primmesher/

CoreJ2K
Copyright © 2024-2025 Sjofn LLC

AIMLBot
Copyright © 2006 Nicholas H.Tollervey (http://ntoll.org)

CommandLineParser
Copyright © 2005 - 2015 Giacomo Stelluti Scala & Contributors

CSAT Library
Copyright © 2011 mjt

log4net
Copyright © 2004-2024 Apache Software Foundation

Ogg Vorbis
Copyright © 2002, Xiph.org Foundation

OpenTK 3D
Copyright © 2006-2014 Stefanos Apostolopoulos <stapostol@gmail.com> for the Open Toolkit library.

MemoryPack
Copyright © 2022 Cysharp, Inc.

SkiaSharp
Copyright © 2015-2016 Xamarin, Inc.

SmartIrc4net
Copyright © 2003-2005 Mirco Bauer
http://www.meebey.net/projects/smartirc4net/

XmlRpcCore
Copyright © 2020-2024, Sjofn LLC.

zlib.net
Copyright © 1996-2017 Greg Roelofs, Jean-loup Gailly and Mark Adler.

Artwork files are licenced under the
Creative Commons Share and Share Alike 3.0
Copyright © 2002-2009 Linden Research Inc.
