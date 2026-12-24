# Third-party notices

Periphery's own license is in [LICENSE.md](https://github.com/charles8051/periphery/blob/main/LICENSE.md). This file
covers third-party material in this repository and its packages. NuGet dependencies are delivered from upstream under
their own licenses and are not listed.

## Treehopper SDK

Parts of these packages are ported from the
[Treehopper SDK](https://github.com/treehopper-electronics/treehopper-sdk), re-expressed as C# and changed:

- `Periphery.Treehopper`: the wire protocol, its byte values and packet shapes.
- `Periphery.Treehopper.Libraries`: the peripheral drivers that follow the SDK's `Treehopper.Libraries`.
- `Periphery.Bootloader.Efm8.Usb`: the upload loop, from `FirmwareUpdateDevice.cs`.

The firmware source in `src/Periphery.Treehopper/firmware/Treehopper-EFM8` is copied from the SDK's `Firmware-EFM8`
and modified. The files named in the next section have their own terms.

    MIT License

    Copyright (c) 2017 Treehopper Electronics, LLC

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

## Silicon Labs EFM8 bootloader tools

`Periphery.Bootloader.Efm8.Usb` contains code derived from the tools in Silicon Labs' AN945SW package, Copyright (c) 2015
by Silicon Laboratories Inc. All rights reserved.

- `Efm8BootRecordGenerator.cs` is a modified C# port of `hex2boot` 1.10.
- `Efm8BootloaderUploader.cs` follows `efm8load.py`.

They are not the original software. The package's Python sources, including `efm8load.py`, are under the
[Silicon Labs software license agreement](http://developer.silabs.com/legal/version/v11/Silicon_Labs_Software_License_Agreement.txt),
which limits their use to systems that contain Silicon Labs products. The package gives no separate terms for `hex2boot`.

## Silicon Labs and Keil files in the Treehopper firmware

These files are in the repository only. No NuGet package contains them. All are under
`src/Periphery.Treehopper/firmware/Treehopper-EFM8`.

- Files that carry a Silicon Laboratories Inc. copyright notice, mainly under `lib/`, are covered by the
  [Silicon Labs software license agreement](http://developer.silabs.com/legal/version/v11/Silicon_Labs_Software_License_Agreement.txt).
  It limits their use to systems that contain Silicon Labs products.
- `src/SILABS_STARTUP.A51` is part of the C51 compiler package, Copyright (c) 1988-2005 Keil Elektronik GmbH and Keil
  Software, Inc.

Periphery's license does not apply to these files.

## probe-rs and Open-CMSIS-Pack

`Periphery.DebugProbe.StLink` and `Periphery.DebugProbe.AlgorithmGen` have their own notices in
[`src/Periphery.DebugProbe.StLink/THIRD-PARTY-NOTICES.md`](https://github.com/charles8051/periphery/blob/main/src/Periphery.DebugProbe.StLink/THIRD-PARTY-NOTICES.md).
