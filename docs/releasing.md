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

`scripts\get-tools.ps1` downloads fixed versions of ExifTool and FFmpeg and checks their SHA-256. The builder of FFmpeg deletes daily builds after about two weeks, so a copy of both archives is kept in this repository's own release named `build-tools-1`, where the script looks second.

When updating a tool: put the new archives in a new release (`build-tools-2`), change the script, and run all tests. Mark that release as a pre-release, so that it is not offered as the latest version of the app.
