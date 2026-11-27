using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;

namespace APGuard.Infrastructure.Storage;

/// <summary>Stores uploads in a private Azure Blob Storage container (Storage:Provider = "AzureBlob").</summary>
public class AzureBlobStorage(BlobContainerClient container) : IDocumentStorage
{
    private volatile bool _ensured;

    public async Task<string> SaveAsync(Stream content, string fileName, CancellationToken ct = default)
    {
        await EnsureContainerAsync(ct);
        var name = $"{DateTime.UtcNow:yyyyMMdd}/{Guid.NewGuid():N}{Path.GetExtension(fileName)}";
        await container.GetBlobClient(name).UploadAsync(content, overwrite: false, ct);
        return name;
    }

    public async Task<byte[]> ReadAsync(string path, CancellationToken ct = default)
    {
        var result = await container.GetBlobClient(path).DownloadContentAsync(ct);
        return result.Value.Content.ToArray();
    }

    public async Task<bool> ExistsAsync(string path, CancellationToken ct = default) =>
        (await container.GetBlobClient(path).ExistsAsync(ct)).Value;

    private async Task EnsureContainerAsync(CancellationToken ct)
    {
        if (_ensured) return;
        await container.CreateIfNotExistsAsync(PublicAccessType.None, cancellationToken: ct);
        _ensured = true;
    }
}
