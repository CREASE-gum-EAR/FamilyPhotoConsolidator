# Family Photo Consolidator: specification

A Windows dual-pane file manager for merging scattered photo and video collections into one organized, de-duplicated collection. Every operation starts from a selection in either pane, uses the opposite pane as its target where one is needed, is previewed as a dry run, and runs only after the user confirms it.

In this document, "photo" includes video unless stated otherwise. Every operation must work on mixed selections of both. See [Video](#video) for the differences.

## Status: SPEC APPROVED 2026-12-11. Implementation in progress.

All six milestones have a first version. Known gaps and untested areas are listed in `docs/status.md`.

Build the milestones in order. Collect questions for the user in `docs/status.md`. Items marked **[Q1]**, **[Q2]** and so on are proposed defaults awaiting a decision; see [Open questions](#open-questions). When one is decided, update the text and remove the marker.

## Goals

1. Make it practical to bring photos from many drives, folders and old backups into one collection.
2. Let the user decide how it is organized. Different parts can follow different schemes, and the tool never makes folder decisions for the user: it does not impose a scheme, suggest where photos belong, or treat a folder differently because of its name or contents.
3. Provide photo-aware operations (sort, rename, find duplicates) alongside ordinary copy and move.
4. Show exactly what an operation will do, in place, before it happens.
5. Make it easy to tell which photos in a folder are not yet in the collection.
6. Fix missing or wrong tags, dates and locations in bulk, including on a map.
7. Recognize compressed or resized copies, so that a Google Takeout export can be compared with the originals.
8. Show file detail columns in the file manager panes relevant to the operations (taken, gps, size, MP (megapixels), modified, etc.)

**Not in v1:** editing the images themselves, trimming, joining or re-encoding video, face or object recognition, cloud service integration, continuous sync.

## Core model

- **Source pane** and **Target pane** can be either side, depending on where the files or folders for the operation are selected. If you select a folder on one side and pick Copy, it copies to the folder open on the other side. Some operations, like viewing GPS locations, have no target, just the source.
- **Active pane**: the pane last clicked or selected in. If both panes have a selection, the active pane is the source. Label the panes SOURCE and TARGET as soon as something is selected, and show the direction on the operation buttons (e.g. "Copy →" or "← Copy").
- **Selection**: the files and folders chosen in either pane.
- **Operation**: a tool applied to the selection. A simple move between panes is an operation like any other.
- **Dry run**: the calculated result of an operation, shown before anything changes.
- **Collection**: any folder the user marks as a consolidated collection, including its subfolders. There can be several, each independent of the others. Collections can be added to freely, but changing what is already there needs a second warning to be waived (safety rule 11). Each collection is checked for identical files and the same picture with other tags whenever it is listed; looking for visual matches needs the user to ask. The user always decides what to do; see [Checking a collection for duplicates](#checking-a-collection-for-duplicates).

"Source" and "Target" are only roles for the current operation. Any folder can be opened in either pane.

## Safety rules

These override convenience, speed and any other section of this document.

1. **No change without a dry run and an explicit confirmation.** This applies to every operation, including drag and drop, a single file, and undo. There is no "don't ask again" option.
2. **What was previewed is what runs.** Execution follows the confirmed dry run exactly. If a file has changed since then, skip it and report it; never improvise.
3. **Overwriting is never the default.** It happens only where the user chose it for that conflict, and the replaced file goes to the Recycle Bin.
4. **Verify every copy.** Copy to a temporary name in the target, re-read it, compare its SHA-256 with the original, then rename it into place.
5. **A move between drives removes the original only after its copy is verified.**
6. **Deletions can be recovered.** Deleted files go to the Recycle Bin. Where there is none, as on most network drives, they go to a holding folder on the same drive named `_Deleted by Photo Consolidator`, keeping their original folder structure. Wherever this document says Recycle Bin, this applies.
    - The dry run says which of the two will be used.
    - The holding folder is left out of collections, duplicate checks and scans. The app never empties it by itself; the user can empty it with Clear Undo or from the Advanced menu, with a warning that this is permanent.
    - If neither is possible, block the deletion and explain why.
7. **Protected folders are never changed.** The user can mark any folder Protected, which includes its subfolders: files can be copied out, but moving, renaming, deleting or writing there is blocked. Folders are never marked Protected automatically.
8. **Only byte-identical files are called exact duplicates.** Copies whose tags differ, compressed copies and possible matches are each labeled as such. None of them is ever deleted unless the user decides so.
9. **Metadata edits never alter the image, video or sound.** Write the edited file under a temporary name, confirm its image or media data is unchanged, then replace the original. Save the previous metadata in the log first, and preserve all tags that were not edited.
10. **Interruptions are safe.** After a crash, a cancel or an unplugged drive, the operation can be resumed or undone, with no partial files left looking complete.
11. **Collections can be added to, but not changed without a second warning.** Copying or moving files in needs only the normal confirmation. Moving (including within the collection), renaming, deleting, overwriting, or editing the tags, date or GPS of anything already there is blocked until the user also waives a second warning.
    - The warning names the collection, what will change and how many files.
    - The waiver covers that one operation only.
    - It also applies to undo, and to operations that change the collection indirectly, such as Sort or Flatten in place, or replacing a copy with a better one.
    - If a folder is both Collection and Protected, Protected wins and nothing can be added either.

## Main window

```
+--------------------------------------------------------------------------+
| Copy Move Sort Rename Duplicates Delete | Tags Date Map | Advanced v | Undo | Clear Undo (3.7 GB) |
+--------------------------------------------------------------------------+
| Copying to P:\Photos  [#####-----] 112 of 214    | 2 collections, 128,927 files |
+--------------------------------------------------------------------------+
| LEFT    E:\Old Backup\Camera   [Swap] RIGHT   P:\Photos\Wedding\Ceremony |
| [filter]                         | [filter]                              |
| 2 selected, 9.1 MB               | 212 files, 1.4 GB                     |
| [file name]     [file attributes]| [file name]     [file attributes]     |
| [x] IMG_0412.JPG    GPS 1.1MP    |  IMG_0398.JPG   GPS      5.9MP        |
| [x] IMG_0413.JPG    GPS 3.3MP    |  IMG_0399.JPG            15MP         |
| [ ] IMG_0414.JPG    GPS 2.1MP    |                                       |
|                                  |                                       |
|  [photo preview]                 |  [photo preview]                      |
+----------------------------------+---------------------------------------+

```

**The layout never shifts.** Buttons, panes and preview areas stay where they are. Nothing that happens in the app may push, resize or reflow them; only the user resizes them, by dragging a divider or the window. Information has three places:

| Place | Shows |
|---|---|
| **Panes** | Files, and the dry run in place: ghosted files, new and old names, changed values |
| **Status bar** (above the panes, fixed height) | The running operation with progress, pause and cancel; how many collections and files are listed, which opens the list of collections; otherwise idle |
| **Overlay window** (floats over the app; movable and resizable) | Summaries, warnings, confirmations, choices to be made, results, and lists of files that each need a decision |

The overlay remembers its size and position. The panes can still be scrolled and inspected while it is open.

**Decision lists.** When several files need individual decisions, such as 20 duplicate pairs, the overlay shows a scrollable list with the photos side by side and a choice on each row, e.g. Keep or Delete. Choices can also be applied to all selected rows. Clicking a row shows that file in its pane. Nothing happens until the whole list is confirmed. The same list is used for duplicates, name conflicts, GPS outliers and container upgrade reviews.

**File detail columns.** List view has sortable columns the user can show, hide, reorder and resize, remembered for each pane:

- Name, type, size, modified, created
- Date taken (low-confidence dates are marked), GPS (shown as the nearest town, with the coordinates in the tooltip), camera
- Megapixels, dimensions, duration
- Rating, keywords, collection status

In a dry run, changed values appear in their own column. If that column is hidden, the overlay says so and offers to show it, rather than adding it automatically.

**Panes and preview:**

- Each pane has a folder tree, path bar, back/forward, and list or thumbnail view.
- Each pane has its own preview area at the bottom, so that two duplicate candidates can be compared side by side. Swap exchanges the folders open in the two panes.
- [Map operations](#map-operations) open a map over the pane opposite the selection.
- Sort and filter each pane by any column.
- Select by click, range, whole folder, "select all matching filter", or "select all not in collection".
- In both panes, a badge shows whether a file outside a collection is already in one, and which collection. The badge compares with a list of the files in all collections, made at startup and when a folder is marked, without opening them; opening a folder of a collection, or changing one with an operation, lists that folder again. It recognizes identical files and the same picture with other tags, using the hashes the catalog already has. Focusing a file with a match shows the matching file in the other preview area, which flashes green twice and then stays green while it shows the match. A button there opens the matching file's folder in that pane with the file selected.
- The preview area shows the focused photo with its metadata, and can be enlarged to full window.
- Videos show a frame as their thumbnail, with a play icon and duration, and can be played in the preview.
- Fully usable by keyboard.
- Thumbnail size is adjustable, and font size is in Settings.

## Operation lifecycle

1. **Select** files in either pane. The other pane becomes the target, if the operation needs one.
2. **Choose** an operation and set its options.
3. **Dry run.** Calculate the result without changing any photo file or folder. This may involve reading and hashing files, so show progress and allow cancel.
4. **Preview.** Both panes switch to preview mode and show the outcome in place, with a summary in the overlay window.
5. **Resolve** conflicts and duplicates, or change options and see the preview update. Individual files that were in the original selection can now be excluded from the operation selection and the operation preview updates to reflect the new file selection.
6. **Confirm or cancel.** The button states the action, e.g. "Move 214 files". Cancel returns both panes to normal. If the operation changes anything already in a collection, the second warning must also be waived here.
7. **Execute** with progress, pause and cancel in the status bar.
8. **Results** in the overlay: done, skipped and failed, with reasons, exportable as CSV.

One operation runs at a time in v1.

### Preview display

| Situation | Shown as |
|---|---|
| File or folder that will be created | Ghosted grey icon and name, at its future location in the Target pane |
| File that will be moved away | Dimmed in the Source pane with an outgoing arrow |
| Rename | `2019-07-04_001.JPG` ~~`IMG_0412.JPG`~~ (new name with old name struck through beside it) |
| Tag or date change | New value with the old value struck through beside it |
| GPS change | Ghosted pin at the new position, with a line from the old one |
| File that will be deleted | Struck through with a Recycle Bin icon |
| Name conflict | Warning icon, with the chosen resolution |
| Exact duplicate | Duplicate icon, with the location of the existing copy |
| Skipped | Labeled "Skipped" with the reason |

Every state uses an icon or text as well as color. Preview mode must be unmistakable, with the status bar showing "PREVIEW: nothing has changed yet" and a distinct pane border. A filter shows only the affected files, or only those needing attention.

### Summary contents

Shown in the overlay window:

- The direction, e.g. "From E:\Old Backup\Camera to P:\Photos\Wedding\Ceremony"
- Counts of files to copy, move, rename, retag, delete and skip, and folders to create
- Changes to files already in a collection, listed separately with the second warning
- For metadata edits: how many files gain a value, how many have an existing value replaced, how many will use a sidecar, and which edits a format cannot store
- Data size, and free space on the target before and after
- Exact duplicates in the target folder and its subfolders
- Name conflicts and overwrites, with overwrites listed separately and prominently
- Warnings: unreadable files, missing metadata, cloud-only files, insufficient space

Insufficient space, an unresolved conflict or a collection warning that has not been waived disables Confirm.

### Conflicts and duplicates

These apply while an operation is being previewed. Copy, Move, and Sort or Flatten into the other pane look for duplicates only in the target folder and its subfolders, never in the rest of a collection (decided by the user). To check against a whole collection, open its top folder as the target, or use Find duplicates.

**Duplicates.** When Copy or Move finds photos that are already there, the overlay says how many, e.g. "50 of these 200 photos are already in this collection", and offers three choices. None is preselected, and Confirm stays disabled until one is chosen.

| Choice | Result |
|---|---|
| **Move them anyway** (or Copy) | All of them go to the target, as well as the copies already there |
| **Leave them behind** | They stay where they are in the source, and the rest are moved |
| **Custom** | Opens the decision list: a scrolling overlay showing each photo beside its existing copy and that copy's location, with its own choice on every row |

- Each kind of match is counted and asked about separately, since the answers may differ (confirmed by the user: ask as many questions as the operation raises, never merge or drop them to simplify): exact duplicates, same photo with different tags, compressed copies, better copies and possible matches. Show where the existing copy is.
- Custom adds choices where they make sense: *add the missing tags to the existing copy*, and for a better copy, *replace the existing copy* (the old one goes to the Recycle Bin).
- Files left behind by a move are not deleted. When the move finishes, they are selected in the source pane, ready to be reviewed or deleted as a separate operation.
- To bring in only what is missing, choose **Leave them behind** for each kind of match. There is no separate Merge operation (removed by the user, since Move with these choices does the same).

**Name conflicts.** When a different photo in the target has the same name, the choices are *keep both* (adds a numeric suffix; preselected), *leave behind*, *overwrite*, or *Custom* to decide one by one.

Choices that alter a file already in the collection (overwrite, replace, add missing tags) need the second warning to be waived.

### Undo

Every operation is logged and can be undone, newest first. Undo is itself an operation, with a dry run that shows anything that can no longer be restored. An operation with nothing left to restore does not block older ones: it is passed over, and the dry run names it.

**Clear Undo** (decided by the user) is a toolbar button that shows the total size of all undo locations: the saved previous versions of edited files in the app's saved state, and the holding folder of each drive or share. The size is measured again at startup, after every operation and after clearing.

- Clicking it lists each location with its path, number of files, size and a checkbox. None is ticked beforehand. Locations on drives that are not connected are named but not counted.
- **Clear** asks "Are you sure?", naming what was ticked, with No as the default. Only the files that were listed are removed, permanently.
- It is not available while an interrupted operation is waiting for a decision, and a location in a Protected folder cannot be cleared.
- The Recycle Bin belongs to Windows: it is neither counted nor cleared.
- Nothing is ever cleared automatically.

## Operations

| Operation | Result |
|---|---|
| **Copy** / **Move** | Put the selection in the opposite pane's folder, keeping subfolders |
| **Sort into folders** | Distribute the selection into folders based on its properties |
| **Bulk rename** | Rename by pattern, in place or while copying or moving |
| **Find duplicates** | Check any folder on demand: within the selection, or between it and the opposite pane's folder or the whole collection that folder is in |
| **Edit tags** | Add, change or remove tags across the selection |
| **Set date taken** | Set or shift capture dates and time zones |
| **Show on map** | View where the selected photos were taken; changes nothing |
| **Find GPS outliers** | Flag suspicious locations on the map, ready to fix |
| **Set location** | Set, copy, fix or remove GPS coordinates on the map |
| **New folder**, **Delete** | As expected; also previewed and confirmed |

**Advanced operations.** Rarely used operations go in an **Advanced** menu, so the toolbar holds only everyday ones. Each has a one-line description in the menu and follows the same dry-run, confirmation and undo rules. New specialized operations go here by default.

| Advanced operation | Result |
|---|---|
| **Flatten** | Bring files in nested subfolders into one folder |
| **Check this collection for duplicates** | Look for copies of the same photo anywhere in the collection open in the active pane. Reads every file the first time, which can take hours; changes nothing |
| **Upgrade container** | Move older video, without re-encoding, into an MP4 or MOV file that can hold tags. Also offered automatically when tagging such files |
| **Empty holding folder** | Permanently remove files deleted from a drive that has no Recycle Bin. Cannot be undone |
| **Import Takeout details** | Copy dates, locations, descriptions and favorites from Google Takeout `.json` files into the matching photos you already have |

| Uses a target | Operations |
|---|---|
| Always | Copy, Move, Import Takeout details |
| Optional: in place, or into the opposite pane | Sort, Rename, Flatten, Find duplicates |
| Never | Edit tags, Set date taken, Upgrade container, the map operations, New folder, Delete |

Every operation can be started from either pane. Operations that only display or report need no confirmation.

All operations share the same dry-run, confirm, execute and undo mechanism. Adding a new one should only require defining its options and how it calculates a result.

### Sort into folders

Choose one or more levels, e.g. Year, then Camera. New folders appear ghosted in the preview with file counts.

| Sort by | Options |
|---|---|
| Date taken | Year, month, day, or day and time block; folder name format is selectable |
| Location (GPS) | Country, state/region, city |
| Camera | Make, model; lens if recorded |
| File | Type (photo, RAW, video), format, orientation, resolution |
| Video | Duration range, frame rate |
| Origin | Source drive or original folder name |
| Tags | Rating, keywords, where present |

- Photos missing the chosen property go into a clearly named folder such as `No location`, never a guessed one.
- Approximate dates are only sorted as finely as they are known. A photo dated "1975 (approx.)" goes into `1975\Unknown month`, not July.
- Place names come from a bundled database, because looking up thousands of photos online would be slow and rate-limited.
- Options can be saved as named presets. Sorting never runs automatically.

### Bulk rename

- Patterns combine text, original name, date and time taken, camera, location, folder name and a counter.
- Find and replace, and change of letter case.
- The file extension is kept. Name collisions within the batch are detected in the dry run.

## Metadata operations

These use the same dry run, confirmation and undo as every other operation. Editing photos that are already in a collection always needs the second warning to be waived, even when only filling in empty tags. It is therefore easiest to fix metadata before adding photos to a collection.

### Edit tags

- Common fields: title, caption, keywords, rating, artist, copyright, camera make and model. An advanced view shows all tags and allows editing those that are writable.
- When selected photos have different values, show "multiple values" and change only the fields the user edits.
- Keywords can be added or removed without replacing the rest, with suggestions from keywords already in use.
- Choose whether to fill only empty fields or also replace existing values. Filling only empty fields is the default.
- Remove selected tags, e.g. GPS before sharing.

### Set date taken

- Calendar picker and time picker, with typed entry also accepted.
- Modes:
  - **Set**: give all selected photos one date and time, or only a date, keeping each photo's time.
  - **Shift**: add or subtract an amount, for a camera whose clock was wrong. Entering the correct time for one photo calculates the shift for all of them.
  - **Sequence**: start at a given time and add a fixed interval, to keep scans in order.
  - **From file time**: give each file its own Windows Modified or Created time, as the user chooses (neither preselected), converted to clock time in the chosen time zone. By default only files without a date of their own change. Times that are missing or in the future are left alone.
  - **From file**: use the date found in the file name, folder name or Takeout sidecar.
    - The user confirms how names are read before any date is used. Names written alike are grouped, and each group lists its possible readings with example results, none preselected. A pattern such as `{YY}{MM}{DD}_{hh}{mm}{ss}*` can be typed instead.
    - If the names have no year, ask for it or take it from the folder name. Names with only a year or month give an approximate date.
    - Unconfirmed names, and names that do not fit the confirmed pattern, are left alone. The folder name or Takeout sidecar is used only if the user ticks it.
- **Time zone**: a default is chosen in Settings and can be changed for each operation. Use named zones so that daylight saving is applied for the photo's date. Offer "from GPS location" when available.
- Clearly separate two cases: *correcting the time zone label* (clock time stays the same) and *converting to another time zone* (clock time changes).
- Write the local time and its UTC offset for photos. Videos store time differently; see [Video](#video).
- Every time a date is set, ask whether the file's created and modified times stay as they are or change to the new date taken. Neither is preselected. Other tag edits leave them alone. Some drive formats cannot store file times before 1980; the dry run says so.
- **Approximate dates**, mainly for old scans: enter only a year, or a year and month. The app fills in the rest (1 July for a year, the 1st for a month) and adds a keyword, `approximate date: year` or `approximate date: month`, so it is not mistaken for an exact date. The date column shows it as "1975 (approx.)". Setting an exact date later removes the keyword.

### Map operations

There is no map on screen until a map operation is started:

1. Select photos in either pane.
2. Choose Show on map, Find GPS outliers or Set location.
3. The map opens **over the opposite pane**, zoomed to fit the selected photos. The pane with the photos stays visible and usable.
4. For changes, the dry run appears on the map and in the photo pane together, followed by confirmation as usual.
5. Closing the map, or finishing or cancelling the operation, returns the covered pane to the folder, scroll position and selection it had before.

On the map:

- Show photos as clustered pins with thumbnails. Selecting pins highlights the files, and the reverse.
- Changing the selection in the photo pane updates the map.
- **Circle:** click the map to place a circle with an adjustable radius, then select the photos inside it (to pick out an event) or outside it (to find wrong locations). The number of photos in each is shown. This is the main way to select by location. Shift and drag selects a box. Filter by date and camera.
- Optionally connect photos in time order to show the route.
- In the photo pane, mark the photos that have no location.
- Switch between Show on map, Find GPS outliers and Set location without closing the map.

**Finding outliers.** Flag, never fix automatically, and state the reason:

- Coordinates of 0,0 or outside the valid range
- Impossible travel: too far from the photos taken just before and after
- Far from the rest of the selection or folder

**Setting and fixing locations:**

- Drag photos from the photo pane onto the map, click a point, drag an existing pin, find a town by name, or type coordinates.
- Copy the location from one photo to others.
- Suggest a location from photos taken at nearly the same time, e.g. use phone photos to locate camera photos. The time limit is adjustable, and each suggestion shows which photo it came from.
- Importing GPX tracks is a candidate for a later version.

**Map source.** OpenStreetMap for streets, and USGS aerial imagery for the United States. Neither needs an account. There are no aerial photos for other countries (decided by the user). Town names come from the bundled list, also for searching; there is no online place search, and none for addresses or landmarks (decided by the user). Follow the OpenStreetMap tile policy: show the credit, identify the app, respect expiry times, and never download areas that are not on screen. Nothing is loaded until a map operation starts. Without an internet connection, say so; typing coordinates and copying locations between photos must still work.

### How metadata is written

- Use standard EXIF, IPTC and XMP fields, kept consistent with each other, so that File Explorer, Lightroom and similar programs see the changes.
- JPG, HEIC, TIFF, PNG, WebP and DNG: write into the file.
- Video: depends on the format; see [Video](#video).
- Other RAW formats: write an `.xmp` sidecar and leave the RAW file untouched. The user has no RAW files at present, so RAW support is low priority.
- Formats that cannot be written safely are identified in the dry run and skipped.
- Apply the edit to all files in a related group, such as a RAW + JPEG pair.
- Only the selected files change. If other copies of a photo exist, the dry run says so.

## Video

Video files hold less metadata than photos, and support varies by format and by the program reading it.

| Format | Metadata support | How edits are saved |
|---|---|---|
| MP4, MOV, M4V, 3GP | Date, GPS, title, description; keywords and rating through XMP | Into the file. An old QuickTime MOV whose header is stored compressed cannot be written; it is treated like AVI and gets a new MOV first |
| AVI, MTS/M2TS, MKV, WMV, MPG | Little or none that can be written reliably | Upgrade the container, then into the new file; `.xmp` sidecar only where that is not possible |
| VOB, ISO | None | `.xmp` sidecar. Upgrade container turns each film of a DVD into one new file; see below |

- **Be honest about limits.** Before the dry run, the Edit tags form marks fields that some selected files cannot store. The dry run lists what goes into the file, which files need a container upgrade, what goes into a sidecar, and what other programs are unlikely to show. Never report an edit as saved if it was dropped.
- **Sidecars** are the fallback, used when a container cannot be upgraded or the user declines the upgrade. This tool reads them as if the tags were in the video. Many other programs ignore them, so offer to set the file's modified time to the date taken as well.
- **Dates:** the standard MP4/MOV date is meant to be UTC, but some cameras write local time instead. Prefer a date that includes a UTC offset when the file has one. Otherwise treat the date as UTC, and let the user state that a selection or camera uses local time. Suggest this when videos are offset from photos of the same event by a whole time zone.
- **Location:** normally a single point, where recording started. Map operations show and set that one point.
- **Camera model** is often missing, so `No camera` folders are to be expected when sorting.
- **Duplicates:** exact matching works as for photos. The image-data hash covers the video and audio streams. Compressed copies are matched by duration, date and the visual fingerprints of several frames; see [Visual matching](#visual-matching). Finding trimmed copies is not in v1.
- **Split recordings:** cameras such as GoPro and DJI split long recordings into several files. Detect these and treat them as related files, keeping their order when renaming.
- **WMV dates** are the day a program exported the file, not the day of recording, so treat them as low confidence.
- **DVD folders:** a film is stored in parts of 1 GB (`VTS_01_1.VOB`, `VTS_01_2.VOB` and so on). The parts are read and matched as one film, and the other files of the DVD go with it. Warn before sorting, flattening, renaming or deleting some of the parts of a DVD.
- **Camcorder folders:** AVCHD cards use a fixed folder structure (`PRIVATE\AVCHD\BDMV`). Warn before sorting, flattening or renaming inside one.
- **Large files:** changing a tag may mean rewriting the whole file. Include the time and temporary space in the dry run, and show progress within each file.
- **Playback:** if a video cannot be played, still show its metadata and allow every operation.

### Upgrade container

The goal is to let older videos hold their own dates, locations and tags, so no sidecar is needed. The existing video and audio streams are copied into a new container exactly as they are. **Never re-encode.**

The container is chosen automatically from what is inside each file, not from its extension:

| Typical contents | New container |
|---|---|
| MTS with H.264 video and Dolby (AC-3) audio | MP4 |
| MTS with uncompressed (PCM) audio | MOV |
| AVI with Motion JPEG or DV video | MOV |
| AVI with DivX or Xvid video | MP4 |
| Anything else | MP4 if it can hold every stream, otherwise MOV |
| Neither can hold every stream (e.g. many WMV files) | No upgrade; use a sidecar |
| DVD, as a folder or an `.iso` image | MP4, one file per film, named after the DVD and put beside it. When a DVD holds more than one film, the user ticks which ones, none preselected. Menus are not carried over |

- It can be run on its own, or as part of another operation: when Edit tags, Set date taken or Set location includes such files, the dry run offers the upgrade and the edit as one step. This is the default choice for those files.
- The dry run shows the new name with the old one struck through beside it, the chosen container and why, and any file that cannot be upgraded.
- Carry over everything the original holds: all audio tracks, rotation, aspect ratio, interlacing, and any recording date or GPS stored in the old container or inside the video stream, as MTS files often do.
- Verify before accepting the result: decode both files and compare every video frame, the audio, the duration and whether the sound still fits the picture. If anything differs, discard the new file, keep the original and report it.
- After verification, the operation pauses for the user to check the result; see below. No original is removed before then.
- Record the original's name and SHA-256 in the catalog and in the new file's XMP, so that the original is recognized as already in the collection if it turns up again.
- MKV is not used as an output, because photo programs rarely read its dates or GPS.
- A new container does not make old video types easier to play; some will still need a player such as VLC.

**Review step.** Once the new files are created, tagged and verified, the operation pauses and lists each original beside its new file in the overlay's decision list, with the verification result.

1. **Play new** and **Play original** open the file in the user's default video player. The built-in preview is also available.
2. The operation then asks whether to **keep** or **delete** the original. Neither is preselected.
3. For a batch, answer per file, for selected files, or for all. Show which new files have not been opened yet, but do not require opening every one.
4. Deleting sends the original to the Recycle Bin, under the usual deletion rules. Delete is not offered for originals in Protected folders. In a collection, creating the new file counts as adding, but deleting the original needs the second warning to be waived.
5. If the new file is not acceptable, **Discard new file** removes it and keeps the original.

Closing the review without answering keeps both files. Unanswered files stay on a "waiting for review" list that survives a restart, and other operations can be used in the meantime. If a player still has a file open, ask the user to close it and try again.

## Organizing the collection

A collection is an ordinary Windows folder tree designed by the user, marked as a Collection in the app. Collections cannot be nested inside one another. It must remain fully usable in File Explorer without this tool. Mixed schemes are expected:

```
<Collection>\
  Wedding\
    Rehearsal Dinner\
    Getting Ready\
    Ceremony\
    Photoshoot\
    Reception\
    Honeymoon\
  School Portraits\
  General\
    2018\
    2019\
  From Others\
    Aunt Sue\
    Mike\
```

These folders are only examples. The app gives none of them special meaning, and every folder in a collection follows the same rules. If the user keeps the same photo in two folders on purpose, the duplicate can be ignored, for one photo or for all photos shared by two folders at once.

### Checking a collection for duplicates

**Automatic check** (decided by the user): after each listing that changed something, at startup, when a folder is marked, and when a folder of a collection is listed again, each collection is checked for identical files and the same picture with other tags, using the same quick pre-checks as below. Files the catalog already knows are not opened, so after the first time this takes seconds. The status bar shows how many groups were found; clicking it lists the collections, each with its duplicates. Ignored ones are left out.

**Check this collection for duplicates**, in the Advanced menu, also finds visual matches. It checks the collection that the folder open in the active pane belongs to, with all its subfolders. A photo that is in two different collections is not a duplicate.

- **Start window** (decided by the user): choose how deep to look, and how to sort the results. Both choices are remembered.
    - **Identical files:** same size, then the same first and last 64 KB, then the same SHA-256 over the whole file. A whole file is read only when it is almost certainly a copy.
    - **Also the same picture with different tags:** adds copies whose tags differ. The length of each file's picture data is read from its layout, without reading the picture, and only pictures of the same length are hashed.
    - **Also visual matches:** adds compressed copies and possible matches, by fingerprinting every photo. The slowest; the first time can take hours.
    - **Sort:** big to small, small to big, folder path, file name, old to new, new to old. Size is that of the largest copy in a group, and date the earliest date taken; groups without a date come last.
- **Progress:** the status bar names each stage as it runs: listing, identical files, picture data, photo details, visual fingerprints, confirming matches, edited versions. Results are saved in the catalog, so a later check only reads new or changed files.
- **Review:** when it finishes, the decision list opens in the overlay in the chosen order, and can be filtered by match level (exact, different tags, compressed copy, possible match).
- **Jump to:** clicking a duplicate opens its folder with the file selected, with one copy in each pane where possible, so the user can fix it with any operation.
- **Decide:** for each one, keep, delete, ignore or leave for later, individually or for many at once. Deletions then go through the usual dry run, confirmation and second warning. Warn if every copy of a photo is marked for deletion.
- **Never automatic:** the app does not delete, move or change duplicates by itself.

**Ignored duplicates** stay ignored and are not listed again, even if the files are moved or renamed. If *another* copy of the same photo appears later, it is reported as new. The ignored list can be opened at any time to review entries or stop ignoring them.

## Comparing photos

| Level | Definition |
|---|---|
| Exact duplicate | Same size and SHA-256 |
| Same photo, different tags | Identical content once metadata is excluded, compared by a separate image-data hash |
| Compressed copy | The same shot, resized or recompressed, confirmed by [visual matching](#visual-matching) |
| Possible match | Probably the same shot, but not confirmed; left for the user to judge |
| Different | Everything else |

- File name, size or date alone never proves that two files are duplicates.
- Burst shots look alike but are distinct photos. They must not be presented as safe to delete.
- Editing tags changes a file's SHA-256, so the image-data hash is what allows an edited photo to still be matched with its untouched originals. Keep a file's earlier SHA-256 values in the catalog too.
- For any group of matching photos, suggest a best version (RAW over JPEG, then higher resolution, then more complete metadata, then larger file) and explain the suggestion.
- Record original paths, since folder names such as `Italy 2014` may be the only description of a photo.

### Visual matching

Matching is tiered. Each tier handles only what the previous one left unsettled:

| Tier | Check | Outcome |
|---|---|---|
| 1 | Exact and image-data hashes | Match: done |
| 2 | **Metadata**: same capture time and camera, with file name and proportions as support | Gives a short list of candidates |
| 3 | **Perceptual hash** of each candidate: a short fingerprint of how the picture looks, which barely changes when it is resized or recompressed (256-bit, such as PDQ) | One clear candidate: confirmed as a compressed copy, high confidence |
| 4 | **Structural comparison** (SSIM) at a common size, only when tier 3 leaves doubt | The best candidate is chosen if it clearly wins; otherwise Possible match |

**When tier 4 is needed:**

- Several photos on either side fit the same match, as with a burst.
- There is only one candidate, but the times agree only to the second and the file names differ. It may be a different frame of a burst whose true match is missing.

**Photos without usable metadata** skip tier 2. Search for them by perceptual hash across the whole collection using a fast index, and confirm with tier 4. Without metadata to support it, the result is a Possible match unless the structural comparison is near-perfect.

- One photo matches at most one shot. Two different source photos are never both matched to the same collection photo unless they are copies of each other.
- Allow for whole-hour time differences caused by time zones, and for metadata that was corrected in the collection, by also checking the catalog's earlier values.
- Apply EXIF rotation and convert to a common color space before comparing.
- Perceptual hashes largely ignore color and brightness, so also compare overall color. A black-and-white or retouched version is a Possible match, not a compressed copy.
- Plain images such as blank walls, skies, black frames and documents give weak fingerprints. Without matching metadata they are only Possible matches.
- For RAW files, compare using the embedded preview.
- Copies whose picture was itself turned by 90, 180 or 270 degrees, with no note of it, are recognized as compressed copies. They always need the detailed comparison.
- Last, for photos without a clear match, look for edited versions (recolored, restored, retouched or cropped by a few percent) by lining the two pictures up and comparing small areas regardless of brightness. These are only ever Possible matches, and neither is suggested as the better copy. Different dates, or names of the same form with different numbers, rule them out.
- Finding larger crops and grouping bursts are not goals. Bursts matter only in that different frames must not be mistaken for the same photo.
- Show the evidence for each match, e.g. "same time and camera, fingerprint 98%".
- Set thresholds by testing on sample sets, and bias them towards missing a match over making a false one. Offer a simple strict/normal/loose setting.
- Review matches in a comparison window: side by side with synchronized zoom, or flickering between the two. A **Highlight differences** checkbox overlays what really changed, such as a slightly moved hand or closed eyes, with an adjustable sensitivity. It first lines up the two pictures and evens out exposure, so that a small camera movement, resizing and compression are not marked. Any two photos shown in the preview areas can be compared this way.
- Flag files that are cut off partway as damaged, and never suggest a damaged copy as the best one.

### Google Takeout

The main purpose is to find photos in Google Photos that are missing from the collection, and bring in the ones the user wants.

- Work from an extracted Takeout. Warn if parts appear to be missing, since a photo and its `.json` file can be in different archives.
- Expect a mix: photos stored in original quality usually match exactly, while those stored in a reduced quality need visual matching.
- Match each `.json` file to its photo even where Google has shortened or altered the name.
- The same photo can appear in both a year folder and album folders. Count it once, and record the album names.
- Treat `-edited` files as separate versions linked to their original, not as compressed copies.
- The comparison reports four groups: **only in Takeout** (shown first), Takeout has the better copy, collection has the better copy, and already in the collection. Each group can be selected in one click, ready for Copy or Move.
- The `.json` files are always read to help with matching and to supply missing dates. Writing their details into photos happens only through **Import Takeout details** in the Advanced menu:
  - Select the Takeout photos in one pane, with the folder or collection to update open in the other.
  - Only confirmed matches are updated, and only empty fields are filled unless the user chooses to replace existing values.
  - Ask each time how to store Google favorites: the keyword `Google favorite`, 5 stars, or not at all.
  - Updating photos in a collection needs the second warning to be waived, once for the whole batch.

## Related files

Selecting one selects the group. The group moves, sorts and renames together, sharing a base name and folder.

- RAW + JPEG pairs
- Live Photos (`.heic`/`.jpg` + `.mov`)
- `.xmp` sidecars
- Google Takeout `.json` sidecars
- Parts of a split video recording

If copies of the same photo have different sidecars, keep all the sidecars and flag them.

## File types

- **Photos:** JPG, PNG, HEIC/HEIF, TIFF, WebP, GIF, BMP
- **RAW:** DNG, CR2, CR3, NEF, ARW, RAF, ORF, RW2
- **Video:** MP4, MOV, M4V, 3GP, AVI, MTS/M2TS, MKV, WMV, MPG, VOB (from DVDs), ISO (images of video DVDs; the longest film counts when matching)
- **Other files:** visible in the panes and usable in basic operations, with a filter to hide them

## Determining capture dates

Use the first plausible capture date found:

1. A date in an `.xmp` sidecar written by this tool
2. EXIF `DateTimeOriginal`, then `CreateDate`; for video, a date with a UTC offset, then the standard creation date
3. Google Takeout sidecar
4. Date pattern in the file name (e.g. `IMG_20190704_153000`)
5. Date in the folder name
6. File modified time, marked **low confidence**

The collection includes photos from before 1990, so old dates are valid. Reject only dates in the future, before 1840, or exactly matching a known camera default such as 1980-01-01 00:00. Scanners often record the day of scanning as the date taken, so treat the date as low confidence when the file appears to come from a scanner. Dates the user has set with this tool are always accepted. Record which rule supplied each date. When sorting, low-confidence dates go in a `No date` folder unless the user accepts them. Finding a date this way does not write it to the file; that takes a Set date taken operation.

## Windows specifics

- Support paths longer than 260 characters, Unicode names and case-insensitive name conflicts.
- Preserve file created and modified times when copying and moving.
- **OneDrive and similar folders:** detect online-only files and ask before reading them, because reading triggers a download. State the number and size of files first. Duplicate checks and the collection list never trigger downloads; they mark such files "not checked (online only)" and say how many. Deleting or moving files there also affects the cloud copy and other devices, so the dry run says so.
- **Network drives:** support both mapped letters and `\\server\share` paths. Change notifications can be unreliable, so also rescan at startup and on refresh. Limit parallel reads, and cope with the connection dropping mid-operation.
- **Phones** connected by cable are not supported as a pane. Copy their photos to a drive first.
- Do not follow junctions or symbolic links. Show them as links.
- Identify removable drives by volume ID, not drive letter.
- Block operations that would put a folder inside itself.
- Check free space and file system limits (FAT32 has a 4 GB file maximum) during the dry run.
- Handle locked, corrupt and zero-byte files, and drives disconnected mid-operation, without stopping the rest.
- Refresh the panes when files change outside the tool.

## Portable app and saved state

**Portable.** The app is a folder that runs from anywhere, including a USB drive.

- No installer, administrator rights, registry entries, services or file associations.
- Everything needed is in the app folder, including the .NET runtime, ExifTool, FFmpeg and the place-name data. Nothing has to be installed first.
- The app never writes to its own folder, so it also runs from a read-only location.
- To update, replace the folder. To remove, delete the folder and the saved state.

**Saved state** goes in `%LOCALAPPDATA%\FamilyPhotoConsolidator\`, and nowhere else:

| Saved | Contents |
|---|---|
| Settings | Preferences, font size, default time zone, sort and rename presets |
| Session | Window layout, overlay position, folder open in each pane, view, columns, thumbnail size, sort, filters |
| Catalog | Hashes, metadata, folder marks (Collection, Protected), and duplicates found and ignored |
| Operations | Log for undo, interrupted operations, videos waiting for review |
| Cache | Thumbnails and map images, with a size limit; safe to delete at any time |

- Save as changes happen, so that a crash loses nothing important. The app reopens where the user left off.
- State belongs to the Windows user on that PC. It does not travel with the app folder to another computer.
- Use `Local` rather than `Roaming`, because the catalog and cache can be large.
- A newer app version upgrades existing state after backing it up. An older version refuses to open newer state rather than damaging it.
- Only one instance runs at a time per user, even if started from different folders.
- If the catalog is lost, no photos are affected, and it can be rebuilt by rescanning. Undo history, folder marks, ignored duplicates and presets cannot, so back those up automatically and offer export and import.
- Temporary copies of photos and videos go on the target drive, not in AppData.
- Settings has buttons to open the state folder and clear the cache.

## Proposed technology

The app is made for the user's own use, and its code is public under the GPL v3. Keep it simple: no help system and no code signing.

- C# on the current .NET LTS release (.NET 10), with a WPF interface, published self-contained for 64-bit Windows
- SQLite for the catalog and operation log; JSON for settings and session
- `MetadataExtractor` for fast metadata reading; ExifTool, bundled with the app, for writing and for formats the former does not cover
- FFmpeg, bundled with the app, for container upgrades, verification, video thumbnails and media details
- LibVLCSharp as the candidate for playback, since it does not depend on codecs installed in Windows
- A bundled place-name dataset such as GeoNames for turning GPS coordinates into place names
- The map is drawn by the app itself (`MapView` in Core, `MapSurface` in App), because tiles, pins and a circle need little code. This replaced Mapsui, which was the earlier preference
- xUnit for tests

Structure: `src/Core` (scanning, comparison, operations; no UI dependencies), `src/App` (WPF), `tests`. How to build and release is in `README.md` and `docs/releasing.md`.

Key design: each operation is a pure function from selection, target, options and a snapshot of the files to a **plan**, which is a list of individual steps. The preview draws the plan, the summary counts it, the executor runs it, and the log stores it for undo. Preview and execution must never use separate logic.

Design target: 200,000 files / 2 TB in total, across internal and USB drives, a network drive and OneDrive, with responsive panes. Scan, hash and load thumbnails in the background. Compute SHA-256 only when sizes and the first and last 64 KB match. Compute image-data hashes only when the picture-data length, read from the file layout, matches. SHA-256 is fast enough that the read, not the hash, takes the time, so no weaker hash is used. Cache both by path, size and modified time, and refresh them after the app's own edits. Limit parallel reads on spinning disks.

## Acceptance tests

Run only against generated or copied fixtures, **never the user's real photos**.

- A dry run followed by Cancel leaves every photo file and folder unchanged.
- The result on disk after execution matches the confirmed preview exactly.
- A file changed between preview and execution is skipped and reported.
- No operation can run without confirmation.
- A Copy or Move that includes duplicates cannot run until the user has chosen what to do with them. Files left behind remain unchanged in the source.
- Files with the same name but different content both survive under default settings.
- Copying the same source twice into the same target folder, leaving matches behind, copies nothing the second time, even if the photos were rearranged under that folder.
- Killing the app mid-operation loses no file, and both resume and undo work.
- A corrupted copy is detected, never given its final name, and its original is kept.
- Undoing a move, sort or rename restores the previous paths and names.
- A metadata edit leaves the image data identical and all unedited tags unchanged. Undoing it restores the previous tag values.
- A photo whose tags were edited in the collection is still recognized when its original is copied into the same folder again.
- Copies resized to 16 MP and 3 MP and recompressed at several quality levels are matched to their originals, with and without metadata.
- Each compressed burst frame is matched to its own original. When that original is missing from the collection, it is not matched to a neighboring frame.
- No two different shots from the burst and look-alike test sets are called compressed copies.
- Time zone handling is correct across daylight saving changes, for both photos and videos.
- Editing a video's tags leaves its video and audio streams identical, and it still plays.
- A container upgrade produces identical decoded video and audio, keeps the original's date and GPS, and leaves no sidecar. A failed verification keeps the original and discards the new file.
- No original is deleted by a container upgrade until the user chooses Delete in the review step. Closing the review or the app keeps both files.
- Copying an original into a folder that holds its upgraded version, leaving matches behind, copies nothing.
- In a mixed selection, every edit a format cannot store is listed in the dry run and the results.
- A map operation opens the map over the pane opposite the selection, and closing it restores that pane exactly.
- Protected folders are unchanged by every operation.
- No operation moves, renames, deletes, overwrites or edits a file already in a collection unless the second warning was waived for that operation. Copying into a collection does not ask for it.
- Every operation works the same when started from the left or the right pane, and always acts on the active pane's selection.
- Buttons, panes and preview areas keep their exact position and size throughout dry runs, progress, alerts and results.
- Checking a collection finds a new duplicate; an ignored one is not listed, including after a restart or a move. A further copy of an ignored photo is.
- The same photo in two collections is not a duplicate.
- The same photo in any two folders of one collection is found, whatever the folders are called.
- Copy and Move find a duplicate under the target folder, and do not look in the rest of the collection.
- Only Check this collection for duplicates makes visual fingerprints of a collection. The automatic check opens only files the catalog does not know yet, and listing files does not open them.
- Duplicate checks never change a photo file or download an online-only one.
- Deleting on a drive without a Recycle Bin puts the file in the holding folder, and undo restores it.
- Clear Undo removes only the files listed in the ticked locations, never a photo in a user folder, and older operations can still be undone afterwards.
- A photo with an approximate date is never sorted into a month or day that was not entered.
- The app runs from a read-only folder on a clean Windows PC without .NET installed, as a standard user, and writes state only to its AppData folder.
- After moving the app folder elsewhere on the same PC, it reopens with the same state.

## Milestones

1. Dual-pane browser with detail columns, previews, photo and video thumbnails, Collection folders, badges, Find duplicates, and duplicate alerts with the ignore list. Covers exact duplicates and copies whose tags differ. Makes no changes to photo files.
2. Dry-run preview, overlay decisions, confirmation, execution, log and undo, with Copy, Move, New folder and Delete. Includes Protected folders, the collection second warning, and related files.
3. Visual matching, Google Takeout comparison and Merge. Duplicate alerts now include compressed copies and possible matches. (Later changed by the user: Merge was removed, and automatic duplicate alerts became the Advanced operation Check this collection for duplicates.)
4. Flatten, Bulk rename, and Sort by date, camera, file and origin.
5. Edit tags and Set date taken for photos and videos, including time zones and sidecars. The Advanced menu, with Upgrade container and Import Takeout details. Sort by tags.
6. Show on map, Find GPS outliers and Set location. Sort by GPS location.

## Open questions

| # | Question | Default used in this draft |
|---|---|---|
| | None at present. | |