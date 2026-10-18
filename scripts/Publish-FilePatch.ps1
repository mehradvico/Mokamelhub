$ErrorActionPreference = 'Stop'
$backendRoot = Split-Path $PSScriptRoot -Parent
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$artifactRoot = Join-Path $backendRoot "artifacts\file-upload-fix-$stamp"
$publishRoot = Join-Path $artifactRoot 'publish'
$patchRoot = Join-Path $artifactRoot 'patch'
New-Item -ItemType Directory -Path $patchRoot -Force | Out-Null

& dotnet publish (Join-Path $backendRoot 'File\File.csproj') -c Release --no-restore --self-contained false -o $publishRoot
if ($LASTEXITCODE -ne 0) { throw 'File publish failed.' }

# Preserve the host's secrets, IIS configuration, and existing uploaded media.
foreach ($item in Get-ChildItem -LiteralPath $publishRoot -Recurse -File) {
    $relative = [IO.Path]::GetRelativePath($publishRoot, $item.FullName)
    if ($relative -match '^(wwwroot[\\/]|appsettings[^\\/]*\.json$|web\.config$)') { continue }
    $destination = Join-Path $patchRoot $relative
    New-Item -ItemType Directory -Path (Split-Path $destination -Parent) -Force | Out-Null
    Copy-Item -LiteralPath $item.FullName -Destination $destination
}

$zipPath = Join-Path $artifactRoot 'File-upload-fix.zip'
Compress-Archive -Path (Join-Path $patchRoot '*') -DestinationPath $zipPath
@'
File upload fix - deployment to the EXISTING file.mokamelhub.com application

1. Back up the existing application files.
2. Temporarily place app_offline.htm next to File.dll to release IIS file locks.
3. Extract File-upload-fix.zip directly beside File.dll, overwriting matching
   application binaries and dependency folders. Upload the complete ZIP contents,
   not just File.dll. Do not delete the application directory.
4. Keep the host's appsettings*.json, web.config and wwwroot. These are deliberately
   excluded from the ZIP. Remove app_offline.htm to restart the application.
5. Retry the product-gallery upload. After verification, set stdoutLogEnabled
   back to false if it was enabled temporarily for diagnosis.

Target: framework-dependent .NET 9 (same target as File.csproj).
The patch removes the picture endpoint's dependency on the IIS user temp folder
for bounded uploads, anchors storage to the web root, handles malformed image
content, and prevents zero-height thumbnails.

Local HTTP regression checks passed with an intentionally unwritable temp folder.
Database persistence and the production host were not exercised by these tests.
The application identity still needs write access to wwwroot/Media.
'@ | Set-Content -LiteralPath (Join-Path $artifactRoot 'DEPLOY.txt') -Encoding utf8
Write-Output "Upload package: $zipPath"
Write-Output "Deployment notes: $(Join-Path $artifactRoot 'DEPLOY.txt')"
