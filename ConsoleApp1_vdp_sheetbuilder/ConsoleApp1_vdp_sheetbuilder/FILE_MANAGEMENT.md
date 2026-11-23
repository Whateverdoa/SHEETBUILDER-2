# File Management Guide

This document explains how processed PDF files are handled and the available options for managing file storage and cleanup.

## Current Behavior

### Default File Storage
- **Location**: `<ContentRoot>/Data/files/` (not under `wwwroot`, so never served as static files)
- **Naming**: Files get a GUID prefix to avoid conflicts: `{GUID}_{originalname}_A90_REV.pdf`
- **Access**: Only through the download API, which enforces the CSV verification lock
  (`/uploads/...` always answers 404, also for leftovers from the old `wwwroot/uploads` folder)

### File Lifecycle
1. **Input files**: Uploaded temporarily, then **deleted** after processing
2. **Output files**: Remain in storage for download
3. **Intermediate files**: Cleaned up automatically (reversed files, temp files)

## Configuration Options

### Via appsettings.json
```json
{
  "FileStorage": {
    "Directory": "Data/files",
    "AutoDeleteAfterDownload": false,
    "MaxStorageAgeDays": 7
  }
}
```

### Via Environment Variables
```bash
FileStorage__Directory=processed-pdfs
FileStorage__AutoDeleteAfterDownload=true
FileStorage__MaxStorageAgeDays=3
```

## Download Options

### Option 1: Per-job download (the `downloadUrl` in every result)
- **URL**: `/api/pdf/jobs/{jobId}/download`
- **Behavior**: Serves exactly that job's output. `423 Locked` while CSV verification blocks the job
  (until an operator override), `503` when the verification records cannot be read.

### Option 2: Legacy download by file name, with optional auto-delete
- **URL**: `/api/pdf/download/{filename}?deleteAfterDownload=true`
- **Behavior**: Resolves the stored file (newest match for a clean name) and applies that file's lock.

## Storage Directory Options

### Change Storage Location
You can change where files are stored by modifying the configuration:

**Example 1: Different subdirectory**
```json
{
  "FileStorage": {
    "Directory": "processed-files"
  }
}
```
Files will be stored in `<ContentRoot>/processed-files/`. An absolute path is used as is.
A directory inside `wwwroot` is refused at startup (files there would bypass the download lock).

## Automatic Cleanup

The system includes a background service that automatically cleans up old files:

- **Frequency**: Runs every 6 hours (also ages out leftovers in the old `wwwroot/uploads` folder)
- **Criteria**: Files older than `MaxStorageAgeDays` (default: 7 days)
- **Logging**: Reports cleanup activity with file counts and freed space

## API Endpoints

### Process PDF (keeps files)
```http
POST /api/pdf/process
POST /api/pdf/process-with-progress
```

### Download with auto-delete option
```http
GET /api/pdf/download/{filename}?deleteAfterDownload=true
```

### Check file status
Files are accessible until:
- Manually deleted via the download endpoint
- Automatically cleaned up by the background service
- Manually removed from the file system

## Best Practices

### For Development
- Keep `AutoDeleteAfterDownload=false` for debugging
- Set `MaxStorageAgeDays=1` for quick cleanup

### For Production
- Set `AutoDeleteAfterDownload=true` if downloads are one-time only
- Configure appropriate `MaxStorageAgeDays` based on your use case
- Monitor disk space usage
- Consider implementing additional security measures for file access

### For High-Volume Environments
- Use the auto-delete download endpoint
- Set shorter `MaxStorageAgeDays`
- Consider implementing file compression
- Monitor the cleanup service logs for performance

## Security Considerations

- Files are stored with GUID prefixes making them hard to guess
- Consider implementing authentication for sensitive files
- The download endpoint provides more control over file access

## Troubleshooting

### Files Not Being Cleaned Up
- Check the background service logs
- Verify `MaxStorageAgeDays` configuration
- Ensure the application has write permissions to the storage directory

### Download Endpoint Returns 404
- Verify the filename includes the GUID prefix
- Check if the file was already deleted by auto-cleanup
- Ensure the file exists in the configured storage directory

### Storage Directory Issues
- Ensure the directory exists and is writable
- Check that the path is correctly configured
- Verify permissions for both read and write access
