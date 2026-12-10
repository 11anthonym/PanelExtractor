using System.IO.Compression;
using System.Text;

namespace PanelExtractor.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Loopback")]
public class LoopbackTransportIntegrationTests
{
    [TestMethod]
    [DataRow("SFTP", "empty", "")]
    [DataRow("SFTP", "spaces", "   ")]
    [DataRow("SFTP", "padded", " password ")]
    [DataRow("SFTP", "normal", "password")]
    [DataRow("FTP", "empty", "")]
    [DataRow("FTP", "spaces", "   ")]
    [DataRow("FTP", "padded", " password ")]
    [DataRow("FTP", "normal", "password")]
    public async Task NamedAccount_AuthenticatesAndCreatesVtz(string protocol, string username, string password)
    {
        using var directory = new TestDirectory();
        using IReadOnlyPanelFileClient client = CreateClient(protocol, username, password, directory);
        await VerifyDownloadAndArchiveAsync(client, directory);
    }

    [TestMethod]
    public async Task AnonymousFtp_AuthenticatesAndCreatesVtz()
    {
        using var directory = new TestDirectory();
        var log = new List<string>();
        var selector = PanelTransportSelector.CreateAnonymousLegacyFtp(GetHost(), GetPort("FTP"));
        using IReadOnlyPanelFileClient client = await selector.ConnectAsync(
            "/display", allowLegacyFtp: true, log.Add, CancellationToken.None);

        await VerifyDownloadAndArchiveAsync(client, directory, connect: false);
        CollectionAssert.DoesNotContain(log, "Trying SFTP.");
    }

    [TestMethod]
    [DataRow("SFTP")]
    [DataRow("FTP")]
    public async Task RejectedEmptyPassword_StopsAfterAuthenticationFailure(string protocol)
    {
        using var directory = new TestDirectory();
        using IReadOnlyPanelFileClient client = CreateClient(protocol, "normal", "", directory);

        await Assert.ThrowsExactlyAsync<PanelAuthenticationException>(
            () => client.ConnectAsync(CancellationToken.None));
    }

    [TestMethod]
    public async Task RejectedEmptySftpPassword_DoesNotCreateFtpClient()
    {
        using var directory = new TestDirectory();
        bool ftpCreated = false;
        var selector = new PanelTransportSelector(
        [
            new(false, _ => CreateClient("SFTP", "normal", "", directory)),
            new(true, _ =>
            {
                ftpCreated = true;
                return CreateClient("FTP", "normal", "", directory);
            })
        ]);

        await Assert.ThrowsExactlyAsync<PanelAuthenticationException>(
            () => selector.ConnectAsync("/display", true, _ => { }, CancellationToken.None));
        Assert.IsFalse(ftpCreated);
    }

    private static string GetHost()
    {
        string? host = Environment.GetEnvironmentVariable("PANEL_EXTRACTOR_LOOPBACK_TEST_HOST");
        if (host is null)
        {
            Assert.Inconclusive("Run scripts/Test-Loopback.ps1 to start the controlled FTP/SFTP fixtures.");
        }

        return host;
    }

    private static int GetPort(string protocol) =>
        int.Parse(Environment.GetEnvironmentVariable($"PANEL_EXTRACTOR_LOOPBACK_TEST_{protocol}_PORT")!);

    private static IReadOnlyPanelFileClient CreateClient(
        string protocol, string username, string password, TestDirectory directory) =>
        protocol == "SFTP"
            ? new ReadOnlySftpClient(GetHost(), username, password, _ => { },
                new SshHostKeyStore(Path.Combine(directory.RootPath, "host-keys.json")), GetPort("SFTP"))
            : new ReadOnlyFtpClient(GetHost(), username, password, GetPort("FTP"));

    private static async Task VerifyDownloadAndArchiveAsync(
        IReadOnlyPanelFileClient client, TestDirectory directory, bool connect = true)
    {
        if (connect)
        {
            await client.ConnectAsync(CancellationToken.None);
        }

        Assert.AreEqual(PanelDirectoryAccess.Readable,
            await client.CheckDirectoryAccessAsync("/display", CancellationToken.None));
        Assert.AreEqual(PanelDirectoryAccess.NotFound,
            await client.CheckDirectoryAccessAsync("/missing", CancellationToken.None));

        var entries = new List<PanelFileEntry>();
        await foreach (PanelFileEntry entry in client.ListDirectoryAsync("/display", CancellationToken.None))
        {
            entries.Add(entry);
        }

        Assert.IsTrue(entries.Any(entry => entry.Name == "sample.vtx" && entry.Kind == PanelFileKind.File));
        string display = directory.CreateSubdirectory("display");
        await using (FileStream output = File.Create(Path.Combine(display, "sample.vtx")))
        {
            await client.DownloadFileAsync("/display/sample.vtx", output, CancellationToken.None);
        }

        string archivePath = await VtzArchive.CreateAsync(display, directory.CreateSubdirectory("output"));
        using ZipArchive archive = ZipFile.OpenRead(archivePath);
        using var reader = new StreamReader(archive.GetEntry("sample.vtx")!.Open(), Encoding.UTF8);
        Assert.AreEqual("loopback ftp qa\n", await reader.ReadToEndAsync());
    }
}
