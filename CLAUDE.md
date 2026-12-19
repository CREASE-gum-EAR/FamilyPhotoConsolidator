# Family Photo Consolidator

The specification is in `docs/specification.md` and is imported here in full. It is binding, above all its safety rules.

@docs/specification.md

## Working in this repository

- **Public repository.** Never commit personal details: real names, user folder paths, computer or server names, descriptions of the user's own photos, or pictures of them. Screenshots show generated photos only.
- **Tests** run against generated files only, never the user's real photos.
- Everything built goes into `artifacts`, downloads into `tools`. Neither is in Git.

| To | Run |
|---|---|
| Get ExifTool and FFmpeg (once) | `scripts\get-tools.ps1` |
| Build and test | `dotnet test FamilyPhotoConsolidator.slnx` |
| Make the finished app and zip | `scripts\publish.ps1` |
| Try the app with throwaway settings | `FamilyPhotoConsolidator.exe --state <folder>` |

- The publish script refuses to run while the app is open from the release folder. Never close the user's app; ask.
- Folders inside `src/Core` and `src/App` only group files. Each project has one namespace.
- The version is in `Directory.Build.props` only, and is the release date. See `docs/releasing.md`.
- After a change the user would notice: add a line under "Unreleased" in `CHANGELOG.md`, and update the specification and `docs/guide/guide-template.html` where they describe it.
- Known gaps and what was tested are in `docs/status.md`.
