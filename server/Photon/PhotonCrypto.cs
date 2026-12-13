using System.Numerics;
using System.Security.Cryptography;

namespace PhasmoServer.Photon;

/// <summary>Photon's handshake: Diffie-Hellman (Oakley group 1, generator 22), SHA-256, AES-CBC with a zero IV.</summary>
public sealed class PhotonCrypto
{
    private static readonly BigInteger Prime = new(Convert.FromHexString(
        "FFFFFFFFFFFFFFFFC90FDAA22168C234C4C6628B80DC1CD129024E088A67CC74020BBEA63B139B22514A08798E3404DD" +
        "EF9519B3CD3A431B302B0A6DF25F14374FE1356D6D51C245E485B576625E7EC6F44C42E9A63A3620FFFFFFFFFFFFFFFF"),
        isUnsigned: true, isBigEndian: true);

    private readonly BigInteger _secret = new(RandomNumberGenerator.GetBytes(40), isUnsigned: true);
    private byte[]? _key;

    public byte[] PublicKey => BigInteger.ModPow(22, _secret, Prime).ToByteArray(isUnsigned: true, isBigEndian: true);

    public void Derive(byte[] otherPublicKey)
    {
        var other = new BigInteger(otherPublicKey, isUnsigned: true, isBigEndian: true);
        if (other <= 1 || other >= Prime - 1) throw new InvalidDataException("Bad public key");
        _key = SHA256.HashData(BigInteger.ModPow(other, _secret, Prime).ToByteArray(isUnsigned: true, isBigEndian: true));
    }

    public byte[] Encrypt(ReadOnlySpan<byte> data)
    {
        using var aes = Aes.Create();
        aes.Key = _key ?? throw new InvalidOperationException("No key");
        return aes.EncryptCbc(data, new byte[16]);
    }

    public byte[] Decrypt(ReadOnlySpan<byte> data)
    {
        using var aes = Aes.Create();
        aes.Key = _key ?? throw new InvalidDataException("Encrypted message before key exchange");
        return aes.DecryptCbc(data, new byte[16]);
    }
}
