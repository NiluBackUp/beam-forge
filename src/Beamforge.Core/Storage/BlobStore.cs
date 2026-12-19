using System.Security.Cryptography;

namespace Beamforge.Core.Storage;

public sealed record StoredBlob(string Sha256, string RelativePath, string FullPath, long SizeBytes);

/// <summary>
/// Content-addressed local blob store using SHA-256 paths.
/// </summary>
public sealed class BlobStore
{
    public string RootDir { get; }

    public BlobStore(string rootDir)
    {
        RootDir = Path.GetFullPath(rootDir);
        Directory.CreateDirectory(RootDir);
    }

    public StoredBlob PutBytes(byte[] data, string extension)
    {
        var ext = NormalizeExtension(extension);
        var sha = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
        var relPath = Path.Combine(sha[..2], sha[2..4], sha + ext);
        var fullPath = Path.Combine(RootDir, relPath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);

        if (!File.Exists(fullPath))
        {
            File.WriteAllBytes(fullPath, data);
        }

        return new StoredBlob(sha, relPath.Replace('\\', '/'), fullPath, data.LongLength);
    }

    public StoredBlob PutFile(string sourceFilePath, string? overrideExtension = null)
    {
        var bytes = File.ReadAllBytes(sourceFilePath);
        var ext = overrideExtension ?? Path.GetExtension(sourceFilePath);
        return PutBytes(bytes, ext);
    }

    public string ResolveFullPath(string relativeOrFullPath)
    {
        return Path.IsPathRooted(relativeOrFullPath)
            ? Path.GetFullPath(relativeOrFullPath)
            : Path.GetFullPath(Path.Combine(RootDir, relativeOrFullPath));
    }

    public bool VerifyIntegrity(string relativeOrFullPath, string expectedSha256)
    {
        var full = ResolveFullPath(relativeOrFullPath);
        if (!File.Exists(full)) return false;
        using var stream = File.OpenRead(full);
        var actual = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        return string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeExtension(string ext)
    {
        if (string.IsNullOrWhiteSpace(ext)) return ".bin";
        return ext.StartsWith('.') ? ext.ToLowerInvariant() : "." + ext.ToLowerInvariant();
    }
}
