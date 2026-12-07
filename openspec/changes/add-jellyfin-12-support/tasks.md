# Tasks: Jellyfin 12 support

## 1. Phase A: RC window (now)

- [x] 1.1 Compile probe against `12.0.0-rc2`: confirmed net10.0-only packages (NU1202 on net9.0), 2026-07-06; this is what makes SDK adoption a stream split
- [x] 1.2 Publish this plan (openspec change + README compatibility statement)
- [x] 1.3 csproj: `TargetFramework`, `JellyfinSdkVersion`, `DataProtectionVersion` and `MsExtensionsVersion` are overridable MSBuild properties; defaults unchanged (net9.0 / 10.11.9). Verified: default build/restore identical, and `-p:JellyfinSdkVersion=12.1.0` alone reproduces NU1202, proving the property reaches the PackageReference
- [x] 1.4 ci.yml: non-blocking `jellyfin-12-prerelease` job: setup-dotnet 9+10, build + unit tests on net10.0 against pinned **`12.1.0` stable** (the RC pin in the original plan is obsolete, see 2.0 below), `continue-on-error`, with a notice on pass and a warning carrying the first errors on fail
- [x] 1.5 Verify dependabot surfaces the `12.0.0` stable bump when it ships (allowlist covers `Jellyfin.*`; confirm major bumps are not filtered). Checked 2026-10-13: it does not. `12.0.0` and `12.1.0` have been on NuGet since at least 2026-09-16, yet Dependabot only ever offered `10.11.11` (#65, #123, both closed under the floor policy); its NuGet updater skips versions whose only target (net10.0) the project cannot use. The non-blocking `Jellyfin 12 probe` CI job (1.4) is the signal instead
- [x] 1.6 / 2.4 Smoke test run 2026-09-16 against **12.0.0 stable** (not an RC), throwaway docker container, isolated name/port, no shared volumes, removed after. Shipped v2.4.1 artifact loads on Jellyfin 12: `Loaded assembly Jellyscribe, Version=2.4.1.0` then `Loaded plugin: Jellyscribe 2.4.1.0`, and its own `Jellyscribe Sidebar Registration` scheduled task ran to completion. No errors, server healthy. **Found: Jellyfin 12 moved the plugin directory from `config/data/plugins/` to `config/plugins/`** (marker file `.jellyfin-plugin`); placed in the old path the plugin is silently ignored with no log line at all. Catalog install on 12 and an end-to-end sync were NOT covered (needs real Letterboxd credentials); documented as remaining gaps
- [x] 1.7 Private ops repo: add "error categories segmented by jellyfin_version" to the monthly report watch list (tracked there, not here). Confirmed 2026-10-13: the monthly report template segments error categories by Jellyfin major version while a major is in RC or rolling out

## 2. Phase B: 12.0.0 stable ships

- [x] 2.0 **Stable has shipped.** As of 2026-09-16 NuGet carries `12.0.0` AND `12.1.0`; the plan above was written against rc2/rc3. Re-probed both on 2026-09-16: still `lib/net10.0` only, so the stream-split analysis in design.md holds unchanged and the floor policy is unaffected. Phase B is now live, not hypothetical.

- [x] 2.1 CI leg points at `12.1.0` stable (newer than `12.0.0`; both are net10.0-only). Whether the suite passes is what the probe now reports on every PR
- [x] 2.2 Floor decision on the dependabot SDK-12 PR: default is close-without-merge and stay on the 10.11.9 floor (merging = net10.0 = dropping every 10.11 user; see design). Settled 2026-10-13: no such PR can arrive (see 1.5), and the floor stays at 10.11.9; adopting the 12 SDK is Phase C, started deliberately, never from a Dependabot PR
- [x] 2.3 README declares 12.x support explicitly, backed by the 1.6 result, and documents the plugin-directory move. Site release notes carry the same. Original wording: declare 12.0 support explicitly ("runs on 10.11.x and 12.x from one release"), with migration guidance covering Jellyfin's remove-plugins-before-migrating advice (RC3 notes escalated this to "disable all external plugins") and that config + sync history survive a remove/reinstall
- [x] 2.4 Covered by 1.6 above: the smoke test was run directly against 12.0.0 stable
- [x] 2.5 Re-verified 2026-12-02 with the released v2.15.2 artifact on **12.4.0** stable (throwaway local container, removed after). `Loaded plugin: Jellyscribe 2.15.2.0`, status Active; every dashboard endpoint, both config pages, the three static assets and the injected `sidebar.js` tag answered 200, and an unauthenticated call answered 401; all seven Letterboxd and Serializd scheduled tasks ran to `Completed` with no accounts linked; no error or warning line named the plugin. Read from the server's own assemblies: `IPlaylistManager.AddItemToPlaylistAsync` on 12.4 is still `(Guid, IReadOnlyCollection<Guid>, int?, Guid)`, the shape `PlaylistManagerCompat` binds, and all 56 server types and 107 server members the plugin references exist there (matched by name and parameter count, not full signature). Still not covered: a sync with real Letterboxd or Serializd credentials on 12, a playlist actually written on 12, and a catalog install on 12

## 3. Phase C: SDK adoption / stream split (only when a 12-only API is needed or ABI breaks)

- [ ] 3.1 Open a dedicated openspec change for the split before starting it
- [ ] 3.2 New minor: net10.0 + SDK 12.0.x, `targetAbi.txt` → 12.0.0.0 in the same PR (version-gate enforces both rules)
- [ ] 3.3 Verify manifest routing: a 10.11 server is still offered the last 10.11-floor version; a 12 server gets the new line
- [ ] 3.4 Cut `maintenance/10.11` branch from the last 10.11-floor tag; document the backport policy and the maintenance end condition (fleet supermajority on 12, or 6 months, whichever first)
- [ ] 3.5 Announce on the site + release notes; update the README compatibility statement
