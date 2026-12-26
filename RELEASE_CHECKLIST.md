# Release Checklist

Use this checklist before publishing a new open-source release of KitWright MCP for Unity.

**Quick release:** `scripts~/ship.sh <version>` runs everything below that can be run: it checks that CI is
green on `main`, stamps `CHANGELOG.md`, bumps the version, builds and validates the `.unitypackage`, pushes
`main`, publishes `upm`, the tag and the GitHub Release, and verifies them. `--dry-run` only checks.
OpenUPM follows the tag by itself. What stays manual: the Asset Store upload (Asset Store Publishing Tools,
from the store project, with the Package Manager dependencies ticked) and the "Tests CI cannot run" list.

The local helper `scripts~/release.sh <version>` automates the high-risk mechanical steps:
version bumping, Unity EditMode tests, `.unitypackage` export, pathname validation, SHA/manifest generation,
wrapper packing, and opt-in publishing flags for GitHub, NuGet, and the MCP Registry.

## 1. Repository Hygiene

- [ ] `git status` is clean except for the files intended for the release
- [ ] No local junk is present (`.idea/`, `.DS_Store`, temporary exports, local test files)
- [ ] `package.json` version matches the intended release
- [ ] `CHANGELOG.md` includes the release notes for the target version
- [ ] `README.md`, `README_CN.md`, and `Documentation~/index.md` match the current product behavior

## 2. Unity Smoke Test

- [ ] Test in a clean Unity `2022.3+` project
- [ ] Install the package from the Git URL
- [ ] Open `Window > KitWright > MCP Window`
- [ ] Start the MCP server successfully from the **Server** tab
- [ ] Confirm the configured local endpoint is reachable from an MCP client
- [ ] If the configured port is already in use, verify the server reports the startup failure clearly
- [ ] Run a read-only tool such as `get_scene_info`
- [ ] Run a scene-changing tool such as `create_game_object`
- [ ] Verify interaction logs appear in the MCP Server window
- [ ] Trigger a script recompile and confirm the MCP server recovers correctly

### Tests CI cannot run

The CI runners are headless Linux: no graphics device, no screen, no editor loop between test
frames, and no Hot Reload or URP. The tests that need those skip there, and the **Report skipped
tests** step lists them per leg. Run them once per release in an editor that has what they need:
open a project with both packages as testables, then run the EditMode suite from the Test Runner
window. Batchmode will not do, since it skips these tests too.

- [ ] `ScreenshotFunctionsTests`: capture read-back and the hidden tab (graphics device)
- [ ] `EditorWindowInteractionFunctionsTests`: UI Toolkit click (rendered view)
- [ ] `EditorThreadHelperStallTests.SinceLastPump_IsFreshWhileTheEditorIsRunningThisTest` (editor loop ticking) and `AProgressBar_IsReportedAsWorkAndNotAsAQuestion` (a Windows editor's progress window)
- [ ] The patch engine's parity suite (unity-mcp-pro `Tests~/parity`, about 3 hours; CI has no Editor to patch): every case answers what it expects
- [ ] `HotReloadInteropTests` (SingularityGroup Hot Reload installed: the canaries that pin the plugin's reflected members skip without it), and the Volume tools' tests (URP installed)
- [ ] Hot Reload verdicts (plugin installed, server running): in Play Mode edit a method body, then `request_recompile` answers `verdict` `applied` and the game runs the new code; add a field to a struct and it answers `HOT_RELOAD_NEEDS_RECOMPILE`, and with `exit_play_mode=true` Unity compiles; break the syntax and it answers `COMPILATION_FAILED` with the `error CS` line; with no edit it answers at once
- [ ] KitWright patch engine verdicts (unity-mcp-pro installed, patch server built): in Play Mode edit a method body, then `request_recompile` answers that the engine patched it (`verdicts` `applied`) and the game runs the new code; add a field to a struct and it answers `HOT_RELOAD_NEEDS_RECOMPILE`, and with `exit_play_mode=true` Unity compiles; break the syntax and it answers `COMPILATION_FAILED` with the `error CS` line
- [ ] Same engine in Edit Mode: a method body edit answers patched without a recompile, and a change it cannot patch (a new field) falls back to a full compile; `get_code_patching_status` lists the engine with `compile_pipeline_suppressed` true
- [ ] `InputSimulationFunctionsTests.SimulateMouseDrag_WhilePausedTakesItsDurationAndNoLonger` (graphics device)
- [ ] `PowerThrottlingTests` and `ProjectSkillsManagerTests.ApplyConfiguration_AFailedRemovalIsRetriedOnTheNextApply` (Windows)
- [ ] `UIControlFunctionsTests` and `UICreationToolsTests` TextMeshPro cases (TMP Essential Resources imported), `PrefabFunctionsTests.ClosePrefabStage_OnAnUntouchedPackagePrefab_ClosesWithoutWritingIt` (a registry package that ships a prefab), `SceneAndModuleToolsTests.TheAddressableToolsKeepAnEntryAndSeeAFolderEntry` (Addressables), `MCPToolExporterTests.MinimalListsNoneOfTheInstalledAddOnsTools` (the add-on)
- [ ] `PortedUnityToolsTests.Build_RunsAStandalonePlayerBuildToCompletion` (a Windows editor with Windows Mono build support; Explicit, so run it by name)
- [ ] Add-on: `UIReconstructToolsTests`, the whole match pipeline (graphics device), and `RuntimeToolsPlayModeTests` drag and scroll (a screen larger than 640x480)

A skip in CI whose reason `scripts~/report_test_skips.py` does not list fails the build. Add the reason
there only when the test needs something the runners do not have, and name the test here.

## 3. MCP Client Verification

- [ ] Verify at least one primary client can connect (`Claude Code`, `Cursor`, `Codex`, etc.)
- [ ] Confirm `tools/list` returns the expected tool set
- [ ] Confirm a tool call succeeds end-to-end from the external client
- [ ] Verify the one-click config output still matches the documented config snippets

## 4. Docs and API Surface

- [ ] Custom tool examples use `[ToolProvider]`
- [ ] Any newly added tool has a clear `[Description]` and `[ToolParam]` metadata
- [ ] Any user-visible behavior change is documented

## 5. GitHub Release Readiness

- [ ] `.github/workflows/ci.yml` passes
- [ ] PR checklist still reflects the current release process
- [ ] License file is present and correct
- [ ] Repository description/topics are set on GitHub
- [ ] Initial tags or release tags follow the chosen versioning scheme
- [ ] The `.unitypackage` was exported from an explicit filtered asset list, without `IncludeDependencies` or `IncludeLibraryAssets`
- [ ] The `.unitypackage` contains only `Assets/unity-mcp` paths; verify there are no `ProjectSettings/`, `Packages/`, `Library/`, `Tests/`, `CLAUDE.md`, or local token entries before upload
- [ ] The `.unitypackage` has a `packagemanagermanifest` entry listing the `package.json` dependencies, so Unity's import window offers to install them (`release.sh` adds it)

## 6. Publish

- [ ] Commit the release changes with a clear release-oriented message
- [ ] Create and push the release tag
- [ ] Create the GitHub Release notes
- [ ] Verify the public repository renders the README and package documentation correctly

## 6b. Asset Store Channel

Asset Store buyers update through Package Manager, so this channel ships separately from the GitHub release.

- [ ] `git checkout asset-store && git merge main`
- [ ] `UpdateChecker.IsAssetStoreBuild` returns `true` on `asset-store` (a merge from `main` must not flip it back)
- [ ] Export with `scripts~/release.sh <version>` on `asset-store`, without `--publish-github`
- [ ] Upload the `.unitypackage` in the Asset Store Publisher Portal and wait for approval
- [ ] After approval, set `tag_name` in `.github/asset-store-version.json` on `main` to the approved version; Asset Store builds only see an update once it changes

## 7. Post-Release

- [ ] Re-test installation from the public Git URL
- [ ] Check the GitHub release page for broken links or formatting issues
- [ ] Announce the release where appropriate
