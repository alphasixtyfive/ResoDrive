Healthy drives stay available when another drive has cache trouble. ResoDrive checks large caches for pending uploads and warns when a cached file is missing the information needed to confirm its upload.

ResoDrive detects overlapping folders on the same supported server account, even when the drives use different connection names. Drives that point to separate folders can still mount.

ResoDrive retries temporary background service failures and rechecks cache metadata while rclone is rewriting it. If a drive stops responding, ResoDrive can offer recovery after checking for pending uploads.

Cache recovery can inspect a large archive while other drives keep working. The app keeps the latest recovery result for each drive after a restart. Nextcloud remote wipe now includes new recovery backups.

This release is signed with the ResoDrive internal certificate. On managed PCs, have your administrator deploy trust for that certificate first, then run the **Setup installer** below for the first signed installation. Later updates are available from Settings. A portable ZIP is also available.
