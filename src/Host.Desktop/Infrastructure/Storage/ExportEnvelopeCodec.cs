using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Host.Desktop.Core.Models;

namespace Host.Desktop.Infrastructure.Storage;

/// <summary>
/// 迁移信封编解码：口令经 PBKDF2 派生密钥，AES-GCM 同时提供机密性与完整性。
/// 纯静态无状态，明文口令与派生密钥仅在调用栈内存活，finally 中清零。
/// </summary>
public static class ExportEnvelopeCodec
{
    public const string CodeEnvelopeInvalid = "EXPORT_ENVELOPE_INVALID";
    public const string CodeDecryptFailed = "EXPORT_DECRYPT_FAILED";
    public const string CodeSchemaUnsupported = "EXPORT_SCHEMA_UNSUPPORTED";

    private const string Magic = "HALOEXPORT";
    private const int SupportedVersion = 1;
    private const int SaltSize = 16;
    private const int IvSize = 12;
    private const int TagSize = 16;
    private const int KeySize = 32;
    private const int DefaultIterations = 100_000;

    /// <summary>空口令降级混淆使用的固定盐（仅防随手查看，不防逆向）。</summary>
    private static readonly byte[] ObfuscationSalt = Encoding.UTF8.GetBytes(
        "HaloAgent.Transfer.ObfuscationSalt.v1"
    );

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>加密明文 JSON，返回可直接落盘的单行 Base64 文本。</summary>
    public static string Encode(string plainJson, string password)
    {
        ArgumentNullException.ThrowIfNull(plainJson);

        bool obfuscated = string.IsNullOrEmpty(password);
        byte[] plainBytes = Encoding.UTF8.GetBytes(plainJson);
        byte[] salt = obfuscated ? ObfuscationSalt : RandomNumberGenerator.GetBytes(SaltSize);
        byte[] iv = RandomNumberGenerator.GetBytes(IvSize);
        byte[] key = RandomNumberGenerator.GetBytes(KeySize);
        byte[] cipher = new byte[plainBytes.Length];
        byte[] tag = new byte[TagSize];
        byte[] sealedBytes = new byte[plainBytes.Length + TagSize];

        try
        {
            DeriveKey(password, salt, key);
            using (var aes = new AesGcm(key))
            {
                aes.Encrypt(iv, plainBytes, cipher, tag);
            }

            Buffer.BlockCopy(cipher, 0, sealedBytes, 0, cipher.Length);
            Buffer.BlockCopy(tag, 0, sealedBytes, cipher.Length, tag.Length);

            var envelope = new ExportEnvelope
            {
                Magic = Magic,
                Version = SupportedVersion,
                Kdf = "PBKDF2-SHA256",
                Iterations = DefaultIterations,
                Salt = Convert.ToBase64String(salt),
                Iv = Convert.ToBase64String(iv),
                Cipher = Convert.ToBase64String(sealedBytes),
                Obfuscated = obfuscated
            };

            string envelopeJson = JsonSerializer.Serialize(
                envelope,
                HaloJsonOptions.CompactCamelCase
            );
            return Convert.ToBase64String(Utf8NoBom.GetBytes(envelopeJson));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plainBytes);
            CryptographicOperations.ZeroMemory(cipher);
            CryptographicOperations.ZeroMemory(tag);
            CryptographicOperations.ZeroMemory(sealedBytes);
        }
    }

    /// <summary>
    /// 校验信封并解密为明文 JSON。魔数或结构不符抛 <see cref="CodeEnvelopeInvalid"/>，
    /// 版本超前抛 <see cref="CodeSchemaUnsupported"/>；口令错误与密文损坏统一抛
    /// <see cref="CodeDecryptFailed"/>（不区分原因，避免 oracle 泄露）。
    /// </summary>
    public static string Decode(string fileContent, string password)
    {
        ExportEnvelope envelope = ParseEnvelope(fileContent);
        if (envelope.Version > SupportedVersion)
        {
            throw new ExportEnvelopeException(
                CodeSchemaUnsupported,
                $"导出文件版本 {envelope.Version} 高于当前支持的 {SupportedVersion}。"
            );
        }

        byte[] salt;
        byte[] iv;
        byte[] sealedBytes;
        try
        {
            salt = Convert.FromBase64String(envelope.Salt);
            iv = Convert.FromBase64String(envelope.Iv);
            sealedBytes = Convert.FromBase64String(envelope.Cipher);
        }
        catch (FormatException)
        {
            throw new ExportEnvelopeException(CodeEnvelopeInvalid, "导出文件信封字段损坏。");
        }

        if (salt.Length is 0 or > 64 || iv.Length != IvSize || sealedBytes.Length < TagSize)
        {
            throw new ExportEnvelopeException(CodeEnvelopeInvalid, "导出文件信封字段长度非法。");
        }

        int cipherLength = sealedBytes.Length - TagSize;
        byte[] cipher = sealedBytes[..cipherLength];
        byte[] tag = sealedBytes[cipherLength..];
        byte[] key = RandomNumberGenerator.GetBytes(KeySize);
        byte[] plainBytes = new byte[cipherLength];

        try
        {
            DeriveKey(password, salt, key);
            using (var aes = new AesGcm(key))
            {
                aes.Decrypt(iv, cipher, tag, plainBytes);
            }

            return Utf8NoBom.GetString(plainBytes);
        }
        catch (CryptographicException)
        {
            throw new ExportEnvelopeException(CodeDecryptFailed, "口令错误或文件已损坏。");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plainBytes);
            CryptographicOperations.ZeroMemory(sealedBytes);
        }
    }

    private static ExportEnvelope ParseEnvelope(string fileContent)
    {
        if (string.IsNullOrWhiteSpace(fileContent))
        {
            throw new ExportEnvelopeException(CodeEnvelopeInvalid, "导出文件内容为空。");
        }

        byte[] envelopeBytes;
        try
        {
            envelopeBytes = Convert.FromBase64String(fileContent.Trim());
        }
        catch (FormatException)
        {
            throw new ExportEnvelopeException(CodeEnvelopeInvalid, "不是有效的导出文件。");
        }

        ExportEnvelope? envelope;
        try
        {
            envelope = JsonSerializer.Deserialize<ExportEnvelope>(
                Utf8NoBom.GetString(envelopeBytes),
                HaloJsonOptions.CompactCamelCase
            );
        }
        catch (JsonException)
        {
            throw new ExportEnvelopeException(CodeEnvelopeInvalid, "不是有效的导出文件。");
        }

        if (
            envelope == null
            || !string.Equals(envelope.Magic, Magic, StringComparison.Ordinal)
            || envelope.Version <= 0
            || envelope.Iterations is <= 0 or > 10_000_000
            || string.IsNullOrWhiteSpace(envelope.Kdf)
        )
        {
            throw new ExportEnvelopeException(CodeEnvelopeInvalid, "不是有效的导出文件。");
        }

        return envelope;
    }

    private static void DeriveKey(string password, byte[] salt, byte[] destination)
    {
        byte[] passwordBytes = Encoding.UTF8.GetBytes(password ?? string.Empty);
        try
        {
            byte[] derived = Rfc2898DeriveBytes.Pbkdf2(
                passwordBytes,
                salt,
                DefaultIterations,
                HashAlgorithmName.SHA256,
                destination.Length
            );
            Buffer.BlockCopy(derived, 0, destination, 0, destination.Length);
            CryptographicOperations.ZeroMemory(derived);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(passwordBytes);
        }
    }
}

/// <summary>信封解析与解密失败的统一异常，<see cref="Code"/> 为稳定错误码。</summary>
public sealed class ExportEnvelopeException : Exception
{
    public ExportEnvelopeException(string code, string message)
        : base(message)
    {
        Code = code;
    }

    public string Code { get; }
}
