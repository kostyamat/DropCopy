# DropCopy

**Copy and move big folders on Windows ten times faster than Explorer, and never lose a file on a bad card or a dying disk.**

Drop a folder on the window, pick where to, press Copy. DropCopy drives **robocopy**, the copy engine built into
Windows, and adds what robocopy lacks: a clear window, live progress, rescue of damaged files, a check of every copy,
and a report of what happened to each file.

Interface: English, Українська, Español, Русский, Deutsch. Windows 10 (1903+) and 11, nothing else to install.

| Setup | Copying | Report |
|---|---|---|
| ![Setup](docs/setup.png) | ![Copying](docs/run.png) | ![Report](docs/report.png) |

## What you gain over Explorer

| | Explorer | DropCopy |
|---|---|---|
| 100,000 small files (3.1 GB), NVMe to NVMe | **10 min 39 s** | **1 min 01 s** |
| Before the first byte is copied | counts every file first | starts at once (0.4 s) |
| An unreadable file | stops and waits for you to click Retry / Skip | skips it, copies the rest, lists it in the report |
| A disk that hangs on a bad spot | the window freezes, often until a restart | counts the silence, skips that file after 60 s, Cancel works at once |
| A damaged photo or video | not copied at all | **Rescue**: every readable byte is saved, zeros in place of bad blocks, then FFmpeg repairs the file |
| Move (cut and paste) | deletes the source right after copying | deletes only files whose copy was checked; never deletes from a damaged disk |
| Check of the copy | none | size and date always, SHA-256 if you want |
| Interrupted at 70 % | starts again from zero | runs again and copies only what is missing |
| At the end | nothing | report: copied, already there, not copied and why; save as txt or csv, retry problem files |
| Paths over 260 characters, dates and attributes | often fail or get lost | kept |

The 10x is for many small files on a fast disk, where Explorer loses time on every file and DropCopy copies 8 at once.

## RAW photos, developed on the graphics card

Tick **RAW photos** and every RAW file (CR3, CR2, NEF, ARW, RAF, ORF, RW2, DNG and more) becomes a JPEG, TIFF or PNG
**while the card is still being copied**: each photo is developed from its fresh copy as soon as robocopy has finished
it, so the card is read only once and the photos are ready a few seconds after the copy ends. The RAW files are copied
as they are; the photos go to a folder beside the copy, `DCIM (JPEG)` next to `DCIM`, with the same subfolders, and keep
the camera's data (date, camera, lens, exposure, orientation). Or choose **Convert RAW** to make photos from folders
that are already on the disk, without copying anything.

* **Fast**: LibRaw reads the RAW, and the graphics card (any NVIDIA card through its driver, no CUDA toolkit needed)
  demosaics it, applies white balance, the camera's colour matrix and the sRGB curve. Without an NVIDIA card the
  processor does the same, more slowly. Colours match LibRaw's own developer.
* **Camera's JPEG**: the full-size JPEG the camera stored inside the RAW, when it has one (Canon, Nikon, Sony do).
  Fastest, and it looks exactly like the camera's JPEG.
* **Best quality**: LibRaw's AHD demosaic on the processor, several times slower.
* Long side 1080 to 6000 px or full size; JPEG quality; 16-bit TIFF for editing.

24 photos, RTX 3060 and Xeon E5-2678 v3, 29.12.2026: Canon 90D CR3 (32 MP) 3.2 photos a second with
**Fast**, 7.0 with **Camera's JPEG**; 20 MP DNG 5.6 a second, full-size JPEG with the camera's data. Most of the time goes to LibRaw unpacking the RAW
on the processor; the graphics card itself takes under 0.1 s a photo.

## When to use it

* **Unloading SD cards and USB sticks**, especially old ones or ones that "sometimes glitch": a bad block costs one
  file, not the whole copy, and a damaged video is usually saved with one short glitch instead of lost.
* **Rescuing data from a dying disk**: it reads each spot once, skips what hangs, never writes to the source.
* **Moving archives** from disk to disk with the source deleted only after the copy is checked.
* **Big trees**: photo libraries, projects, backups with hundreds of thousands of files.
* **Long copies you do not watch**: it never stops to ask, and the report tells you in the morning what happened.

When it gives little: a few large files (films, disk images) from a healthy disk, or a slow USB stick or SD card,
where the stick itself is the limit. Explorer is as fast there; DropCopy still gives the check and the report.

## Install

Download `DropCopy-<version>-setup.exe` from [Releases](../../releases) and run it. It installs for the current user
(no administrator rights), adds DropCopy to the Start menu and to right-click → **Send to**, and brings FFmpeg,
LibRaw and ExifTool along.
Nothing is downloaded later without asking: the program only offers updates.
## How to use

1. Drop a folder (several, or files) onto the DropCopy window, onto its shortcut, or right-click → Send to → DropCopy.
2. The program asks where to at once. A recent place or a drive is one click away.
3. Choose **Copy** or **Move**, and what to do with files that cannot be read:
   * **Skip**: go on at once, the file goes to the report;
   * **Retry**: robocopy tries N more times (`/R:N /W:sec`);
   * **Rescue**: like ddrescue. A fast pass in 1 MB blocks first, then the damaged spots are re-read sector by sector.
     What never reads is filled with zeros in the copy, and the exact ranges go to the report.
     Rescued video, audio and photos (JPEG) then go through **FFmpeg**, and a `*.repaired.*` copy appears next to them.
4. Copying starts at once: the files are counted next to robocopy, not before it, so 300,000 small files do not
   mean minutes of "counting" first. Until the count is done the totals are the ones measured when the folder was
   dropped, shown as "~". While it runs you see size, file count, speed, time left, the current file and what
   happens at a bad spot.
   Pause and Cancel buttons are there. The PC does not go to sleep while copying.
   **robocopy settings** (threads, pauses, the stall limit, exclusions, extra switches) open from the button at the
   top of the window; the exact command line is shown under them.
5. At the end there is a report: copied / already there / not copied / rescued / deleted from the source, with the list of problem files.
   It can be saved (txt, or csv for Excel), and the problem files can be run again. Every report is also kept in `%APPDATA%\DropCopy\reports`.

### Move
`robocopy /MOV` and `/MOVE` are not used. The order is: copy → check (size and date, optionally SHA-256 too) → delete from the source
**only the checked** files → remove folders that became empty. Damaged, rescued, "read on re-reads" and unchecked files
stay on the source. Right before deletion every file is compared with its copy once more.

### Measuring it yourself
`tests\DropCopy.Tests.exe bench make DIR 100000` makes 100,000 files of 1-64 KB; `bench copy SRC DST` copies them with
the default settings and prints the time. The table above: C: to C: (NVMe), Xeon E5-2678 v3, 32 GB RAM, 29.12.2026,
two DropCopy runs (61 s and 65 s) against Explorer's copy engine (Shell CopyHere, as drag and drop); every file arrived.

### A disk that stops answering
A failing disk can hold a single read for minutes (the controller retries, the AHCI or USB bridge resets), and Windows
cannot end a process until the driver gives that read back. DropCopy never waits on such a read:
* the window counts the seconds the disk has been silent and names the file;
* after the limit (Settings → 60 s by default) robocopy is stopped and that file is skipped and **never read again**
  in this job; the rest is copied;
* from the first media error or silence on a disk on, files are copied one at a time, so a bad spot holds up one read;
* a stopped robocopy that Windows keeps alive is not waited for longer than the disk needs (up to 8 minutes, counted
  on screen); a disk that never answers is marked as gone and its remaining files are left alone;
* Cancel returns at once, whatever the disk does;
* a damaged disk is read once and never written to: no second read for SHA-256, and Move does not delete from it.

## How it works

* WPF on .NET Framework 4.8 (part of Windows 10 1903+ and Windows 11): `DropCopy.exe` is about 200 KB.
* Byte progress comes from the I/O counters of the robocopy process, so it moves even inside a single 40 GB file.
  File names and errors are read from its Unicode log (`/UNILOG`), so the Windows language does not matter.
* robocopy runs in a job object, so it does not keep running if DropCopy is closed.
* Pause freezes robocopy (`NtSuspendProcess`), and it continues from the same spot.
* Rescue reads bypass the Windows cache (`FILE_FLAG_NO_BUFFERING`), and a watchdog thread cancels a read the disk does not answer in 30 seconds.
  So the window never hangs the way Explorer does on a damaged file.

## Languages

Each language is one text file, `src/DropCopy/Lang/xx.lang` (`Key = Value`, `{0}` is filled in by the program), embedded in the exe.
English is the base: a key missing in another language falls back to English. Plural forms: `File.one` / `File.other`,
or `one` / `few` / `many` for Ukrainian and Russian.

To add a language without rebuilding, put `lang\xx.lang` next to `DropCopy.exe`; the same file can also override an embedded language.
`tools\check-lang.ps1` (run by the build) checks that every key used in the code exists and that each translation keeps the same placeholders.

The program starts in the language picked in it, else the installer's language, else the Windows language, else English.

## Building

```powershell
.\build.ps1
```

The script checks the language files, builds the program, runs the engine tests on real robocopy (in `%TEMP%`; bad sectors are simulated
by locking byte ranges of a file) and builds the installer `dist\DropCopy-<version>-setup.exe` (Inno Setup 6, FFmpeg inside, five languages).
It needs the .NET SDK (`C:\dotnet`) and Inno Setup 6 (`winget install JRSoftware.InnoSetup`). FFmpeg (gyan.dev essentials build)
is downloaded to `.deps\` and checked against its SHA-256.

`tools\render-ui.ps1 -OutDir <folder> -Lang en` renders the three screens to PNG without clicking through them.

## Updates

Once a week (and with the "Updates" button) the program checks for a newer FFmpeg (gyan.dev) and a newer DropCopy (GitHub Releases `kostyamat/DropCopy`).
It only **offers**: nothing is downloaded until "Update" is pressed. A new FFmpeg is checked against its SHA-256 and goes to `%LOCALAPPDATA%\DropCopy\ffmpeg`.

## Third-party licenses

FFmpeg is distributed under GPL v3 (gyan.dev build). Its license lies next to `ffmpeg.exe`.
LibRaw (`libraw.dll`, the official Win64 build from libraw.org) is used under the LGPL 2.1 / CDDL 1.0; its license
files lie next to it. ExifTool by Phil Harvey (`exiftool\`) is free software under the same terms as Perl.
