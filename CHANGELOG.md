# Changelog

Format: [Keep a Changelog](https://keepachangelog.com/) · Versioning: [SemVer](https://semver.org/).

## [0.9.0] - Unreleased

First public release, published as a pre-release: DevSuite Hub and CacheSweep. No earlier
version was ever published.

### DevSuite Hub
- The screen that opens first. Lists the modules beside it and starts one when asked
- No network code, no download, no catalog; it does no work until a button is pressed
- Starts only the programs on its own fixed list, never another executable in the folder

### Report mode (all apps)
- `<App>.exe --report [--out <file>]` runs the app's read-only scan without a window and writes
  the result as JSON; a scan made in the window is saved the same way
- Default file: `results\<App>-latest.json` beside the exe, so a script or another tool can read
  the last result
- Measures and lists only: nothing is cleared, deleted or moved in this mode
- Supported now: CacheSweep (`--report`), RepoSweep (`--report <folder>... [--efu <file>]`)

### RepoSweep (experimental)
- Finds copies of the same project across chosen folders: same GitHub address, same first commit,
  or mostly the same files; marks the newest or fullest copy
- Shows per folder: git state (changed files, unpushed commits, stashes), rebuildable weight
  (node_modules, build output, engine caches) and big files, with a suggestion: keep, can go,
  push first or archive
- Opens on a plain summary: how much can be cleared safely, the biggest items, what needs a push
  first, and how the judgement is made; every row says why it is listed
- Clearing: pick extra copies or rebuildable folders, read the confirmation, and they go to the
  Recycle Bin (Windows asks before anything too large for the bin). Anything with changed files or
  unpushed commits is never offered, and nothing outside the chosen folders can be picked
- An Everything file list (.efu) beside it or dropped on the window is used instead of walking the disk

### CacheSweep
- Measures about thirty developer-tool caches in parallel, only when Scan is pressed, with
  a working cancel button
- Nothing selected in advance; every row says what deleting it costs
- Confirmation window listing every path, opening on "Keep everything"
- A cache whose owning tool is running is held back and reported
- Temp files newer than seven days, `_npx` folders and browser profiles beside Playwright
  are kept
- Items that are costly to get back are hidden until turned on in Settings
- Unity Asset Store downloads and the `User Data` folder of every Chrome channel are
  protected at path level and re-checked right before each deletion
- Custom folders pass a guard when added, when settings load and again before deletion
- Every check judges where a path really leads, through junctions, symlinks and substituted
  drives; a path that cannot be resolved is refused
- Links inside a cache are unlinked, never followed; read-only files are handled
- Recycle Bin mode, honest about items too large for the bin; CSV and JSON export
- Refuses to close during a delete; cancelling stops between files and reports what remains
- Only one copy runs at a time
- Shows the last scan as soon as it opens, without measuring anything
- Quick scan re-measures only folders that look changed; Full scan measures everything
- Sizes reused from an earlier scan are marked with `~` and measured again before the
  confirmation
- Exports say which sizes are estimates
- New layout: one scrolling window with free space, cache total and change since the last scan
  at the top, and flat rows below
- Small draggable panel and round icon, always on top, with free disk space updated live. They
  measure folders only on request and cannot delete

### Project
- English by default; Turkish ships as a separate package with `lang.json`
- Build driven by manifests, with no SDK or dependency; writes only to its output folders
- Per-user installer, portable zips, `SHA256SUMS.txt`; a version tag creates a draft release
  for review
- Tests for the guard, the delete engine and the Hub, opening no window

### Experimental, not part of the release
- MCP Control, MCP Setup and Skill Manager moved to `extras/`, built only with `-Extras`.
  See [extras/README.md](extras/README.md) for their known problems
