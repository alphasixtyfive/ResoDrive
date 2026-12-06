ResoDrive uses software rendering for its window to reduce crashes when Windows resets the graphics system.

When ResoDrive has trouble verifying a previous drive session, open **Log** or the drive details to see which check failed. The messages distinguish Windows access errors, a changed process identity, and problems connecting to rclone.

Recovery retries a temporary process check. If the previous session closes before acknowledging the shutdown request, ResoDrive checks that it has exited and rechecks the cache before mounting the drive.

When prompted, choose **Recover and mount**. Other drives can stay connected while recovery checks the affected drive. Any cached files it sets aside stay on this PC.

Update from Settings or download the **Setup installer** below. A portable ZIP is also available.

If Setup is waiting for a previous drive session to close, exit ResoDrive from the tray and open the portable build to recover the drive using the existing settings. Then exit the portable app and run Setup again.

This release is unsigned. Windows App Control may still require your organization’s approval.
