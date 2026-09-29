using System.IO.Compression;

namespace PanelExtractor.Tests;

[TestClass]
public class LegacyPanelExtractionIntegrationTests
{
    [TestMethod]
    [TestCategory("Integration")]
    public async Task AnonymousLegacyFtp_CreatesVtzWithoutTryingSftp()
    {
        string? host = Environment.GetEnvironmentVariable("PANEL_EXTRACTOR_LEGACY_TEST_HOST");
        if (host is null)
        {
            Assert.Inconclusive(
                "Set PANEL_EXTRACTOR_LEGACY_TEST_HOST to run the legacy panel extraction test.");
        }

        string? requestedOutput = Environment.GetEnvironmentVariable(
            "PANEL_EXTRACTOR_LEGACY_TEST_OUTPUT");

        using var testDirectory = new TestDirectory();
        string downloadFolder = testDirectory.CreateSubdirectory("display");
        string outputFolder = requestedOutput ?? testDirectory.CreateSubdirectory("output");
        Directory.CreateDirectory(outputFolder);

        var log = new List<string>();
        var selector = PanelTransportSelector.CreateAnonymousLegacyFtp(host);

        using (IReadOnlyPanelFileClient client = await selector.ConnectAsync(
            "/display",
            allowLegacyFtp: true,
            log.Add,
            CancellationToken.None))
        {
            Assert.AreEqual("FTP (unencrypted)", client.ProtocolName);
            await DownloadDirectoryAsync(client, "/display", downloadFolder);
        }

        string archivePath = await VtzArchive.CreateAsync(downloadFolder, outputFolder);
        using ZipArchive archive = ZipFile.OpenRead(archivePath);

        Assert.IsTrue(archive.Entries.Count > 0);
        Assert.AreEqual(
            1,
            archive.Entries.Count(entry =>
                Path.GetExtension(entry.FullName).Equals(".vtx", StringComparison.OrdinalIgnoreCase)));
        CollectionAssert.Contains(
            log,
            "Selected FTP (unencrypted); read access to /display was verified.");
        CollectionAssert.DoesNotContain(log, "Trying SFTP.");

        Console.WriteLine($"Created live-panel archive: {archivePath}");
        foreach (string message in log)
        {
            Console.WriteLine(message);
        }
    }

    private static async Task DownloadDirectoryAsync(
        IReadOnlyPanelFileClient client,
        string remoteDirectory,
        string localDirectory)
    {
        Directory.CreateDirectory(localDirectory);

        await foreach (PanelFileEntry item in client.ListDirectoryAsync(
            remoteDirectory,
            CancellationToken.None))
        {
            if (item.Name is "." or "..")
            {
                continue;
            }

            string localPath = ExtractionPath.Combine(localDirectory, item.Name);
            string remotePath = $"{remoteDirectory.TrimEnd('/')}/{item.Name}";

            if (item.Kind == PanelFileKind.Directory)
            {
                await DownloadDirectoryAsync(client, remotePath, localPath);
            }
            else if (item.Kind == PanelFileKind.File)
            {
                await using FileStream output = File.Create(localPath);
                await client.DownloadFileAsync(remotePath, output, CancellationToken.None);
            }
        }
    }
}
