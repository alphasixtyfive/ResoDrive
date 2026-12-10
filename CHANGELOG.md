# Changelog

## [0.3.66] (10 December 2026)

* Keep legacy directory migration reversible if Windows security settings cannot be saved, and stop before changing the installation when Windows Installer rollback is disabled.
* Finish migration and remove its temporary tasks while preserving unrelated files in the old program folder.
* Reject inconsistent resumed downloads and improve background drive operation tracking and recovery.

## [0.3.65] (10 December 2026)

* Explain when Windows cannot start the installer with administrator rights and keep drives stopped while an update is active.
* Restore missing application files through repair and show a warning when moving settings takes too long.

## [0.3.64] (9 December 2026)

* Fix dropdown menus that could open invisibly, including the profile and storage type choices in Add drive.

## [0.3.63] (6 December 2026)

* Protect cached files with missing upload metadata and keep healthy drives available when another drive has cache trouble.
* Recheck metadata that rclone is rewriting before reporting damage.
* Sign the app and installer with the ResoDrive internal certificate for managed Windows PCs.

## [0.3.62] (6 December 2026)

* Check large caches for pending uploads so clean drives can disconnect and the app can exit or update.
* Detect overlapping drive locations across different connection names when their server, account, and folders can be verified.
* Keep valid drives available when an individual settings entry is invalid and retry temporary failures in the background service.
* Offer recovery for an unresponsive drive when its uploads are confirmed clear, and retain pending files through supported credential changes.
* Prevent interrupted sync jobs from continuing after the background service stops unexpectedly.
* Include new recovery backups in Nextcloud remote wipe and keep completed cache recovery results across restarts.
* Check large caches before taking the lock used to launch drives. Limit simultaneous protected configuration reads during startup.
* Preserve live drives for verification and adoption when the background host encounters an unexpected fault.

## [0.3.61] (6 December 2026)

* Check drive health independently and keep slow drive checks from delaying unrelated mount commands.
* Show cache recovery progress, the outcome, saved files, and their folder in the same window.
* Preserve the exact previous process error when cache metadata also needs attention.
* Retry temporary installer checksum responses and explain when a checksum is unavailable.

## [0.3.60] (6 December 2026)

* Use software rendering for the desktop window to reduce WPF crashes during Windows display disruptions.

## [0.3.59] (unpublished verification build)

* Show the reason a previous drive session could not be verified in the Log and drive details.
* Retry temporary process checks and confirm exit even when rclone closes its connection before answering the shutdown request.
* Keep drive recovery state independent of the status messages shown in the app.

## [0.3.58] (5 December 2026)

* Let a verified previous drive session finish closing before checking its cache again and mounting the drive.

## [0.3.57] (unpublished verification build)

* Recover stale mount records with no saved cache location when the affected scope is empty and the other cached files remain covered by their own recovery records.
* Verify a previous rclone process with limited Windows query access and request graceful closure when its authenticated status and disk cache both show no pending uploads.
* Offer cache recovery from the drive screen and tray, and retry the same drive after one confirmed recovery operation.
* Use natural punctuation in messages and status text.

## [0.3.56] (unpublished verification build)

* Replaced before publication after a limited rights exit confirmation failure.

## [0.3.55] - 2026-12-05

- Queue independent drives for startup while other drives recover, and limit conflicts from surviving processes to the drives, targets, and cache scopes they may use.
- Clear stale recovery records after checking both cache data and metadata, and retain the mount error if it has a separate cause.
- Preserve damaged entries in a cache archive and mount with the remaining cache when safe. Show archived files and offline recovery options in drive details.

## [0.3.54] - 2026-11-28

- Explain when damaged cache metadata prevents upload checks, with a recovery action in the drive’s error details.
- Back up the affected cached file and metadata and compare a separate server copy before asking rclone to refresh the entry.
- Keep the files available for review when copies differ, files are locked, the cache changes, or recovery is cancelled.
- Identify damaged cache metadata in diagnostic reports while retaining upload protection until a complete check succeeds.
- Update the app’s .NET libraries and build tools, preserving background-error reporting after cleanup and the existing .NET 10 requirements.

## [0.3.53] - 2026-11-27

- Refresh WinFsp status automatically in Settings and drive setup after an external installation, without restarting or resetting edited fields.
- Separate prerequisite refresh from rclone operations, coalesce overlapping checks and stop checks when a window closes.
- Apply temporary file-lock retries to rclone upgrades and interrupted-update inspection, without treating a locked executable as invalid or rolling it back prematurely.
- Keep setup inputs unavailable until initial loading finishes, with Cancel still usable, so late profile initialization cannot overwrite early edits.
- Honor a profile's available drive-letter preference while preserving an existing valid choice; reject premature saves and stale profile or reserved-letter selections.
- Add guarded deployment-profile import through the app, using the active data root and normal migration, validation and write protection. Preserve valid catalogs and back up invalid ones before replacement.

## [0.3.51] - 2026-11-27

- Retry temporary file locks while downloading, checking and installing rclone, with a short wait that can be cancelled.
- Explain when another program keeps an rclone file locked and how to try again.
- Keep an existing locked runtime intact and retain downloaded bytes after a persistent file lock.

## [0.3.50] - 2026-11-13

- Keep caching and rclone options visible in the form, without an Advanced expander or extra labels on existing values.
- Simplify settings wording, clarify that removing a drive or sync job keeps its files, and focus the field that needs fixing when cache settings are invalid.
- Make all dropdowns selection-only, validate required selections on save and preserve valid previously saved custom cache values as choices.
- Preserve verified recovery backups when repairing corrupt drive records and safely handle malformed cache metadata.
- Recognize rclone's cache-off upload queue responses and use its authenticated local control endpoint for graceful shutdown.
- Wait for updater-helper readiness before closing the app, and finalize failures when the helper cannot start.
- Report Windows signature and application-control blocks with useful error codes, including a blocked restart after successful installation.
- Apply for SignPath Foundation's free open-source signing program; this release remains unsigned pending approval and integration.

## [0.3.49] - 2026-11-13 (unpublished verification build)

- Superseded before publication to include selection-only dropdowns in 0.3.50. The existing tag is retained.

## [0.3.48] - 2026-10-30

- Retry drives automatically when their server becomes reachable, including after a VPN connects, and fix starts that could stay queued.
- Keep upload progress visible during brief status checks and reduce repeated connection warnings.
- Allow normal rclone updates while drives and sync jobs keep running.
- Reduce background allocations and repeated startup checks, and avoid rebuilding the transfer popup while it is hidden.
- Open the main window a little taller so the normal Settings page fits without scrolling.
- Include transfer and recovery details, recent runtime history and useful error references in diagnostic reports.
- Fix error reporting that could hide the original crash, and apply the same SFTP host-key checks throughout setup.

## [0.3.47] - 2026-10-30 (unpublished verification build)

- Held for a correction to the updater cleanup test before release.

## [0.3.46] - 2026-10-09

- Recover automatic startup after legacy upgrades when another process remains inaccessible longer than five seconds or Windows denies wait access.
- Recheck the complete process set before moving user data; preserve upload checks, account verification, cancellation, settings, and cached files.

## [0.3.45] - 2026-10-09

- Fix automatic startup after a legacy upgrade when a briefly inaccessible ResoDrive process is still exiting.
- Wait for confirmed process exit before migrating user data, preserving account checks, upload protection, settings, and cached files.

## [0.3.44] - 2026-10-09

- Keep update progress visible while background work stops, avoiding an unnecessary 15-second pause before Setup opens.
- Preserve upload checks, settings, cached files, and the saved CET compatibility choice during the handoff.

## [0.3.43] - 2026-10-09

- Fixed updates that could stop at "Setup could not verify which Windows account owns a running ResoDrive process" even when the app was running under the same account.
- Keep settings and cached files protected during updates. If migration fails, the message now includes a reference for its diagnostic log.
- Added an optional startup compatibility mode for affected older Windows machines. Install with `ResoDrive-Setup.exe ResoDriveDisableCet=1` to disable CET for ResoDrive; repairs and future in-app updates remember the choice. Fresh installations without the option keep CET enabled.

## [0.3.42] - 2026-10-09

- Check each installation directory once, including paths supplied by Windows Installer with a trailing dot.
- Skip waiting for an absent background host while retaining process, account and cached-upload safety checks.
- Finish migration when the previous updater exits during process inspection, while continuing to reject live helpers whose identity cannot be verified.

## [0.3.41] - 2026-10-08 (unpublished verification build)

- Verify isolated recovery tests and retain the diagnosed legacy-helper exit-race correction for the final candidate.

## [0.3.40] - 2026-10-08 (unpublished verification build)

- Diagnose a deadline-sensitive cache recovery test under hosted load. Keep unknown-cache protection and the production inspection deadline unchanged; isolate the real filesystem fixtures and improve their failure diagnostics in the next candidate.

## [0.3.39] - 2026-10-08 (withdrawn download)

- Complete interrupted upgrades while preserving accounts, settings, cached files and local copies. Wait for migration before opening drives or starting sync jobs.
- Use one branded Setup window for future in-app updates. Keep update refresh available and resume interrupted downloads.
- Keep repeated offline warnings and failed scheduled retries quiet until recovery is confirmed.
- Apply reconnect policy changes to waiting retries and preserve pending cached uploads.
- Preserve an explicit disconnect when a manual start is cancelled before launch.
- Preserve newer settings when saving an open drive or sync editor. Explain failed startup or background settings recovery.
- Finish setup recovery before showing its result, and report an automatic mount that could not be confirmed without removing the saved connection.
- Retain the working settings backup during repair and preserve remaining setup files if rollback cannot finish.
- Bound command output draining by the execution timeout and finish owned exit observers before releasing background resources.
- Organize window behavior and presentation into smaller files, reuse immutable status brushes and document ownership and recovery rules.

## [0.3.34] - 2026-10-08

- Move existing installations to the current ResoDrive folders while preserving accounts, settings, cached files and local copies.
- Keep repeated connection failures and failed scheduled retries within one warning episode until recovery is confirmed.
- Refresh transfer rows more efficiently and show when sync status is unavailable.
- Include app version and useful background failure details in protected local diagnostics.

## [0.3.30] - 2026-10-05

- Combine the reviewed drive settings, quieter status and compact log changes with the input-validation and single-progress-window fixes.
- Make the MSI the sole removable Windows app entry. Setup installs prerequisites and the app without retaining a second entry; migrate older Setup installations through one native Setup upgrade.
- Direct older Setup-owned installations to Setup before an MSI-only update can create duplicate entries. Keep repair, removal and upload protection intact.
- Update the test coverage collector to 10.1.0 and refresh all affected lock files.
- Align sidebar icons consistently with their labels, including Settings.

## [0.3.29] - 2026-10-05 (unpublished acceptance build)

- Pass the full native installer gate and desktop upgrade checks. Native Setup removes the older duplicate entry while preserving the accepted MSI and account files.

## [0.3.28] - 2026-10-05 (unpublished acceptance build)

- Validate native installer ownership and older Setup migration. The custom-root repair check exposed that Windows ignores property arguments with `/f`; correct the gate to use reinstall maintenance before publication.

## [0.3.27] - 2026-10-05 (unpublished acceptance build)

- Bring together the drive settings, status and log improvements from withdrawn 0.3.25 and the input-validation and installer fixes reviewed in local 0.3.26.
- Publish with a newer version so both earlier public installations and the local test build can upgrade normally.

## [0.3.26] - 2026-10-05 (local review build)

- Replace text-based Unlimited attempts with an explicit checkbox and a validated numeric limit; keep drafts when toggling and show inline errors.
- Validate setup before connecting and all editor candidates before closing; reject missing modes, duplicate names, malformed paths, ports and control characters.
- Preserve disabled sync intervals and custom cache values; validate sizes, durations and bandwidth options without silently clamping input.
- Bound inline errors, retain them when Advanced changes, and keep controls and buttons visible at small window sizes and larger display scales.
- Let the installer own routine update/install progress, removing the duplicate preparation window while retaining upload blocking and its specific failure message.
- Add input regression tests and an engineering guide requiring validation and compiled UI review before publication. Correct the withdrawn 0.3.25 release.

## [0.3.25] - 2026-10-05 (withdrawn)

- Keep routine upload checks quiet while showing detected transfers, pending files and errors.
- Show the configured server address and port in a clearly disabled drive setting.
- Simplify caching labels and hints, add space around form fields, and align Advanced headings.
- Avoid conflicting drive-letter choices and folder edits during setup; improve focus and truncated-text tooltips.
- Open drive settings immediately with a compact loading message; keep field positions stable and Cancel available.
- Use Fluent-style expanders and consistent disabled controls; preserve custom cache values while typing.
- Give drives a separate activity row that stays hidden during idle checks and retains meaningful warnings; keep drag insertion markers aligned when rows change height.
- Show informative log entries directly, with timestamps, severity and wrapped event text; record observed drive outcomes and component updates, suppress repeated polling failures and sort sync results by their actual time.
- Remove the duplicate performance summary, oversized log tooltips and event popups; keep the interface compact and straightforward.

## [0.3.20] - 2026-10-03

- Show active sync jobs alongside uploads in the compact tray popup, with direction, file counts, progress, speed and remaining time. Keep queued jobs visible and remove completed jobs.
- Animate the tray icon for sync jobs as well as uploads. Rename the tray menu entry to Transfers and keep the same small footer.
- Hide old sync counters when the host disconnects, and keep status accurate after a sync starts, stops or settings reload. Handle incomplete host responses without reporting unfinished work as complete.
- Use transfer wording in the Windows shutdown warning so it covers both uploads and downloads.

## [0.3.19] - 2026-10-03

- Click the tray icon to see a compact upload progress popup with Open ResoDrive and Settings in its footer. It sizes to the queue, keeps scrolling out of the way, and shows when a file is waiting to close or retry.
- Keep pending uploads visible after Explorer finishes copying. Preserve cached files when a drive disconnects or ResoDrive exits, and recover interrupted uploads with their original connection.
- Warn before exit, disconnect, sleep or shutdown interrupts pending work. Exit and disconnect offer an explicit choice to pause uploads; updates still require a verified clear queue.
- Reorder drives with a subtle drag handle, a faint moving row, keyboard shortcuts or a small context menu, and keep the chosen order after restarting. Keep status strips inside their rounded drive and sync cards at different display scales.
- Prevent background recovery from restarting the host during exit or update installation; finish accepted shutdown even if its client disconnects.
- Let the updater finish recording its result while the reopened app reads it, and recover a finalized receipt left by an earlier helper.
- Improve large-queue handling, cancelled process launches, atomic settings saves and temporary-file cleanup. Show unavailable sync status when the host disconnects.
- Reject nested junctions in download destinations before starting a sync, and make destination validation cancellable.
- Allow the revised .19 Setup to replace the earlier .19 installation while preserving user data. Existing .19 users need to run Setup manually because the version number is unchanged.

## [0.3.18] - 2026-09-28

- Let sync jobs address storage connection paths independently of the mounted drive folder, and show those paths on the Sync page.
- Require full remote paths for jobs on drives mounted inside a folder, preventing unintended transfers after an upgrade.
- Clarify managed local copies and Nextcloud remote-wipe boundaries in the sync editor.

## [0.3.17] - 2026-09-25

- For updates started from 0.3.17, finish closing the signed-in user's ResoDrive background work before asking for administrator credentials.
- Let Setup wait for a previous update's ResoDrive process to exit when Windows runs it under a different administrator account; keep installation blocked if work remains or the account cannot be verified.
- Explain the administrator-password requirement and make cross-account setup errors more specific.

## [0.3.16] - 2026-09-25

- Show a pending drive action while automatic mounts are being prepared at startup, then use the background host's reported state.
- Remove the misleading “detected” label from the right side of the rclone row in Settings. Host version checks remain in diagnostics.

## [0.3.15] - 2026-09-25

- Let Setup close a verified leftover ResoDrive window when the background host is absent, and retry a slow host before stopping an upgrade.
- Keep installation blocked when a running host, rclone work, or process identity cannot be verified.
- Allow an unrelated rclone process to keep running during an upgrade only when its own live ResoDrive host can be verified; other unverified work still blocks setup.
- Retry the background host's rclone version check after a startup failure so later storage requests can report the engine without restarting ResoDrive.
- Keep the rclone status on one line in Settings, and record the host's detected version and inspection error code in diagnostic exports alongside the UI component version.
- Recognize safe development and beta rclone version suffixes in the storage identity.

## [0.3.14] - 2026-09-23

- Remove remote-wipe setup labels from drive cards and clarify managed-copy guidance.
- Keep the upload-status warning visible when statistics are unavailable, including when previous counts were zero or unknown.
- Apply the same sync action availability rules in the tray and main window.

## [0.3.13] - 2026-09-21

- Refresh the reported rclone version after the managed engine is installed, repaired or updated, including during first-time setup.

## [0.3.12] - 2026-09-21

- Include the verified bundled rclone version in ResoDrive's storage User-Agent so administrators can distinguish the client and storage engine versions.
- Use the same client identity for mounts, sync jobs, setup checks and Nextcloud remote-wipe requests.

## [0.3.11] - 2026-09-21

- Enable remote wipe for existing Nextcloud app-password connections after updating, without asking users to reconnect.
- Reuse the saved connection details and check for pending wipes before automatic drives start.
- Show remote-wipe setup status beside each drive.
- Replace the 0.3.10 downloads with this version, which also covers existing connections.

## [0.3.10] - 2026-09-21

- Add managed download folders for enrolled Nextcloud accounts. Remote wipe covers these folders even after their sync jobs are removed.
- Use managed folders by default for new enrolled download jobs. Existing external folders and upload originals remain outside wipe coverage.
- Prevent managed folders from being used for uploads, shared between jobs or redirected to another location.
- Keep a wipe pending until all managed files and account data can be removed, including after a crash or restart.
- Wait for a leftover ResoDrive transfer process to exit before completing a wipe after a crash.

## [0.3.9] - 2026-09-21

- Include the ResoDrive version, Windows edition, release, build and architecture in storage requests' User-Agent header.
- Reject unclear Nextcloud wipe responses and keep browser session cookies out of wipe requests.
- Fix wipe recovery for large account lists and protect newly connected accounts from an older wipe recovery attempt.
- Include scheduler data and its backups in remote wipe.
- Show when local cleanup is complete but confirmation to Nextcloud is still pending. Resume cleanup of locked files after a restart.
- Add an administrator guide for enabling, requesting and recovering from Nextcloud remote wipe.

## [0.3.8] - 2026-09-19

- Make the About page easier to read, with a larger icon, clearer version information and keyboard-accessible links.
- Resume interrupted Nextcloud wipes before reconnecting accounts.
- Include settings backups and setup recovery files in cleanup. Keep wipes pending while files are locked or the cache folder points elsewhere.
- Prevent an open app window or setup recovery from restoring account data after a wipe, and remove the stored wipe token once Nextcloud confirms completion.
- Handle slow or oversized wipe responses, check the server's HTTPS port, preserve Nextcloud subdirectory addresses and support larger account lists.

## [0.3.7] - 2026-09-19

- Keep idle drive rows compact and show active or queued uploads beside the domain.
- Pass custom data directories explicitly through the installer and avoid repairing the shared .NET runtime when repairing the app.
- Fix elevated-installer communication with an unelevated legacy host by authenticating its actual Windows account SID. Embed current preparation code in the MSI instead of invoking the old executable.
- Show installer preparation progress and explain shutdown failures.
- Add guarded Nextcloud remote wipe using a DPAPI-protected dedicated app password, same-host HTTPS validation, and the official wipe-check and wipe-success protocol.
- Remove local ResoDrive settings, encrypted configuration, shared cache, scheduler state, ownership state and logs only after the server explicitly returns `wipe: true` following a 401/403 account response.
- Run coordinated application shutdown before Windows Installer checks for files in use, while keeping the upload-safety block when managed work cannot be drained.
- Refresh the latest-release redirect before every update action and send no-cache headers so failed handoffs cannot keep an older version stuck in the UI.
- Add a branded native setup with progress, repair/removal, launch and failure-log actions.
- Stop the installed application during uninstall as well as upgrades, with bounded process waits and preserved user data.
- Bind update downloads and checksum filenames to the exact selected version.
- Show queued and active uploads, cache errors, and unavailable upload status on mounted drives; check again before stopping, reconnecting, exiting, or updating.
- Recheck drive readiness after slow starts and interruptions without killing a recovered live process after a single failed probe.
- Add cancellation to ResoDrive update downloads and clarify local/network mode beside the drive selector.
- Export a privacy-filtered diagnostic report with versions, performance options, mount states and recent UI error references.
- Keep upload warnings when control communication fails, fix rclone cancellation during active updates, and align download progress and cache selectors.

## [0.3.6] - 2026-09-10

- Use the same cache mode, size target, and retention controls when adding and editing drives.
- Preserve existing cache modes and inherited defaults when upgrading or editing unrelated settings; new drives explicitly enable read and write caching.
- Support custom cache values and show the configured performance options before saving.
- Validate cache and performance option values before starting rclone, and support advanced read-ahead, chunk streams, chunk limits, and minimum free cache space.
- Keep deployment cache options in the dedicated controls instead of duplicating them in advanced text.

## [0.3.5] - 2026-08-28

- Use the same settings gear for drives and sync jobs, with clearer tooltips and screen-reader labels.

## [0.3.4] - 2026-08-28

- Allow settings for an unmounted drive to be saved while unrelated drives remain mounted.
- Ask before briefly reconnecting a mounted drive whose connection settings changed.
- Keep unrelated mounts running and never interrupt an active or queued sync to apply settings.
- Preserve the real drive states after a rejected settings change instead of briefly showing every drive as unmounted.
- Remove a race that could prevent a mounted drive from being deleted cleanly.

## [0.3.3] - 2026-08-28

- Do not abort an upgrade when optional graceful-shutdown preparation fails.
- Wait for path-matched installed processes to exit before replacing files.
- Treat an already-stopped application as a successful installer no-op.
- Include the MSI log path in failed application-update diagnostics.
- Keep fixed header and footer actions aligned with scrollable content whenever
  a vertical scrollbar appears across the main pages and editor windows.

## [0.3.2] - 2026-08-28

- Keep the per-user startup task registered when Windows normalizes its saved
  user identity and default privilege fields.
- Avoid visible PowerShell windows while an installer upgrade stops ResoDrive.

## [0.3.1] - 2026-08-28

- Prevent a crash when restoring a maximized window after background startup.
- Contain notification-area callback failures so a single UI action cannot
  terminate the application.
- Log fatal early-startup failures with an error ID and show a useful error
  message instead of exiting silently.

## [0.3.0] - 2026-08-28

First public preview of ResoDrive.

- Mount Nextcloud, WebDAV, and SFTP storage as Windows drives.
- Run copy and mirror jobs independently of mounted drive availability.
- Keep active work in a per-user background host when the window is closed.
- Start promptly at sign-in through Windows Task Scheduler when enabled.
- Retry interrupted mounts with bounded backoff for unreliable links.
- Resume application and rclone downloads after transient connection failures.
- Encrypt managed rclone credentials with Windows CurrentUser DPAPI.
- Install through a small setup bundle that downloads the .NET Desktop Runtime
  only when it is missing.

[0.3.16]: https://github.com/alphasixtyfive/ResoDrive/releases/tag/v0.3.16
[0.3.15]: https://github.com/alphasixtyfive/ResoDrive/releases/tag/v0.3.15
[0.3.14]: https://github.com/alphasixtyfive/ResoDrive/releases/tag/v0.3.14
[0.3.13]: https://github.com/alphasixtyfive/ResoDrive/releases/tag/v0.3.13
[0.3.12]: https://github.com/alphasixtyfive/ResoDrive/releases/tag/v0.3.12
[0.3.11]: https://github.com/alphasixtyfive/ResoDrive/releases/tag/v0.3.11
[0.3.10]: https://github.com/alphasixtyfive/ResoDrive/tree/v0.3.10
[0.3.9]: https://github.com/alphasixtyfive/ResoDrive/releases/tag/v0.3.9
[0.3.8]: https://github.com/alphasixtyfive/ResoDrive/releases/tag/v0.3.8
[0.3.7]: https://github.com/alphasixtyfive/ResoDrive/releases/tag/v0.3.7
[0.3.6]: https://github.com/alphasixtyfive/ResoDrive/releases/tag/v0.3.6
[0.3.5]: https://github.com/alphasixtyfive/ResoDrive/releases/tag/v0.3.5
[0.3.4]: https://github.com/alphasixtyfive/ResoDrive/releases/tag/v0.3.4
[0.3.3]: https://github.com/alphasixtyfive/ResoDrive/releases/tag/v0.3.3
[0.3.2]: https://github.com/alphasixtyfive/ResoDrive/releases/tag/v0.3.2
[0.3.1]: https://github.com/alphasixtyfive/ResoDrive/releases/tag/v0.3.1
[0.3.0]: https://github.com/alphasixtyfive/ResoDrive/releases/tag/v0.3.0
