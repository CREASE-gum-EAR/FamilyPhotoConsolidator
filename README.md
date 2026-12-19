# Family Photo Consolidator

A Windows dual-pane file manager for merging scattered photo and video collections into one organized, de-duplicated collection. Every change is previewed first and runs only after you confirm it, and almost all of them can be undone.

![The main window, with an old backup on the left and the collection on the right](docs/guide/shots/copy-preview.png)

## What it does

- **Copy, move, sort, rename and delete** photos and videos, with a dry run shown in place before anything changes
- **Find duplicates:** identical files, the same picture with different tags, and resized or compressed copies
- **Edit tags and dates** in bulk, including time zones and approximate dates for old scans
- **See and fix locations** on a map
- **Move older videos** (AVI, MTS, DVD) into MP4 or MOV without re-encoding, so that they can hold dates and tags
- **Compare a Google Takeout** with the photos you already have

## Install

1. Download the newest zip from [Releases](https://github.com/CREASE-gum-EAR/FamilyPhotoConsolidator/releases).
2. Unpack it anywhere, including a USB drive.
3. Run `FamilyPhotoConsolidator.exe`. The illustrated guide is in the same folder.

It needs 64-bit Windows. To see HEIC photos (from iPhones, for example), Windows also needs its HEIF and HEVC extensions from the Microsoft Store; without them the files can still be copied, moved and tagged, but have no picture or dimensions. The app is not code-signed, so Windows may warn the first time. To remove it, delete the folder and `%LOCALAPPDATA%\FamilyPhotoConsolidator`.

This is a personal project, shared as it is. Keep a backup of photos you care about.

## Build it yourself

You need Windows and the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```powershell
powershell -ExecutionPolicy Bypass -File scripts\get-tools.ps1   # once: downloads ExifTool and FFmpeg
dotnet test FamilyPhotoConsolidator.slnx                         # build and run all tests
dotnet run --project src\App                                     # start the app
powershell -ExecutionPolicy Bypass -File scripts\publish.ps1     # make the finished app and its zip
```

Everything that is built goes into `artifacts`, which can be deleted at any time.

## Where things are

| Folder | Contents |
|---|---|
| `src/Core` | All the logic: reading, matching, planning and running operations. No windows or buttons |
| `src/App` | The windows, built on Core |
| `tests` | Automated tests, which use generated photos only |
| `assets` | Data files that ship with the app |
| `docs` | [Specification](docs/specification.md), [status and known limits](docs/status.md), [how to make a release](docs/releasing.md) and the source of the illustrated guide |
| `scripts` | Getting the tools, publishing, and making the guide and the icon |
| `.github` | What GitHub does on each push and for each release |
| `tools`, `artifacts` | Not in Git: downloaded tools and everything that is built |

## License

[GNU General Public License v3](LICENSE). ExifTool, FFmpeg, the town list and the libraries have their own licenses; see [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
