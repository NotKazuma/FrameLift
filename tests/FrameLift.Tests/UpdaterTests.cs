using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Xml.Linq;
using FrameLift.Core;

namespace FrameLift.Tests;

public sealed class UpdaterTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "fl-upd-" + Guid.NewGuid().ToString("N"));
    private static readonly Version V030 = new(0, 3, 0, 0);
    private static readonly byte[] File1 = Enumerable.Range(0, 300_000).Select(i => (byte)(i * 7)).ToArray();
    private const string GoodUrl = "https://github.com/NotKazuma/FrameLift/releases/download/v0.4.0/FrameLift-Setup-0.4.0.exe";

    public void Dispose() { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); }

    private static string Sha(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();

    private static string Release(string tag = "v0.4.0", string name = "FrameLift-Setup-0.4.0.exe", string? digest = null, string url = GoodUrl, long? size = null) =>
        System.Text.Json.JsonSerializer.Serialize(new
        {
            tag_name = tag, body = "Notes\n",
            assets = new object[]
            {
                new { name = "FrameLift-0.4.0-portable.zip", digest = "sha256:" + new string('0', 64), size = 5, browser_download_url = "https://github.com/x" },
                new { name, digest = digest ?? "sha256:" + Sha(File1), size = size ?? File1.Length, browser_download_url = url },
            },
        });

    private sealed class Stub(Func<HttpRequestMessage, HttpResponseMessage> f) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct) => Task.FromResult(f(r));
    }

    private Updater Make(byte[] file, HttpStatusCode code = HttpStatusCode.OK) =>
        new(new HttpClient(new Stub(r => new HttpResponseMessage(code)
        {
            Content = r.RequestUri!.Host == "api.github.com" ? new StringContent(Release()) : new ByteArrayContent(file),
        })), V030, _dir);

    [Fact]
    public void Newer_release_with_an_installer_is_offered()
    {
        var u = Updater.Parse(Release(), V030);
        Assert.NotNull(u);
        Assert.Equal(new Version(0, 4, 0), u.Version);
        Assert.Equal("Notes", u.Notes);
        Assert.Equal(Sha(File1), u.Sha256);
    }

    [Theory]
    [InlineData("v0.3.0")]
    [InlineData("v0.2.9")]
    [InlineData("nightly")]
    [InlineData("")]
    public void Same_older_or_unreadable_versions_are_not_offered(string tag) => Assert.Null(Updater.Parse(Release(tag), V030));

    [Fact]
    public void Ten_is_newer_than_nine() =>
        Assert.NotNull(Updater.Parse(Release("v0.10.0", "FrameLift-Setup-0.10.0.exe"), new Version(0, 9, 0)));

    [Fact]
    public void Release_without_the_installer_is_not_offered() => Assert.Null(Updater.Parse(Release(name: "Other.exe"), V030));

    [Theory]
    [InlineData("")]
    [InlineData("md5:abc")]
    [InlineData("sha256:abc")]
    public void Installer_without_a_usable_checksum_is_refused(string digest) => Assert.Null(Updater.Parse(Release(digest: digest), V030));

    [Theory]
    [InlineData("http://github.com/NotKazuma/FrameLift/releases/download/v0.4.0/FrameLift-Setup-0.4.0.exe")]
    [InlineData("https://github.com.evil.test/NotKazuma/FrameLift/releases/download/v0.4.0/FrameLift-Setup-0.4.0.exe")]
    [InlineData("https://github.com/Someone/FrameLift/releases/download/v0.4.0/FrameLift-Setup-0.4.0.exe")]
    [InlineData("https://github.com/NotKazuma/FrameLift/releases/download/../../../../Someone/x.exe")]
    public void Installer_from_anywhere_else_is_refused(string url) => Assert.Null(Updater.Parse(Release(url: url), V030));

    [Fact]
    public async Task Good_download_is_kept_and_reports_progress()
    {
        var u = Make(File1);
        double last = 0;
        var path = await u.DownloadAsync((await u.CheckAsync())!, new Direct(p => last = p));
        Assert.Equal(File1, File.ReadAllBytes(path));
        Assert.Equal(1.0, last);
        u.DeleteOldDownloads();
        Assert.False(Directory.Exists(_dir));
    }

    private sealed class Direct(Action<double> f) : IProgress<double> { public void Report(double v) => f(v); }

    [Fact]
    public async Task Tampered_short_and_long_downloads_are_deleted()
    {
        var tampered = (byte[])File1.Clone(); tampered[1000] ^= 1;
        foreach (var bad in new[] { tampered, File1[..1000], File1.Concat(new byte[10]).ToArray() })
        {
            var u = Make(bad);
            var info = (await u.CheckAsync())!;
            await Assert.ThrowsAsync<InvalidDataException>(() => u.DownloadAsync(info));
            Assert.Empty(Directory.GetFiles(_dir));
        }
    }

    [Fact]
    public async Task Failed_check_throws_instead_of_claiming_up_to_date() =>
        await Assert.ThrowsAsync<HttpRequestException>(() => Make(File1, HttpStatusCode.Forbidden).CheckAsync());

    [Fact]
    public void Autostart_task_is_valid_and_fit_for_a_laptop()
    {
        var x = XDocument.Parse(Autostart.TaskXml(@"C:\A & B\FrameLift.exe", "S-1-5-21-1"));
        XNamespace n = "http://schemas.microsoft.com/windows/2004/02/mit/task";
        Assert.Equal(@"C:\A & B\FrameLift.exe", x.Descendants(n + "Command").Single().Value);
        Assert.Equal("false", x.Descendants(n + "DisallowStartIfOnBatteries").Single().Value);
        Assert.Equal("PT0S", x.Descendants(n + "ExecutionTimeLimit").Single().Value);
        Assert.Equal("HighestAvailable", x.Descendants(n + "RunLevel").Single().Value);
    }
}
