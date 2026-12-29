# DropCopy

Copy and move folders (SD cards, USB sticks, disk to disk) with the **robocopy** built into Windows:
live progress, rescue of damaged files, and a check of every copy before the source is deleted.

Interface languages: English, Українська, Español, Русский, Deutsch (switch with the globe button at the top).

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
5. At the end there is a report: copied / already there / not copied / rescued / deleted from the source, with the list of problem files.
   It can be saved (txt, or csv for Excel), and the problem files can be run again. Every report is also kept in `%APPDATA%\DropCopy\reports`.

### Move
`robocopy /MOV` and `/MOVE` are not used. The order is: copy → check (size and date, optionally SHA-256 too) → delete from the source
**only the checked** files → remove folders that became empty. Damaged, rescued, "read on re-reads" and unchecked files
stay on the source. Right before deletion every file is compared with its copy once more.

### Measured against Explorer
100,000 files of 1-64 KB (3.1 GB) in 1,000 folders, C: to C: (NVMe), Xeon E5-2678 v3, 29.12.2026:

| | time | first byte |
|---|---|---|
| Explorer (Shell copy, as drag and drop) | 10 min 39 s | |
| DropCopy, default settings (8 threads) | 1 min 01 s / 1 min 05 s | after 0.4 s |

Every file arrived, no errors. On a USB stick or SD card the stick itself is the limit and the gain is smaller.
`tests\DropCopy.Tests.exe bench make DIR 100000` and `bench copy SRC DST` repeat it.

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
