using System;
using System.Security.Cryptography;
using System.Text;

namespace OpenIPC.Viewer.Infrastructure.Access;

// Crypto primitives for the .ovac envelope. Same algorithm choices as
// EncryptedFileSecretsStore (PBKDF2-SHA256 → AES-GCM-256) so there's one crypto
// story across the app.
//
// Scheme: a random 32-byte File Master Key (FMK) encrypts every camera's
// credentials. The FMK is then WRAPPED (AES-GCM) under a key derived from each
// principal's password — the admin and each employee. Signing in = unwrapping
// the FMK; the AES-GCM auth tag IS the password verifier (a wrong password
// fails the tag, no separate hash stored).
//
// Honest limitation (interim): every principal's wrap protects the SAME FMK, so
// anyone who can sign in can technically decrypt EVERY camera's credentials in
// the file, not just their assigned subset. Subset isolation is enforced by the
// service + UI, not cryptographically. True per-user isolation arrives with the
// cloud auth that replaces this file. Same threat tier as the secrets store:
// protects against drive-by file reads, not a determined local attacker.
internal static class AccessConfigCrypto
{
    public const int SaltLength = 32;
    public const int KeyLength = 32;   // FMK and every derived KEK are 256-bit
    public const int NonceLength = 12;
    public const int TagLength = 16;
    public const int DefaultIterations = 100_000;

    public static byte[] NewFileMasterKey() => RandomNumberGenerator.GetBytes(KeyLength);

    public static byte[] NewSalt() => RandomNumberGenerator.GetBytes(SaltLength);

    private static byte[] DeriveKek(string password, byte[] salt, int iterations) =>
        Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(password), salt, iterations, HashAlgorithmName.SHA256, KeyLength);

    // Wrap (encrypt) the FMK under a password. Caller supplies the salt so it
    // can be persisted in the same record. Returns (nonce, cipher, tag).
    public static (byte[] Nonce, byte[] Cipher, byte[] Tag) Wrap(
        byte[] fileMasterKey, string password, byte[] salt, int iterations)
    {
        var kek = DeriveKek(password, salt, iterations);
        try
        {
            return EncryptRaw(kek, fileMasterKey);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(kek);
        }
    }

    // Unwrap the FMK. Throws CryptographicException on a wrong password (the
    // service maps that to InvalidAccessPasswordException).
    public static byte[] Unwrap(
        byte[] nonce, byte[] cipher, byte[] tag, string password, byte[] salt, int iterations)
    {
        var kek = DeriveKek(password, salt, iterations);
        try
        {
            return DecryptRaw(kek, nonce, cipher, tag);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(kek);
        }
    }

    // Encrypt arbitrary plaintext (a camera credential string) under the FMK.
    public static (byte[] Nonce, byte[] Cipher, byte[] Tag) Encrypt(byte[] fileMasterKey, byte[] plaintext)
        => EncryptRaw(fileMasterKey, plaintext);

    public static byte[] Decrypt(byte[] fileMasterKey, byte[] nonce, byte[] cipher, byte[] tag)
        => DecryptRaw(fileMasterKey, nonce, cipher, tag);

    private static (byte[] Nonce, byte[] Cipher, byte[] Tag) EncryptRaw(byte[] key, byte[] plaintext)
    {
        var nonce = RandomNumberGenerator.GetBytes(NonceLength);
        var cipher = new byte[plaintext.Length];
        var tag = new byte[TagLength];
        using var aes = new AesGcm(key, TagLength);
        aes.Encrypt(nonce, plaintext, cipher, tag);
        return (nonce, cipher, tag);
    }

    private static byte[] DecryptRaw(byte[] key, byte[] nonce, byte[] cipher, byte[] tag)
    {
        var plain = new byte[cipher.Length];
        using var aes = new AesGcm(key, TagLength);
        aes.Decrypt(nonce, cipher, tag, plain); // throws CryptographicException on tag mismatch
        return plain;
    }
}
