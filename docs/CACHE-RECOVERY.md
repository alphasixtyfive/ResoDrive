# Cache metadata recovery

“Cache metadata needs attention” means rclone's local status API responded, but
ResoDrive could not parse one of its cache metadata files. This differs from an
unavailable status API. The drive stays protected: uncertain metadata cannot
authorize unmounting, installation preparation or a clean-cache verdict. Earlier
pending-upload counts remain visible until a complete fresh observation succeeds.

Open the drive's error-details button, then choose **Back up and recheck**. Close
applications using the drive first. Recovery requires the original, verified
rclone process and its protected loopback credentials. It does not remount the
drive, stop a process, run an upload or edit metadata itself.

For the first damaged entry, recovery:

1. Rejects linked/escaped cache paths and backup/cache overlap.
2. Takes stable copies of the metadata and cached file while denying writes and
   deletion, flushes them to disk, and verifies their SHA-256 hashes.
3. Writes a manifest with the relative filename and original hashes in
   `recovery-backups\entry-<date>-<unique-id>` under the active ResoDrive data directory.
4. Downloads a separate server copy directly through rclone's authenticated
   `operations/copyfile` endpoint, with the recovery folder as its only destination.
5. Compares the complete file hashes and rechecks the active cache and process.
   Different server bytes, concurrent changes, cancellation, locks or account
   cleanup stop recovery and retain any backup files already created.
6. Only for matching bytes, reads the mounted file without write access so rclone
   can refresh its own metadata. The read must match the verified copy; metadata
   must become valid, clean, and have the matching size before reporting success.

Rclone can defer its cache close/write for its write-back interval. Recovery waits
briefly for valid metadata; a timeout never authorizes a clean verdict. Normal
host polling independently checks the entire drive afterward. Other damaged
entries or pending uploads can therefore keep the drive's warning active.

Nextcloud wipe includes these managed backup files. Copies from older builds in
`%USERPROFILE%\ResoDrive-Recovery` were stored outside the data directory and need
separate handling. Keep backups until recovery has been reviewed. Do not delete
a mismatching cached copy, trim malformed JSON to make it appear clean, or
restore a backup over a live cache. If automatic
rechecking cannot finish, preserve both copies for manual comparison/recovery.

## Recovery before mounting

ResoDrive retires stale recovery records after checking both the affected cache's
files and metadata. A cached file with no matching metadata still needs recovery.

Older records can lack a physical cache location. ResoDrive can retire one of
these records when it verifies that the new drive's scope is empty and all other
cached files are still tracked by verified sessions with their own recovery
records. The old record is retained locally for troubleshooting. This check
keeps the other drives connected and leaves their caches in place.

Before mounting, ResoDrive can set aside damaged cache files or a cache belonging
to an earlier drive configuration when it can verify the cache's location and
exclusive use. It keeps the affected data and metadata in the local cache archive
and continues mounting. Open the drive's details to see the archive. A file in the
archive won't upload automatically. Managed archives remain within Nextcloud
wipe coverage.

You can cancel during a large cache inspection while other drives remain
available. After an archive is saved, the drive details continue to show it
across app restarts. Review the files for edits that still need to be copied
back to the intended drive.

When valid metadata shows files waiting to upload to an earlier configuration,
ResoDrive offers **Recover and mount** from the drive screen or the tray. Confirm
to set the affected files aside and retry the mount as one operation. Restoring
the original drive configuration remains an option for resuming those uploads.

When an earlier rclone session still owns the affected drive, the same prompt
lets ResoDrive check the original process and its authenticated local control
channel. It requests a graceful exit only after verifying the original cache
location and finding no pending uploads. It waits for the process to exit and
checks the cache again before retrying the mount.

If checking the previous process fails, the drive details and **Log** show
the failed check. Windows error numbers, changed process identities, saved
control record problems, and rejected rclone requests have distinct messages.
Repeated status refreshes show each reason once. ResoDrive retries a temporary
process ID request once. It sends one shutdown request and verifies exit before
retrying the mount, even if the response to the shutdown request is lost.

If a process may still use the cache, or the cache overlaps another drive's files,
recovery keeps the files in place. Drives that use independent cache folders and
targets can still mount.

## Verification on 28 November 2026

A live malformed entry was backed up together with its cached file. A separate
read from the actual server matched the cached file's SHA-256. A read-only mount
read let rclone regenerate valid metadata. The installed host then reported
`Mounted`, `No queued uploads`, fresh upload status and no recovery requirement.
No server write, cache deletion, forced stop or manual metadata edit was used.
The private backup manifest and server-verification receipt are retained locally;
private filenames and account details are not part of this repository.

Regression tests use disposable files. They cover exact backups, different server
content, concurrent edits, cancellation, locked data, changed account/process
checks, unsafe backup locations, malformed/dirty/wrong-size post-read metadata,
preserved pending counts, and the new protocol/UI/diagnostic distinction. A real
rclone VFS/WebDAV test reproduces trailing metadata corruption and verifies
read-driven repair against a disposable local backend. It uses no production
account or wipe token. Compiled UI checks cover progress, cancellation, backup
access and layout at 100%, 150% and 200% display scale.

The complete local build passed 1,481 tests (Core 206, Windows 825, App 450),
with two optional/elevation-dependent cases skipped. All 450 App tests also passed
with one available CPU. MSI and Setup compiled with zero warnings and errors.
This verifies local tests and packaging; it is not an installed-app upgrade or
publication of a new release.
