# Third-party notices

Family Photo Consolidator is licensed under the GNU GPL v3 (see `LICENSE`). It comes with, or uses, the following work by others, under their own licenses.

## Programs, run as separate processes

| Program | License | Source |
|---|---|---|
| ExifTool 13.68, by Phil Harvey | Same terms as Perl (Artistic License or GPL); see `tools\exiftool\exiftool_files` | <https://exiftool.org> |
| FFmpeg n9.1-34-g0cad0744d7, shared LGPL build by BtbN | LGPL v3; see `tools\ffmpeg\LICENSE.txt` | <https://github.com/FFmpeg/FFmpeg/commit/0cad0744d7>, built with <https://github.com/BtbN/FFmpeg-Builds> |

Neither is modified. FFmpeg's files can be replaced by another compatible build in `tools\ffmpeg`.

## Libraries

| Library | License | Source |
|---|---|---|
| .NET and WPF | MIT | <https://github.com/dotnet> |
| Microsoft.Data.Sqlite | MIT | <https://github.com/dotnet/efcore> |
| MetadataExtractor | Apache 2.0 | <https://github.com/drewnoakes/metadata-extractor-dotnet> |
| XmpCore | BSD, from Adobe's XMP Toolkit | <https://github.com/drewnoakes/xmp-core-dotnet> |
| NodaTime | Apache 2.0 | <https://nodatime.org> |
| SQLitePCLRaw | Apache 2.0 | <https://github.com/ericsink/SQLitePCL.raw> |
| SQLite | Public domain | <https://sqlite.org> |

## Data and maps

- Town names are from [GeoNames](https://www.geonames.org), under [CC BY 4.0](https://creativecommons.org/licenses/by/4.0/): the cities500 extract of 2026-12-11, reduced to name, state, country, position and population.
- Street maps are © [OpenStreetMap contributors](https://www.openstreetmap.org/copyright). Aerial images of the United States are from the USGS National Map. Both are loaded only while a map is open; the app does not include them. Some screenshots in `docs/guide` show OpenStreetMap maps.
