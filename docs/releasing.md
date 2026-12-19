# Making a release

Three words that are easily confused:

| Word | Meaning |
|---|---|
| **Build** | The app made from the code. Goes into `artifacts`, is never committed, and can be made again at any time |
| **Tag** | A permanent name for one commit, such as `v2026.12.19`. It records exactly which code a version was made from |
| **Release** | A page on GitHub attached to a tag, with notes and the finished zip to download |

## Version numbers

The version is the date of the release: `2026.12.19`. It is written in one place, `Directory.Build.props`. The app shows it in Settings. A second release on one day gets a fourth number: `2026.12.19.1`.

## Steps

1. Set `<Version>` in `Directory.Build.props` to today's date.
2. In `CHANGELOG.md`, rename "Unreleased" to that version, and start a new empty "Unreleased" above it.
3. Commit, push, and wait for the green check mark on GitHub.
4. In GitHub Desktop, open **History**, right-click that commit, choose **Create Tag**, type `v` and the version (`v2026.12.19`), and push.
5. GitHub tests, builds and zips the app. This is listed under **Actions**. It stops if the tag and the version differ.
6. Open **Releases** on GitHub. Download the zip from the new draft, try it, copy the notes from `CHANGELOG.md`, and choose **Publish release**.

To try a version on this PC first, run `scripts\publish.ps1`. It does the same and puts the result in `artifacts\release`.

## The build tools

`scripts\get-tools.ps1` downloads fixed versions of ExifTool and FFmpeg and checks their SHA-256. They are updated on purpose rather than automatically, so that a build never changes by itself and a release holds exactly what was tested.

Every few months, or before a bigger release:

1. For FFmpeg, find the last build of a month on the [builder's releases page](https://github.com/BtbN/FFmpeg-Builds/releases), and the file ending in `win64-lgpl-shared-9.1.zip`. Month-end builds are kept for about two years, other days only about two weeks. For ExifTool, use the version on [exiftool.org](https://exiftool.org).
2. Change the version, archive name, SHA-256 and address in the script, and the version in `THIRD-PARTY-NOTICES.md`.
3. Run `scripts\publish.ps1` on a PC that can show HEIC photos. Commit only if all tests pass.
