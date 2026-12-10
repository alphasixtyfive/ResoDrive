# Releasing ResoDrive

Use increasing release versions and retain published tags. Withdraw known-broken
downloads when necessary, with an explanation in the replacement release notes.
Replacing a version is an exceptional owner-approved recovery operation; an
existing installation of that version cannot discover it as a newer update.
For the owner-requested .19 replacement, the MSI permits equal-version upgrades.
Keep this exception limited to .19 and the historical .7 recovery. Verify both
the earlier .19 MSI and setup bundle can be replaced without duplicate products,
using exact accepted assets and preserved data hashes. Provide the manual Setup
download in the release notes; do not change the application's version comparison.
On the local development drive, keep only the current public build artifacts
rather than archiving local copies.

## Repository visibility

The built-in update checker follows GitHub's public `releases/latest` redirect;
it does not consume the anonymous REST API quota. Therefore the production
repository and its published releases must be public. A private repository returns
`404` to installed clients unless every client is given a GitHub credential, which
ResoDrive intentionally does not request or store.

Private development can still happen in a separate private repository, but the
release source/tag and assets consumed by users must be mirrored to the configured
public repository before publishing.

## Release procedure

1. Set `VersionPrefix` in `Directory.Build.props`.
2. Rewrite `RELEASE_NOTES.md` in short, plain language for the current release and
   update other release-facing documentation as needed. Describe what users will
   notice in natural sentences. Avoid internal class names, test counts and
   implementation jargon; keep those in engineering records. Do not claim fixes
   or signing that have not been verified.
3. Run `./build.ps1` on Windows and smoke-test the setup executable, portable
   package, and MSI. Complete the [Add drive dropdown check](UI-INPUT-VALIDATION.md#required-verification)
   and the UAC upgrade checks below before publishing.
   Verify that Setup leaves one visible, removable MSI entry and no retained
   bundle entry. Cover both a previous direct-MSI installation and an older
   Setup-owned installation: reject the latter's MSI-only upgrade before
   preparation, then migrate it through Setup and verify repair/removal.
   Run `tests/installer-smoke.ps1 -FullSetupUi` on the disposable hosted runner:
   fresh Setup and the older Setup-owned transition must show their own progress
   without a separate Windows Installer window. Preserve the window receipts.
   Also run the current helper's actual passive Setup handoff and the old public
   helper's migration with a startup drive enabled. Verify that the new host
   starts only after the old helper exits and the data move completes. Exercise
   recovery from .35's new program path with its old default data root; an empty
   settings fixture cannot establish this migration behavior. Preserve failure
   receipts as well as successful data hashes.
4. Commit the release and create an annotated tag matching the version exactly,
   for example `git tag -a v0.3.0 -m "ResoDrive 0.3.0"`.
5. Push the commit and tag. The Release workflow rebuilds and tests from the tag,
   then uploads an Actions artifact named `resodrive-<tag>` containing the
   versioned ZIP, MSI, setup executable, SHA-256 files, and stable
   `ResoDrive-Setup.exe` download. It creates no GitHub release or draft.
6. Use the successful tagged run's artifact for an unsigned release or the
   [signed workflow artifact from the same tag](#internal-signing). Verify all eight files and
   their SHA-256 sidecars. Record the run, tag, commit and package hashes. Complete the
   desktop UAC and actual prior-version updater checks using those exact assets.
   Record installer outcome, installed commit and preservation of account data.
   Do not rebuild or replace the accepted assets.
   Use the exact Setup as well when a legacy bundle remains on the test PC.
   Confirm its native migration removes the old bundle without removing the
   current MSI, changing user data, or retaining its own bundle registration.
   The owner performs their production upgrade manually. For the .35 correction,
   confirm their existing data has moved and the app opens correctly before
   publication; isolated fixtures alone do not establish that recovery.
7. Create one final public GitHub release from the accepted eight files, using
   `gh release create <tag> <files> --verify-tag --latest --notes-file RELEASE_NOTES.md`.
   Use the notes from the accepted tag. Do not create intermediate draft releases.
   Verify uploaded asset hashes against the accepted files, then confirm that
   Settings > Components > ResoDrive discovers the published version.

GitHub Actions are pinned to immutable commit hashes. Dependabot proposes action
and NuGet updates for review.

After publishing, reconcile the accepted release branch into `main`, preserving
both histories and any changes already made on `main`. Verify that the release
commit is an ancestor of `main` and that CI passes. Do not leave Dependabot testing
an older application tree, force-push over branch changes, or replace published
tags/assets as part of repository maintenance.

Build-action and test-only dependency changes do not require an application
release. Review dependencies shipped with the application separately; adopting
them requires the normal release acceptance before distributing new packages.
When central package versions change, regenerate the complete solution's lock
files and then verify locked-mode restore. A single project's lock update can
leave referenced projects and test projects inconsistent.

## Installer regression gate

Activation tests must not synchronously block xUnit worker threads while waiting
for pipe callbacks on the same pool. Run their mutex-owning test bodies on dedicated
threads and await completion from xUnit. A September 2026 release run exposed
starvation that was reproduced with `DOTNET_PROCESSOR_COUNT=1`; both workflows now
repeat the application tests under that constraint. Do not mask it with longer
timeouts or repeated release attempts.

Process-ownership fixtures must wait for a child readiness signal before reading
its executable identity. `Process.Start` returning does not guarantee that Windows
has populated `MainModule`; immediate reads caused an intermittent null reference
in the remote-wipe boundary test. Keep the actual ownership checks unchanged.

Read the [September 2026 installer incident](INSTALLER-INCIDENT-2026-09.md)
before changing installer shutdown, IPC security, or updater handoff code.

The .35 recovery check uses its exact withdrawn MSI from a pinned successful
Actions run rather than a draft release. Actions artifacts expire according to
repository retention settings; a pinned run ID does not preserve its files
indefinitely. Retain the baseline MSI and checksum in a trusted archive before
expiry. If the pinned artifact becomes unavailable, fail the check and restore
those exact hash-verified files to a new Actions artifact, updating the pinned
run and expected hashes through review. A rebuild from the immutable .35 tag is
a different test baseline and needs explicit revalidation; do not silently
substitute it for the installer users received.

An elevated CI runner alone cannot prove that a normal user's app can be upgraded.
From an **unelevated** Windows PowerShell session, run the isolated reproduction:

```powershell
./tests/elevation-smoke.ps1 -PreviousAppPath 'C:\Program Files\ResoDrive\resodrive.exe' -NewAppPath '<accepted artifact executable>'
```

The test copies the old single-file app, creates disposable settings and cache,
launches the old host normally, and requests UAC elevation for the new package's
preparation helper. It checks process exit and unchanged settings/cache hashes.
It never uses production accounts. Keep its `result.json` and preparation logs.
Also verify the real in-app update from the prior public version and inspect the
installed ProductVersion/commit. A build, mocked exit code, or XML assertion is
not a substitute for this check. Never skip an upload block to make a test pass.

On changes to installer elevation or the updater handoff, repeat the in-app
upgrade from a disposable standard-user session and approve the prompt with a
separate administrator account. Record the setup and MSI logs, the installed
version, the account that owns the relaunched UI and host, and the before/after
hashes of the standard user's settings and cache fixtures. Cancel a separate
attempt and verify that the previous version reopens as the standard user. A
cross-account preparation test exercises only the installer helper.

For a nondefault data directory, use `ResoDriveDataRoot="D:\path\to\data"` with
the setup executable or `RDRIVE_DATA_ROOT="D:\path\to\data"` with msiexec. A
process-local environment variable alone is not propagated through the Windows
Installer service. The built-in updater passes the active data root explicitly.
For a repair using that root, use `/i package.msi REINSTALL=ALL REINSTALLMODE=amus`
with `RDRIVE_DATA_ROOT`; `/f` ignores property arguments. Inspect the helper's
actual root in the MSI log rather than trusting the shell command.

For CET compatibility, use the standard Setup with `ResoDriveDisableCet=1`.
Omitting it preserves the saved choice. To restore the prior Windows setting,
repair using `/repair /passive /norestart ResoDriveDisableCet=0`. Both CI and release acceptance
verify the native helpers, Windows policy rollback, and a real next-version
in-app update with the flag omitted. Review [the CET compatibility notes](CET-COMPATIBILITY.md)
and test the first transition on an affected Windows machine before publication:
an older cached MSI helper is outside the new wrapper's control.

## Signing

The build adds SHA-256 checksums to all packages. Supplying a signing certificate
also applies timestamped Authenticode signatures to the app and installer.
Keep the private key in the signing account or an approved signing service.

### Signing options

Signed packages can continue to use GitHub Releases and the existing updater.
SHA-256 sidecars must describe the final signed files. Signing identifies the
publisher; it does not change this project's MIT licence or guarantee acceptance
under every organization's application-control policy. SmartScreen reputation is
separate from signature trust. See [Microsoft's signing options](https://learn.microsoft.com/en-us/windows/apps/package-and-deploy/code-signing-options).

[SignPath Foundation](https://signpath.org/) declined the application submitted
on 13 November 2026, citing project reputation and GitHub stars.

Information supplied in the [application](https://signpath.org/apply):

- Project: ResoDrive; maintainer: Alexey Ivanov (`alphasixtyfive`).
- Repository: `https://github.com/alphasixtyfive/ResoDrive`; licence: MIT.
- Downloads: `https://github.com/alphasixtyfive/ResoDrive/releases`.
- Description: Windows tray application that mounts user-configured Nextcloud,
  WebDAV and SFTP storage through rclone, with copy/mirror jobs, upload protection
  and recovery. Nextcloud enrollment supports documented local remote wipe.
  Setup includes an explicit, optional CET compatibility choice; disclose that
  behavior during review rather than omitting installer functionality.
- Build: public GitHub Actions on Windows, pinned .NET SDK and dependencies,
  native installer actions and WiX MSI/Burn packages.
- Requested scope: binaries built from this public repository, including the
  application, native installer actions and release installers. The separate
  private deployment bootstrapper is excluded. Upstream rclone is downloaded
  separately and must not be re-signed as this project's own code.
- Proposed release approver: the repository owner; external contributor changes
  require maintainer review.

### Required packaging order

1. Build and sign the published application before packaging or embedding it in
   the native installer actions. The copied updater helper retains that signature
   because it is the same executable with a different filename.
2. Finalize/sign any owned scripts that are embedded or executed by the installer,
   then build and sign `ResoDrive.InstallerActions.dll` from those final inputs.
   Preserve third-party signatures and review loaded/extracted files separately.
3. Build/sign MSI, then build Setup from the signed MSI.
4. Sign both the extracted Burn engine and the final reassembled Setup, following
   [WiX's signing procedure](https://docs.firegiant.com/wix/tools/signing/).
5. Verify signatures, timestamps, embedded payload identity and final hashes;
   generate portable checksums, ZIP and installer sidecars from those exact files.
   Exercise the existing acceptance gates against the signed artifacts and upload
   them unchanged. A signed-release job must fail if signing or verification fails.

An existing unsigned installation copies its own executable to launch the update
helper. If that helper is what App Control blocks, signing only the new download
cannot repair the first hop. A manual installation of the first approved signed
Setup may be necessary; subsequent helpers inherit the signed installed image.
Test the transition on the affected machine with its existing policy enabled.
Also inspect the separately downloaded rclone executable: signing ResoDrive does
not confer trust on a different executable.

Microsoft signs MSIX packages submitted to the Store at no charge. Store
submissions that use the existing EXE/MSI require a publisher-provided
signature. A Store build would use Store updates and need separate provisioning
for the WinFsp driver. See [Microsoft's MSIX compatibility guidance](https://learn.microsoft.com/en-us/windows/msix/desktop/desktop-to-uwp-prepare).

For managed PCs, IT can distribute trust for a dedicated internal signing
certificate through the organization's existing policy. This trust applies on
the managed devices where IT deploys it. See [Microsoft's signing options](https://learn.microsoft.com/en-us/windows/apps/package-and-deploy/code-signing-options).

### Internal signing

Use a dedicated code signing certificate in the signing account's
`CurrentUser\My` store. IT deploys only the public trust material through managed
Windows policy and verifies its fingerprint through an independent channel.
Use the same signer for successive releases. The signing PC must trust its
certificate chain so the build can verify each timestamped signature.

On a signing PC with the Windows SDK signing tools, build from the release tag:

```powershell
./build.ps1 -SigningCertificateThumbprint '<internal certificate thumbprint>'
```

The build uses an RFC 3161 timestamp server. IT can supply its own endpoint with
`-TimestampServer`.

For hosted release acceptance, configure GitHub's `internal-signing`
environment with restricted release tags and required review. When the owner
approves hosting the signing key there, add the base64-encoded encrypted PFX
as `RESODRIVE_SIGNING_PFX_BASE64`, its password as
`RESODRIVE_SIGNING_PFX_PASSWORD`, and the expected certificate thumbprint
as the environment variable `RESODRIVE_SIGNING_THUMBPRINT`. The PFX contains
one dedicated self-signed code signing certificate with CA usage disabled.
Manually run the Release workflow from the matching tag. It signs and exercises
the exact packages on the disposable runner, then produces the
`resodrive-<tag>-internal-signed` artifact. The signing key is removed before
the installer acceptance steps. Complete the desktop checks on those same eight
files and publish them at the usual GitHub release location.

For the first transition, test a manual signed Setup on one managed PC after
IT deploys trust, then verify a signed to signed in-app update. Windows may
still require administrator consent. Signatures from this internal certificate
are trusted only on computers configured to trust it.
