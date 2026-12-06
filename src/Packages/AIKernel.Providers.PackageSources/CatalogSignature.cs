using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AIKernel.Contracts.PackageManagement;

namespace AIKernel.Providers.PackageSources;

internal static class CatalogSignature
{
    internal static async Task<byte[]> ReadBoundedAsync(Stream input, int limit, CancellationToken cancellation)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[Math.Min(limit + 1, 32768)];
        int count;
        while ((count = await input.ReadAsync(chunk, cancellation)) != 0)
        {
            if (buffer.Length + count > limit) throw new InvalidDataException("Catalog input exceeds its size limit.");
            buffer.Write(chunk, 0, count);
        }
        return buffer.ToArray();
    }

    internal static async Task<byte[]> AuthenticateAsync(PackageRepository repository, HttpClient client, CancellationToken cancellation)
    {
        var path = Environment.GetEnvironmentVariable("AIKERNEL_CATALOG_TRUST_FILE");
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            throw new CryptographicException("Catalog trust configuration is required.");

        var options = new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 8 };
        using var trustFile = File.OpenRead(path);
        using var trust = JsonDocument.Parse(await ReadBoundedAsync(trustFile, 256 * 1024, cancellation), options);
        var signatureUri = new Uri(repository.CatalogUri.AbsoluteUri + ".sig.json");
        using var response = await client.GetAsync(signatureUri, HttpCompletionOption.ResponseHeadersRead, cancellation);
        if (!response.IsSuccessStatusCode || response.RequestMessage?.RequestUri != signatureUri)
            throw new CryptographicException("Catalog signature unavailable.");
        using var body = await response.Content.ReadAsStreamAsync(cancellation);
        using var document = JsonDocument.Parse(await ReadBoundedAsync(body, 16 * 1024, cancellation), options);
        var envelope = document.RootElement;
        var keyId = envelope.GetProperty("keyId").GetString();
        var digest = envelope.GetProperty("sha256").GetString();
        if (!envelope.GetProperty("algorithm").ValueEquals("ES256") || !IsDigest(keyId) || !IsDigest(digest))
            throw new CryptographicException("Invalid catalog signature envelope.");

        var matched = trust.RootElement.GetProperty("keys").EnumerateArray()
            .Where(k => k.GetProperty("repository").ValueEquals(repository.Id) && k.GetProperty("keyId").ValueEquals(keyId))
            .ToArray();
        if (matched.Length != 1 || !matched[0].GetProperty("state").ValueEquals("active"))
            throw new CryptographicException("An active key for this repository is required.");
        var spki = matched[0].GetProperty("spki").GetBytesFromBase64();
        using var key = ECDsa.Create();
        key.ImportSubjectPublicKeyInfo(spki, out int consumed);
        if (consumed != spki.Length || key.ExportParameters(false).Curve.Oid.Value != "1.2.840.10045.3.1.7" ||
            Convert.ToHexStringLower(SHA256.HashData(spki)) != keyId)
            throw new CryptographicException("Unexpected catalog public key.");
        var message = Encoding.UTF8.GetBytes($"AIKernel.catalog.v1\n{repository.Id}\n{digest}\n");
        if (!key.VerifyData(message, envelope.GetProperty("signature").GetBytesFromBase64(),
                HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence))
            throw new CryptographicException("Invalid catalog signature.");
        return Convert.FromHexString(digest!);
    }

    private static bool IsDigest(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitLower);
}
