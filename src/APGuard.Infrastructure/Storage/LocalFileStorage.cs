namespace APGuard.Infrastructure.Storage;

public interface IDocumentStorage
{
    Task<string> SaveAsync(Stream content, string fileName, CancellationToken ct = default);
    Task<byte[]> ReadAsync(string path, CancellationToken ct = default);
    Task<bool> ExistsAsync(string path, CancellationToken ct = default);
}

/// <summary>Stores uploads on local disk (development). <see cref="AzureBlobStorage"/> is used in Azure.</summary>
public class LocalFileStorage(string root) : IDocumentStorage
{
    private readonly string _root = Path.GetFullPath(root);

    public async Task<string> SaveAsync(Stream content, string fileName, CancellationToken ct = default)
    {
        var relative = $"{DateTime.UtcNow:yyyyMMdd}/{Guid.NewGuid():N}{Path.GetExtension(fileName)}";
        var full = Resolve(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        await using var fs = File.Create(full);
        await content.CopyToAsync(fs, ct);
        return relative;
    }

    public Task<byte[]> ReadAsync(string path, CancellationToken ct = default) => File.ReadAllBytesAsync(Resolve(path), ct);

    public Task<bool> ExistsAsync(string path, CancellationToken ct = default) => Task.FromResult(File.Exists(Resolve(path)));

    private string Resolve(string path)
    {
        var full = Path.GetFullPath(Path.Combine(_root, path));
        if (!full.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("Path outside storage root.");
        return full;
    }
}
