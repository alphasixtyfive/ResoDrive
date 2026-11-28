ResoDrive now explains when damaged cache metadata prevents it from checking uploads, and offers a way to back up and recheck the affected file.

- Open the drive’s error details and choose **Back up and recheck**. ResoDrive saves the cached file and metadata, then compares the file with a separate server copy before asking rclone to refresh the entry.
- If the copies differ, the file is still in use, or the check is interrupted, recovery keeps the available copies for review. It does not delete cached files or upload a local copy over the server version.
- Diagnostic reports now distinguish damaged cache metadata from an unavailable upload-status connection.

Update from Settings, or download **ResoDrive-Setup.exe** below. A portable ZIP is also available.

This release is unsigned. Windows App Control may still require your organization’s approval.
