using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace PhantomDM.App.Services;

public enum HashAlgorithmKind
{
    Sha256,
    Sha1,
    Md5,
}

/// <summary>Streaming hash computation with progress (never loads the file into memory).</summary>
public static class HashService
{
    public static async Task<string> ComputeAsync(
        string filePath, HashAlgorithmKind algorithm,
        IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        using HashAlgorithm hash = algorithm switch
        {
            HashAlgorithmKind.Sha256 => SHA256.Create(),
            HashAlgorithmKind.Sha1 => SHA1.Create(),
            _ => MD5.Create(),
        };

        await using var stream = new FileStream(
            filePath, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 81920, useAsync: true);
        var total = stream.Length;
        var buffer = new byte[81920];
        long readTotal = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            hash.TransformBlock(buffer, 0, read, null, 0);
            readTotal += read;
            if (total > 0) progress?.Report(readTotal * 100.0 / total);
        }
        hash.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        progress?.Report(100);
        return Convert.ToHexString(hash.Hash!).ToLowerInvariant();
    }
}
