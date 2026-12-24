# EFM8 boot records: behavior

This describes what `Efm8BootRecordGenerator` and `Efm8BootloaderUploader` in `Periphery.Bootloader.Efm8.Usb` must do.
Both were implemented from this document. The factory bootloader protocol itself is described in Silicon Labs' public
application note AN945.

## Record format

A boot-record stream is a sequence of frames:

| Offset | Size | Content |
|---|---|---|
| 0 | 1 | `0x24` (`$`) |
| 1 | 1 | Number of bytes that follow this one |
| 2 | 1 | Command |
| 3 | n | Payload. Multi-byte values are big-endian. |

| Command | Byte | Payload |
|---|---|---|
| Identify | `0x30` | 16-bit identity value |
| Setup | `0x31` | 16-bit flash keys `0xA5F1`, then the 8-bit bank |
| Erase | `0x32` | 16-bit address, then optional data. Erases the page at the address, then writes any data. |
| Write | `0x33` | 16-bit address, then data |
| Verify | `0x34` | 16-bit first address, 16-bit last address (inclusive), 16-bit CRC |
| Lock | `0x35` | 16-bit lock value |
| RunApp | `0x36` | 16-bit option. `0x0000` runs the application. |

The CRC is CRC-16/XMODEM: polynomial `0x1021`, initial value 0, no reflection, no final XOR.

## Flash maps

Each map lists writable regions. The end address is exclusive.

| Map | Start | End | Page size |
|---|---|---|---|
| `Bb2` | `0x0000` | `0x3DFF` | 512 |
| | `0xF800` | `0xFBBF` | 64 |
| `Ub1` | `0x0000` | `0x3A00` | 512 |
| | `0xF800` | `0xFBBF` | 64 |
| `Sb2` | `0x0000` | `0xF7FF` | 1024 |
| `Default` | `0x0000` | `0xFBFF` | 512 |

The byte at an end address is never written as part of that region. On some parts it is a flash lock byte: the EFM8BB2 reference manual puts the
data lock byte at `0xFBBF` and the code lock byte at `0xFBFF`. Writing one can lock the part permanently.

`Start` and `Top` in the options narrow every region. `Start` is inclusive and `Top` is exclusive. Image bytes outside
the narrowed regions are ignored.

**The EFM8UB1 bootloader.** The part's USB bootloader occupies `0x3A00`-`0x3FFF` and rejects writes there. A flash that
reached it would fail partway and leave the board with no application. If a `Ub1` image has data in that range, within
`Start` and `Top`, every method that takes the image throws `Efm8BootFormatException`.

## A flash stream (`FromImage`, `FromIntelHex`)

The records are, in order:

1. One Identify per identity value in the options.
2. One Setup, with the bank.
3. For each region that has image data, in map order: the data records, then one Verify.
4. The held-back reset byte, when it applies.
5. One Lock, if the options carry a lock value. The default is none. A lock can permanently disable bootloader writes.
6. One RunApp, unless `Wait` is set.

Data records for a region:

- They cover a contiguous span. It starts at the first address of the page that holds the region's lowest image byte.
  It ends at the region's highest image byte. Addresses in the span with no image byte carry `0xFF`.
- Each carries up to 128 bytes, or up to one page if the page is smaller. Only the last can be shorter.
- At the start of a page, the erase mode decides the form. `WithData`: one Erase carrying the data. `Separate`: an Erase
  with no data, then a Write. `None`: a Write.
- Elsewhere in a page they are Writes.

The Verify covers the same span, and its CRC covers the bytes those records carry.

**Reset byte.** An interrupted flash must leave the bootloader in control. The byte at address 0 is the first byte of
the reset vector. When bank and `Start` are both 0 and the image's byte at address 0 is not `0xFF`, the region pass uses
`0xFF` there, in the data and in the CRC. The real byte goes out in a one-byte Write after every region has verified.

An image with no data yields the Identify, Setup, Lock and RunApp records only.

## A check stream (`VerifyOnly`)

It checks what is on a device without changing it. It holds one Setup, then one Verify per region that has image data.
It never holds any other record.

- The span and CRC rules are those of a flash stream, so both agree on the same image.
- The CRC covers the image as given, with the real byte at address 0. A finished flash leaves that byte in place.
- It holds no RunApp. The uploader stops at the first rejection, so after a mismatch a trailing RunApp would never be
  sent, and the board would stay in the bootloader. The caller sends `RunAppOnly` separately.
- An empty image throws `ArgumentException`. A stream with no Verify would report a match without checking anything.

`RunAppOnly` returns a single RunApp record.

## A check stream from a flash stream (`VerifyOnlyFromBlob`)

It serves a caller that has the flash stream and not the image. It must not reuse the Verify records in the stream,
because they cover the temporary `0xFF` at address 0. It works out what the device holds after the whole stream, then
returns `VerifyOnly` of that.

- Records apply in stream order. Later data replaces earlier data at the same address.
- An Erase with no data clears its whole page. The page size comes from the region in the options' map that holds the
  address. An address in no region throws `ArgumentOutOfRangeException`.
- An Erase with data applies its data. It does not clear the rest of the page.
- Other commands are ignored.
- A malformed stream throws `Efm8BootFormatException`.
- A stream that leaves no data throws `ArgumentException`.

## Upload

The uploader sends a stream to a bootloader.

- The whole stream is parsed before anything is sent, so a malformed stream sends nothing.
- Records go out in order and unmodified, split into output reports by `Efm8Protocol.ChunkFrame`.
- After each record it reads one reply. It continues only on an acknowledge.
- Any other reply ends the upload with `Efm8UploadResult.Failed`, which carries the reply report.
- Each reply has a deadline, measured on the injected `TimeProvider`. When it passes, the upload ends with
  `Efm8UploadResult.TimedOutAt`. If the caller's token is also cancelled, the cancellation is thrown instead.
- Cancellation is also checked before each record.
- Progress is reported after each acknowledged record.
- Log lines carry a per-upload number, because several uploads can run at once: Information at the start and on success,
  Debug for each reply, and Warning for a rejection or a timeout. The rejection warning contains the words
  `not acknowledged` and the reply report as space-separated hex bytes.
