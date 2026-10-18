# File upload regression checks

Run from the backend directory:

```powershell
dotnet run --project tests/File.UploadChecks/File.UploadChecks.csproj --no-launch-profile
```

Uses the production picture controller and ASP.NET Core multipart model binding
over loopback HTTP. Authentication and picture persistence are test substitutes;
it does not connect to a database or use appsettings from the File project.

On Windows, the test creates a uniquely named temporary directory, denies write
access to its simulated IIS temp folder, then restores its original ACL and
removes the test directory on completion. The old controller returns HTTP 500
for the >64 KiB JPEG fixture in these conditions. The fixed controller returns
200 and writes a decodable WebP and three thumbnails under the test web root.
On other platforms it uses a missing temp folder instead.

Also checks authentication is required, PNG alpha, WebP, file/request size limits,
corrupt content, one-pixel-high images, and a safe error for denied media writes.
These checks do not establish the live host's database or IIS configuration.
