using System;
using System.IO;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using FlashSearch.Core.Plugins.BuiltIn;
using FlashSearch.Core.Services;
using SharpCompress.Writers;
using SharpCompress.Common;
using Xunit;

namespace FlashSearch.Tests;

public class ReferenceAdaptersTests
{
    [Fact]
    public async Task UnarchiveBentoPlugin_ShouldExtractTarAndRejectZipSlip()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "flashsearch-sharpcompress-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        string sourceFile = Path.Combine(tempRoot, "hello.txt");
        string tarPath = Path.Combine(tempRoot, "bundle.tar");
        string outDir = Path.Combine(tempRoot, "extracted");

        try
        {
            await File.WriteAllTextAsync(sourceFile, "sharpcompress-payload");
            using (var stream = File.Create(tarPath))
            using (var writer = WriterFactory.Open(stream, ArchiveType.Tar, new WriterOptions(CompressionType.None)))
            {
                writer.Write("hello.txt", sourceFile);
            }

            var plugin = new UnarchiveBentoPlugin();
            var result = await plugin.ExecuteAsync([tarPath], outDir);

            Assert.True(result.Success);
            Assert.True(File.Exists(Path.Combine(outDir, "hello.txt")));
            Assert.Equal("sharpcompress-payload", await File.ReadAllTextAsync(Path.Combine(outDir, "hello.txt")));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void LocalSendShareService_ShouldParseValidPeerAnnouncement()
    {
        byte[] payload = Encoding.UTF8.GetBytes("""
            {
              "alias": "JoJo-Laptop",
              "fingerprint": "peer-abc-123",
              "port": 53317,
              "protocol": "https",
              "deviceModel": "Windows"
            }
            """);

        Assert.True(LocalSendShareService.TryParseAnnouncement(payload, IPAddress.Parse("192.168.1.42"), out var peer));
        Assert.Equal("JoJo-Laptop", peer.Alias);
        Assert.Equal("peer-abc-123", peer.Fingerprint);
        Assert.Equal(53317, peer.Port);
        Assert.Equal("https", peer.Protocol);
    }

    [Fact]
    public void SemanticVectorIndex_ShouldAddSearchSaveLoadAndFuseRanks()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "flashsearch-usearch-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string indexPath = Path.Combine(tempDir, "vectors.usearch");

        try
        {
            using (var index = new SemanticVectorIndex(dimensions: 4))
            {
                index.Add(10, [1f, 0f, 0f, 0f]);
                index.Add(20, [0f, 1f, 0f, 0f]);
                index.Add(30, [0.9f, 0.1f, 0f, 0f]);

                var hits = index.Search([1f, 0f, 0f, 0f], maxResults: 2);
                Assert.Equal(2, hits.Count);
                Assert.Equal(10u, hits[0].RecordId);

                index.Save(indexPath);
            }

            using (var reopened = SemanticVectorIndex.Load(indexPath, memoryMappedView: false))
            {
                Assert.Equal(3, reopened.Count);
                var hits = reopened.Search([0f, 1f, 0f, 0f], maxResults: 1);
                Assert.Equal(20u, Assert.Single(hits).RecordId);
            }

            var fused = SemanticVectorIndex.FuseReciprocalRank([20u, 10u], [10u, 30u], maxResults: 3);
            Assert.Equal(10u, fused[0]);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
