using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Encodings.Web;
using Application.Common.Dto.Input;
using Application.Common.Dto.Result;
using Application.Services.Filing.PictureSrv.Dto;
using Application.Services.Filing.PictureSrv.Iface;
using Entities.Entities;
using File.Controllers;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Options;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

// Run against the real MVC action/model binder and filesystem, with only auth and
// database persistence substituted. Never contacts the production database.
var root = Path.Combine(Path.GetTempPath(), "file-upload-checks-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(Path.Combine(root, "wwwroot"));
var oldTemp = Environment.GetEnvironmentVariable("ASPNETCORE_TEMP");
var tempDirectory = new DirectoryInfo(Path.Combine(root, "unavailable-iis-temp"));
DirectorySecurity? originalAcl = null;
if (OperatingSystem.IsWindows())
{
    tempDirectory.Create();
    originalAcl = tempDirectory.GetAccessControl();
    var restrictedAcl = tempDirectory.GetAccessControl();
    using var identity = WindowsIdentity.GetCurrent();
    restrictedAcl.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.Write,
        InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Deny));
    tempDirectory.SetAccessControl(restrictedAcl);
}
Environment.SetEnvironmentVariable("ASPNETCORE_TEMP", tempDirectory.FullName);
try
{
    var builder = WebApplication.CreateBuilder(new WebApplicationOptions
    {
        ContentRootPath = root, WebRootPath = "wwwroot", EnvironmentName = "Production"
    });
    builder.Logging.ClearProviders();
    builder.WebHost.UseUrls("http://127.0.0.1:0");
    builder.Services.AddControllers().AddApplicationPart(typeof(PictureUploadController).Assembly);
    builder.Services.AddAuthentication("Test").AddScheme<AuthenticationSchemeOptions, TestAuth>("Test", _ => { });
    builder.Services.AddAuthorization();
    var pictures = new TestPictures();
    builder.Services.AddSingleton<IPictureService>(pictures);
    await using var app = builder.Build();
    app.Use(async (context, next) =>
    {
        try { await next(); }
        catch (Exception ex)
        {
            Console.WriteLine("Unhandled: " + ex.GetType().Name + ": " + ex.Message);
            context.Response.StatusCode = 500;
        }
    });
    app.UseAuthentication();
    app.UseAuthorization();
    app.MapControllers();
    await app.StartAsync();
    var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
    using var client = new HttpClient { BaseAddress = new Uri(address) };
    client.DefaultRequestHeaders.ExpectContinue = true;
    using var image = new Image<Rgb24>(600, 400);
    var random = new Random(42);
    image.ProcessPixelRows(rows =>
    {
        for (int y = 0; y < rows.Height; y++)
            for (int x = 0; x < rows.Width; x++)
                rows.GetRowSpan(y)[x] = new Rgb24((byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(256));
    });
    using var buffer = new MemoryStream();
    await image.SaveAsJpegAsync(buffer);
    var jpeg = buffer.ToArray();
    Check(jpeg.Length > 65536, "fixture exceeds the default temp-file threshold");
    using (var response = await Upload(jpeg, "product.jpg"))
        Check(response.StatusCode == HttpStatusCode.Unauthorized, "anonymous upload remains denied");
    client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Test", "upload-check");
    using (var response = await Upload(jpeg, "product.jpg"))
    {
        var body = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode) Console.WriteLine(body);
        Check(response.IsSuccessStatusCode && body.Contains("\"isSuccess\":true"),
            $"JPEG upload without a writable IIS temp directory (HTTP {(int)response.StatusCode})");
    }
    var dto = pictures.Last!;
    var mainPath = Path.Combine(root, "wwwroot", dto.Url.TrimStart('/').Replace('/', Path.DirectorySeparatorChar), dto.Name);
    Check(System.IO.File.Exists(mainPath), "saved under web root independent of process working directory");
    using (var saved = await Image.LoadAsync(mainPath))
        Check(saved.Width == 600 && saved.Height == 400, "main WebP decodes with original dimensions");
    foreach (var size in new[] { ("lg", 600), ("md", 500), ("sm", 300) })
    {
        using var thumb = await Image.LoadAsync(Path.Combine(Path.GetDirectoryName(mainPath)!, dto.GuidName + "-" + size.Item1 + ".webp"));
        Check(thumb.Width == size.Item2, "thumbnail " + size.Item1);
    }

    using (var transparent = new Image<Rgba32>(120, 80, new Rgba32(255, 100, 0, 80)))
    {
        using var png = new MemoryStream();
        await transparent.SaveAsPngAsync(png);
        using var response = await Upload(png.ToArray(), "transparent.PNG", "image/png");
        Check(response.IsSuccessStatusCode, "PNG upload");
        using var saved = await Image.LoadAsync<Rgba32>(SavedPath());
        Check(saved[0, 0].A == 80, "transparent pixels survive WebP conversion");
        using var webp = new MemoryStream();
        await transparent.SaveAsWebpAsync(webp);
        using var webpResponse = await Upload(webp.ToArray(), "product.webp", "image/webp");
        Check(webpResponse.IsSuccessStatusCode, "WebP upload");
    }

    var paddedJpeg = new byte[5 * 1024 * 1024];
    jpeg.CopyTo(paddedJpeg, 0);
    using (var response = await Upload(paddedJpeg, "limit.jpg"))
        Check(response.IsSuccessStatusCode, "5 MiB image plus multipart headers is accepted");
    using (var response = await Upload(new byte[paddedJpeg.Length + 1], "too-large.jpg"))
        Check(response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.RequestEntityTooLarge,
            "file above 5 MiB is rejected without using temp storage");
    using (var response = await Upload(new byte[paddedJpeg.Length + 128 * 1024], "too-large-request.jpg"))
        Check(response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.RequestEntityTooLarge,
            $"total request limit remains enforced (HTTP {(int)response.StatusCode})");
    using (var response = await Upload(new byte[] { 1, 2, 3, 4 }, "broken.jpg"))
        Check(response.StatusCode == HttpStatusCode.BadRequest, "invalid image produces 400 instead of 500");
    using (var wide = new Image<Rgb24>(2000, 1))
    {
        using var png = new MemoryStream();
        await wide.SaveAsPngAsync(png);
        using var response = await Upload(png.ToArray(), "wide.png", "image/png");
        Check(response.IsSuccessStatusCode, "very wide image does not generate zero-height thumbnails");
        using var small = await Image.LoadAsync(Path.Combine(Path.GetDirectoryName(SavedPath())!, pictures.Last!.GuidName + "-sm.webp"));
        Check(small.Width == 300 && small.Height == 1, "wide-image thumbnail dimensions");
    }
    if (OperatingSystem.IsWindows())
    {
        var media = new DirectoryInfo(Path.Combine(root, "wwwroot", "Media"));
        var originalMediaAcl = media.GetAccessControl();
        try
        {
            var denied = media.GetAccessControl();
            using var identity = WindowsIdentity.GetCurrent();
            denied.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.Write,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Deny));
            media.SetAccessControl(denied);
            using var response = await Upload(jpeg, "storage-denied.jpg");
            var body = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Check(response.StatusCode == HttpStatusCode.InternalServerError &&
                body.RootElement.GetProperty("messages")[0].GetProperty("item1").GetString()!.Contains("اجازه"),
                "media permission failure returns a specific safe error");
        }
        finally { media.SetAccessControl(originalMediaAcl); }
    }
    Console.WriteLine("All upload checks passed.");
    await app.StopAsync();

    string SavedPath() => Path.Combine(root, "wwwroot", pictures.Last!.Url.TrimStart('/').Replace('/', Path.DirectorySeparatorChar), pictures.Last.Name);

    async Task<HttpResponseMessage> Upload(byte[] bytes, string name, string contentType = "image/jpeg")
    {
        using var form = new MultipartFormDataContent();
        var part = new ByteArrayContent(bytes);
        part.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        form.Add(part, "PictureFile", name);
        return await client.PostAsync("/api/PictureUpload", form);
    }
}
finally
{
    Environment.SetEnvironmentVariable("ASPNETCORE_TEMP", oldTemp);
    if (OperatingSystem.IsWindows() && originalAcl != null) tempDirectory.SetAccessControl(originalAcl);
    Directory.Delete(root, recursive: true);
}

static void Check(bool condition, string name)
{
    if (!condition) throw new InvalidOperationException("FAIL: " + name);
    Console.WriteLine("PASS: " + name);
}

sealed class TestAuth(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync() => Task.FromResult(
        Request.Headers.Authorization == "Test upload-check"
            ? AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(
                new[] { new Claim(ClaimTypes.NameIdentifier, "test-user") }, Scheme.Name)), Scheme.Name))
            : AuthenticateResult.NoResult());
}

sealed class TestPictures : IPictureService
{
    public PictureDto? Last { get; private set; }
    public Task<BaseResultDto> InsertAsyncDto(PictureDto dto)
    {
        Last = dto;
        return Task.FromResult<BaseResultDto>(new BaseResultDto<PictureVDto>(true,
            new PictureVDto { Id = 1, Url = dto.Url + "/" + dto.Name, BaseUrl = dto.Url, Extension = dto.Extension, GuidName = dto.GuidName, OrginalName = dto.OrginalName }));
    }
    public Task<BaseResultDto> FindVDtoAsync(long id) => throw new NotSupportedException();
    public BaseSearchDto<PictureVDto> Search(BaseInputDto input) => throw new NotSupportedException();
    public List<Picture> GetAll() => throw new NotSupportedException();
}
