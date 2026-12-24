# Status, known limits and what was tested

## Decisions made along the way

On 2026-12-11: ExifTool 13.68 and FFmpeg 9.1 are bundled with the app; it now runs on .NET 10; the map uses OpenStreetMap streets, and USGS aerial photos for the United States only; towns are found offline, with no address search. Each kind of match keeps its own question, and Flatten is in the Advanced menu. Three ideas were left out for now: a warning about missing Takeout parts, recording Takeout album names, and keeping split GoPro/DJI recordings together. A ripped DVD is one film, a DVD can be moved into MP4, old dates get their own daylight saving rules, and folders can be added to an open map. Merge was removed, since Move or Copy with "Leave them behind" does the same. Collections are checked automatically for identical files and the same picture with other tags; looking for visual matches is an Advanced operation. The duplicate check of Copy and Move is limited to the target folder and its subfolders. Nothing is open.

## What is built

| Milestone | State |
|---|---|
| 1. Browser, badges, duplicates, alerts | Built; visual matches are found by the Advanced check |
| 2. Dry run, confirm, undo, Copy, Move, New folder, Delete | Built |
| 3. Visual matching, Takeout comparison, Merge | Built; matching measured on over 2,000 real copies; Merge removed later |
| 4. Flatten, Rename, Sort | Built |
| 5. Tags, Date, Upgrade container, Import Takeout details | Built |
| 6. Show on map, Find outliers, Set location, Sort by place | Built |

## Good to know about the map (milestone 6)

- **Outliers are suggestions.** A location is flagged when the trip from the photos before and after would be faster than 1,000 km/h, when the coordinates are 0, 0 or invalid, or when at most one in five photos are far from all the rest. The limits were chosen on made-up data and may need tuning on real trips.
- **Town names** are the nearest place of at least about 500 people, with big cities reaching further out. Close to a border between towns the name can be the neighbor's. Points more than 100 km from any town show coordinates.
- **Clicking and dragging** were tested by automated tests of the map's own logic. A real mouse, dragging photos from the list onto the map, and the date and camera filter still need to be tried by hand.
- **Folders selected while the map is open** are added to it, and their photos are listed in the pane so they can be picked from the map.
- The map service sees which areas you look at, as with any online map. It is sent the generic name "DesktopPhotoMap/1.0 (personal use)", which its rules require, and nothing about you or your photos.

## Missing or different from the spec, in milestone 5

- **Tested on generated files only:** JPG, PNG, TIFF, HEIC (since then also copies of 13 real ones), MP4, AVI, MTS, MPG, MKV and WMV. WebP goes through the same steps but was not tested.
- **Any tag** can be changed under Advanced in the Tags form, except those that describe how the picture is stored. Dates, locations and the common fields are changed in their own forms, which keep all versions of a tag consistent.
- **Old time zones:** the app bundles the full history of daylight saving rules (NodaTime), so a photo from 1980 gets the offset that applied on its own day. Windows alone would have used recent rules. Windows' "W. Europe" zone means Berlin; pick the zone of the right country for old dates.
- **Old QuickTime movies** (around 2000, such as Sorenson Video with IMA sound) can store their header compressed, which no tag writer can change. The dry run now spots these and offers a new MOV with the same streams, as for AVI. Tested on a copy of a movie from 2001: every frame and all the sound were identical, and the location was stored.
- **Subtitle or date-display tracks** in camcorder videos cannot go into MP4 or MOV. The dry run says when one would be left out; the original still has it.
- **Undo information** for tag edits is kept in the app's saved-state folder. It is small, but for videos whose layout changes it can be as large as the video. It is kept until you clear it with Clear Undo.

## Missing or different from the spec, in milestones 1 to 4

- **Matching was measured on copies of real photos.** First set: 53 photos and 2 videos from a phone with Google's compressed copies. Second set: 1,017 camera photos of 54 MP with their 4x6 and 8x10 print versions, none with a usable date. All 2,089 copies were matched to their own original at all three strictness levels. With the true original taken away, nothing was matched to another shot, and none of the 119 contact sheets was matched to a photo. Copies whose picture was turned on its side or upside down are recognized too. Not yet measured: MTS from real cameras, and real copies from messaging apps.
- **Third set: 53 old scans, 13 HEIC files and 10 restored scans.** Copies made of the scans and HEIC photos (recompressed, shrunk to 640 pixels, turned) were all matched to their own original, 1 to 3 of 66 only as a possible match at the normal level. The 10 restored scans (new colors, two of them cropped) were all found as possible matches, labeled "Probably an edited version". At the strict level 2 of them are missed. Of copies cropped by 3% on each side, 64 of 66 were found. Larger crops are usually missed.
- **Edited versions** are never called compressed copies, and neither version is called the better one, since a larger file may only have been enlarged. Two photos with names of the same form but different numbers, such as `DSC_0412` and `DSC_0413`, are taken as two shots and not reported as edited versions. The difference overlay marks areas whose color was restored too, and says so.
- **Fourth set: old videos.** 8 WMV files (7 of them Movie Maker exports or similar), 12 phone videos in 3GP, and a ripped DVD. The 5 repeated phone videos and both pairs of full and low resolution versions are found. Of 12 reduced copies made for the test, 11 were matched with certainty and 1 as a possible match; with the originals taken away, none was matched.
- **Fifth set: 29 AVI and 2 MPG files** from HP, Olympus, Canon and Sanyo cameras, old editing programs and converters. All can be read. 4 repeated videos are found as identical, and the AVI and WMV versions of one film as a possible match.
    - 12 of the 13 files under 100 MB that can be upgraded were moved to MP4 or MOV and verified, including that the sound still fits the picture. The other is an MPG that starts in the middle of a scene: its first frame would be lost, so the app refuses and the tags can go into a sidecar.
    - 15 AVI files use Indeo, which neither MP4 nor MOV can hold. Their tags go into a sidecar.
    - A video whose sides were cut off when it was converted (960 of 1280 dots wide) is not matched with the full picture.
- **WMV dates** are the day a program exported the file, so they count as low confidence. WMV cannot be upgraded to MP4 or MOV, so its tags go into a sidecar.
- **DVD files (`.vob`)** are handled as video. Their tags always go into a sidecar, and Sort, Rename and Flatten warn that the parts of a DVD belong together. The parts of a film are read as one film, matched as one, and the rest of the DVD (menus and index files) goes along with that answer. Deleting only some of the files of a DVD warns that it may no longer play.
- **Moving a DVD into MP4:** Advanced > Upgrade container works on a DVD folder or `.iso` image. Each film becomes one MP4, named after the DVD and put beside it, without re-encoding and without the menus. When a DVD has more than one film, you tick the ones you want. A DVD of 71 minutes and a DVD image were done in a few seconds each, and every frame and all the sound were identical. In the review, Delete original removes the whole DVD folder, or only that film's files when the DVD has more films. Tags on the new file are added afterwards with Tags or Date, as for any MP4.
- **DVD images (`.iso`)** are handled as video. The app reads the longest film in the image directly, without mounting it and without its menu. A DVD image and its low resolution WMV are matched, 7 of 7 moments. Other disc images show an error note in their details and can still be copied and moved. The built-in preview cannot play a DVD image, only show a picture from it.
- **Photos with the wrong extension**, such as a JPEG named `.heic`, are read and edited according to what is inside. Their names are never changed.
- **Dates from file names:** Date > Take it from the file or folder name lists each kind of name in the selection with the ways it could be read, and uses none until you confirm one. You can also type a pattern, and give a missing year yourself or take it from the folder name. A two-digit year means the most recent one that is not in the future, so `25` is 2025, not 1925. Sorting does not ask about names: set the dates first, then sort. Names with a full four-digit year and date, such as `IMG_20190704_153000`, are still recognized without asking for the date column, sorting and matching.
- **Videos** match when date, length and seven moments agree. A video without a date, in which nothing moves, stays a possible match. Some formats will not play inside the app; double-clicking opens your normal player.
- **Highlight differences** marked nothing on any of the 53 compressed copies, and found half-closed eyes, a rolling ball and moved arms between near-identical shots. When the camera moved between shots, some edges of near objects are marked too. A very small change, such as a slightly opened mouth, can be missed when the camera also moved; the slider helps. Two different pictures are called that, and nothing is marked.
- **Damaged photos** are recognized when the end of the file is missing. Damage in the middle of a complete file is not.
- **Copy verification** reads the copy back from the drive itself where Windows allows it. Where it does not, it falls back to a normal read, which Windows may answer from memory.
- **Import of settings** takes effect the next time the app starts. Operations done between choosing the file and restarting are then no longer in the undo list; the old list is kept in the Backups folder.
- **After an update** HEIC and TIFF files and videos may be examined again once, so the first check takes longer.

## Not tested

- Tested on 2026-12-11 with generated files in a test folder, removed afterwards: a network drive, a FAT32 card in a USB reader, and OneDrive. Copy, copying again (all found as identical), move, move to another drive, delete, tag edit, and undo of each worked on all three, including a Unicode name and a path of 369 characters. Deletes went to the Recycle Bin on OneDrive and to the holding folder on the card and the NAS; undo restored them and removed the empty holding folder. FAT32 keeps modified times to 2 seconds. A OneDrive file made online-only stayed in the cloud through a duplicate check and a dry run, which said it would be downloaded first.
- **HEIC photos need Windows' HEIF and HEVC extensions** from the Microsoft Store to be shown, and to be compared by how they look. GitHub's build machines lack them, so one test is skipped there and one checks less; both run in full on a PC. Run the tests on a PC before a release.
- A PC without .NET installed has not been tried. The portable build did use its own copy on the PC it was made on.
- Very large collections. A folder of 10,000 small pictures stayed responsive. The first Check this collection for duplicates of a large collection has to read every file and could take many hours; later checks read only new and changed files.
- **Badges** now recognize identical files and the same picture with other tags only. Compressed copies are found by the Copy and Move dry run, by Find duplicates and by the Advanced collection check.
