# Joint Metashare acceptance on macOS

Run from the pacanido test checkout. Supply the three implementing repositories as arguments. Each input defaults to its own HEAD. The runner resolves commits once, prints the full IDs and extracts Git archives under a private temporary directory. It ignores uncommitted changes. The test checkout is never used as an implicit server input.

## Reproduce the December 17 run

Set `SERVER_SRC`, `METASHARE_SRC` and `EDITOR_SRC` to the corresponding Git checkout roots. Use a logged-in Mac with Xcode, Swift 6, Python 3, Node 24, npm, .NET SDK 10.0.405, SQLite, FFmpeg, ffprobe and Docker on PATH. The local NuGet and npm caches must contain the pinned dependencies. Install the matching Playwright Chromium headless shell and have `postgres:18-alpine` and `rustfs/rustfs:1.0.4` available locally before starting. The runner disables registry downloads. For native runs the invoking terminal needs macOS Accessibility access and an unlocked desktop.

```bash
export SERVER_REV=1edd5f416f2d714912d88eba8ccdde0c8ad07c2d
export METASHARE_REV=28223b392039de4992a5d98dab159ce7a29a1281
export EDITOR_REV=31381f976d3d928bd9111b1a3a591e63e5db973b

joint_acceptance() {
    tests/joint/run.sh "$SERVER_SRC" "$METASHARE_SRC" "$EDITOR_SRC"
}
NATIVE=1 joint_acceptance
ALIAS_UI=1 joint_acceptance
MEDIA=1 joint_acceptance
PREVIEWS=1 joint_acceptance
CONTEXTS=1 joint_acceptance
BASELINE_ONLY=1 joint_acceptance
SYNTHETIC_ONLY=1 joint_acceptance
LEGACY=mac SERVER_REV=f3c2201a1ebaa7909b7e940916c17fa8da973c37 joint_acceptance
LEGACY=server SERVER_REV=f3c2201a1ebaa7909b7e940916c17fa8da973c37 joint_acceptance
LEGACY=share METASHARE_REV=a97fdac209e4e1d057ed180c357feade9997b221 joint_acceptance
```

Use one mode at a time. An ordinary invocation uses the production Swift client through the Editor's test driver and opens no native app. Review and correction use separate Chromium contexts signed in through the web API.

| Mode | Scope |
| --- | --- |
| `NATIVE=1` | Drive the initial no-file contribution in an Xcode Debug app through macOS Accessibility. Follow-up conflicts and rejection use the Swift driver. |
| `ALIAS_UI=1` | Confirm the profile, save three aliases and check negative and positive searches in the native app. Read back the saved values via the admin API. |
| `MEDIA=1` | Generate an MP4, disable local preview and sprite generation, wait for the real scanner and verify assignment, playable version and original bytes. |
| `PREVIEWS=1` | Repeat the media run with preview generation enabled after the first validated proposal. Require exactly one revision increment, refusal of the stale submit, an empty feed and a successful fresh review. |
| `CONTEXTS=1` | Use two separate TestHosts, databases and buckets with overlapping remote IDs. |
| `BASELINE_ONLY=1` | Run the Editor's own integration suite against pacanido, including multipart studio assignment and undo. No Metashare instance is involved. |
| `SYNTHETIC_ONLY=1` | Run the server Metashare tests with synthetic HTTP responses. |
| `LEGACY=mac` | Connect the current native app to the specified older server, check unavailable controls and confirm a saved title via playback. |
| `LEGACY=server` or `LEGACY=share` | Exercise only the specified service compatibility checks. Select a corresponding older revision explicitly. |

## Same-window search diagnostic

```bash
NATIVE=1 NATIVE_SEARCH=1 joint_acceptance
```

This optional diagnostic extends the native run. It edits and searches the three aliases, clears the search with the toolbar control, selects the video and checks the title and enabled contribution button in the same window. If a sheet offers both Discard and Cancel after clearing the search, the helper selects Cancel. It never discards edits. A temporary loopback HTTP forwarding port counts the Mac's binding status GETs separately from the harness. It forwards requests to the real server, without recording request or response content. The helper also checks for the connection review message if a control is missing. See the [automation observations](evidence.md#automation-limits) before interpreting this diagnostic.

## Historical studio failure

To reproduce the earlier failure only, keep the same services and run the following command after defining the function above. This intentionally selects the earlier Editor and expects a failing suite. The regular baseline uses the corrected version.

```bash
EDITOR_REV=c5954e488508c8426f5e58ee1daa76903f53eddd BASELINE_ONLY=1 joint_acceptance
```

## Interpretation and isolation

- Treat only the final completion message with exit 0 as a passing joint run. Exit 2 with OPEN lines means optional capabilities needed for the full run were absent. Baseline mode prints its Swift summary and skips. A missing build dependency, browser, automation permission or failure to locate a control requires investigation before drawing a product conclusion.
- The pacanido server and the private Metashare TestHost run as local processes. The only change in the disposable TestHost entry point supplies a loopback socket factory for Kestrel. The web application is built from the same Metashare snapshot. Storage uses a private bucket in a dedicated RustFS container. PostgreSQL and RustFS publish ephemeral loopback ports. Each run creates separate admin, viewer, reviewer, contributor and reader identities. Only the reader key reaches the pacanido metadata source.
- The native app uses a random fixture bundle ID, the real sandbox and a separate Keychain service. The helper targets that PID, reads labels from the app resources and accepts credentials on stdin. The driver receives a private input file. No recording, trace or persistent report contains payloads or proofs. The server keeps its own proof in temporary application state. Cleanup removes run data and containers. macOS can retain a protected empty sandbox registration outside the temporary directory.
- Direct publisher setup and subsequent remote edits use the Contribution API. The harness changes only the scheduler deadline in the temporary SQLite database to avoid waiting 15 minutes per check. It waits for the hosted worker, including a live cycle without restarting. It never writes metadata, links or decisions directly to the database. Network failure stops the actual share, preserving its database and storage for restart.
- See [the verification record](evidence.md) for what was actually observed. These focused checks cover portions of E0, E1, E2, E5 and E7. Full milestone and release acceptance remain separate.
