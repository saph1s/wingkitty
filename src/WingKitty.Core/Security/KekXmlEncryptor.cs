using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Microsoft.AspNetCore.DataProtection.XmlEncryption;
using Microsoft.Extensions.DependencyInjection;

namespace WingKitty.Core.Security;

/// <summary>
/// Encrypts ASP.NET Core Data Protection key ring XML documents at rest in PostgreSQL
/// using AES-256-GCM with an HKDF-SHA512 key derived from <see cref="MasterKekProvider"/>.
/// </summary>
public sealed class KekXmlEncryptor(MasterKekProvider kekProvider) : IXmlEncryptor
{
    internal const string Purpose = "DataProtectionXmlKeyRing";
    internal const int NonceSize = 12;
    internal const int TagSize = 16;

    public EncryptedXmlInfo Encrypt(XElement plaintextElement)
    {
        ArgumentNullException.ThrowIfNull(plaintextElement);

        var derivedKey = kekProvider.DerivePurposeKey(Purpose)
                         ?? throw new InvalidOperationException(
                             "Cannot encrypt Data Protection XML key because WingKitty:Security:KekFile is not configured.");

        try
        {
            var plaintextBytes = Encoding.UTF8.GetBytes(plaintextElement.ToString(SaveOptions.DisableFormatting));
            var nonce = RandomNumberGenerator.GetBytes(NonceSize);
            var ciphertext = new byte[plaintextBytes.Length];
            var tag = new byte[TagSize];
            var aad = Encoding.UTF8.GetBytes(Purpose);

            using var aes = new AesGcm(derivedKey, TagSize);
            aes.Encrypt(nonce, plaintextBytes, ciphertext, tag, aad);
            CryptographicOperations.ZeroMemory(plaintextBytes);

            var combined = new byte[NonceSize + TagSize + ciphertext.Length];
            nonce.CopyTo(combined, 0);
            tag.CopyTo(combined, NonceSize);
            ciphertext.CopyTo(combined, NonceSize + TagSize);

            var encryptedElement = new XElement(
                "encryptedKey",
                new XComment("Encrypted by WingKitty KekXmlEncryptor (AES-256-GCM + HKDF-SHA512)"),
                new XElement("value", Convert.ToBase64String(combined)));

            return new EncryptedXmlInfo(encryptedElement, typeof(KekXmlDecryptor));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(derivedKey);
        }
    }
}

public sealed class KekXmlDecryptor(IServiceProvider services) : IXmlDecryptor
{
    public XElement Decrypt(XElement encryptedElement)
    {
        ArgumentNullException.ThrowIfNull(encryptedElement);

        var kekProvider = services.GetRequiredService<MasterKekProvider>();
        var derivedKey = kekProvider.DerivePurposeKey(KekXmlEncryptor.Purpose)
                         ?? throw new InvalidOperationException(
                             "Cannot decrypt Data Protection XML key because WingKitty:Security:KekFile is not configured.");

        var valueBase64 = encryptedElement.Element("value")?.Value
                          ?? throw new CryptographicException(
                              "Encrypted Data Protection key element is missing <value>.");

        var combined = Convert.FromBase64String(valueBase64);
        if (combined.Length < KekXmlEncryptor.NonceSize + KekXmlEncryptor.TagSize)
            throw new CryptographicException("Corrupted Data Protection XML key ciphertext.");

        var nonce = combined.AsSpan(0, KekXmlEncryptor.NonceSize);
        var tag = combined.AsSpan(KekXmlEncryptor.NonceSize, KekXmlEncryptor.TagSize);
        var ciphertext = combined.AsSpan(KekXmlEncryptor.NonceSize + KekXmlEncryptor.TagSize);
        var plaintext = new byte[ciphertext.Length];
        var aad = Encoding.UTF8.GetBytes(KekXmlEncryptor.Purpose);

        try
        {
            using var aes = new AesGcm(derivedKey, KekXmlEncryptor.TagSize);
            aes.Decrypt(nonce, ciphertext, tag, plaintext, aad);
            var xml = Encoding.UTF8.GetString(plaintext);
            return XElement.Parse(xml);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(derivedKey);
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }
}
