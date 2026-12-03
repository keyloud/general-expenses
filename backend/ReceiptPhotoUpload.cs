using System.Security.Cryptography;

namespace GeneralExpenses.Api;

public sealed record ReceiptPhotoUpload(string Name, string ContentType, byte[] Data)
{
    public string Id { get; } = Convert.ToHexString(SHA256.HashData(Data)).ToLowerInvariant();
}
