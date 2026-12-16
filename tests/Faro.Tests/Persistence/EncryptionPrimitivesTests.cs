using Faro.Persistence;
using Xunit;

namespace Faro.Tests.Persistence;

/// <summary>
/// The building blocks of encryption at rest (docs/design/encryption-at-rest.md): key derivation,
/// key check, AES-GCM seal/open and the shared encryption header. Keys here are synthetic test
/// patterns, never real key material.
/// </summary>
public class EncryptionPrimitivesTests
{
    private static readonly byte[] TestKey = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
    private static readonly byte[] OtherTestKey = Enumerable.Range(0, 32).Select(i => (byte)(0xA0 + i)).ToArray();
    private static readonly byte[] TestSalt = Enumerable.Range(32, 32).Select(i => (byte)i).ToArray();

    [Fact]
    public void KnownAnswer_PinsTheKeyDerivationAndCipher()
    {
        // Computed independently with Python's `cryptography` package: HKDF-SHA256(ikm = key,
        // salt, info) and AES-256-GCM. A change here changes the on-disk format.
        var check = new byte[FileCipher.KeyCheckSize];
        FileCipher.ComputeKeyCheck(TestKey, TestSalt, check);
        Assert.Equal("D338583A5F1A7A345513FEB80DB41200", Convert.ToHexString(check));

        var nonce = new byte[FileCipher.NonceSize];
        FileCipher.CounterNonce(2, 7, nonce);
        Assert.Equal("020000000700000000000000", Convert.ToHexString(nonce));

        using (FileCipher checkpoint = FileCipher.Create(TestKey, TestSalt, FilePurpose.Checkpoint))
        {
            Assert.Equal(
                "04AAA16B7551D808C68F05BD536B0BF105BBD11F59059ADE67427263C4",
                Convert.ToHexString(checkpoint.Seal(nonce, "faro sentinel"u8, "aad"u8)));
        }

        using FileCipher wal = FileCipher.Create(TestKey, TestSalt, FilePurpose.Wal);
        Assert.Equal(
            "278E6C63E726AF7E227141D5F151410674E874157A0F1AE90F326C9C9E",
            Convert.ToHexString(wal.Seal(nonce, "faro sentinel"u8, "aad"u8)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(4096)]
    [InlineData(70_000)]
    public void SealThenOpen_RoundTrips(int length)
    {
        byte[] plaintext = Pattern(length);
        var nonce = new byte[FileCipher.NonceSize];
        FileCipher.RandomNonce(nonce);
        using FileCipher cipher = FileCipher.Create(TestKey, TestSalt, FilePurpose.Checkpoint);

        byte[] sealedData = cipher.Seal(nonce, plaintext, "where"u8);
        Assert.Equal(length + FileCipher.TagSize, sealedData.Length);
        if (length >= 16)
        {
            Assert.True(sealedData.AsSpan().IndexOf(plaintext.AsSpan(0, 16)) < 0, "ciphertext contains the plaintext");
        }

        Assert.Equal(plaintext, cipher.TryOpen(nonce, sealedData, "where"u8));

        var into = new byte[length];
        Assert.True(cipher.TryOpen(nonce, sealedData, "where"u8, into));
        Assert.Equal(plaintext, into);
    }

    [Fact]
    public void Open_FailsWithAnotherKeySaltOrPurpose()
    {
        byte[] plaintext = Pattern(100);
        var nonce = new byte[FileCipher.NonceSize];
        FileCipher.CounterNonce(1, 0, nonce);
        byte[] sealedData;
        using (FileCipher cipher = FileCipher.Create(TestKey, TestSalt, FilePurpose.Checkpoint))
        {
            sealedData = cipher.Seal(nonce, plaintext, default);
        }

        byte[] otherSalt = (byte[])TestSalt.Clone();
        otherSalt[^1] ^= 1;
        using FileCipher wrongKey = FileCipher.Create(OtherTestKey, TestSalt, FilePurpose.Checkpoint);
        using FileCipher wrongSalt = FileCipher.Create(TestKey, otherSalt, FilePurpose.Checkpoint);
        using FileCipher wrongPurpose = FileCipher.Create(TestKey, TestSalt, FilePurpose.Wal);
        Assert.Null(wrongKey.TryOpen(nonce, sealedData, default));
        Assert.Null(wrongSalt.TryOpen(nonce, sealedData, default));
        Assert.Null(wrongPurpose.TryOpen(nonce, sealedData, default));
    }

    [Fact]
    public void Open_DetectsEveryTamperedByteNonceAndAssociatedData()
    {
        byte[] plaintext = Pattern(40);
        var nonce = new byte[FileCipher.NonceSize];
        FileCipher.CounterNonce(2, 3, nonce);
        byte[] aad = [1, 2, 3, 4, 5, 6, 7, 8];
        using FileCipher cipher = FileCipher.Create(TestKey, TestSalt, FilePurpose.Checkpoint);
        byte[] sealedData = cipher.Seal(nonce, plaintext, aad);

        for (int i = 0; i < sealedData.Length; i++)
        {
            byte[] tampered = (byte[])sealedData.Clone();
            tampered[i] ^= 0x01;
            var into = new byte[plaintext.Length];
            Assert.False(cipher.TryOpen(nonce, tampered, aad, into), $"flipped byte {i} was accepted");
            Assert.All(into, b => Assert.Equal(0, b));
        }

        byte[] otherNonce = (byte[])nonce.Clone();
        otherNonce[0] ^= 1;
        Assert.Null(cipher.TryOpen(otherNonce, sealedData, aad));

        byte[] otherAad = (byte[])aad.Clone();
        otherAad[^1] ^= 1;
        Assert.Null(cipher.TryOpen(nonce, sealedData, otherAad));
        Assert.Null(cipher.TryOpen(nonce, sealedData, default));

        Assert.Null(cipher.TryOpen(nonce, sealedData.AsSpan(0, sealedData.Length - 1), aad));
        Assert.Null(cipher.TryOpen(nonce, sealedData.AsSpan(0, FileCipher.TagSize - 1), aad));
        Assert.False(cipher.TryOpen(nonce, sealedData, aad, new byte[plaintext.Length + 1]));
    }

    [Fact]
    public void KeyCheck_AcceptsOnlyTheRightKey_AndDiffersPerSalt()
    {
        var check = new byte[FileCipher.KeyCheckSize];
        FileCipher.ComputeKeyCheck(TestKey, TestSalt, check);
        Assert.True(FileCipher.KeyCheckMatches(TestKey, TestSalt, check));
        Assert.False(FileCipher.KeyCheckMatches(OtherTestKey, TestSalt, check));
        Assert.False(FileCipher.KeyCheckMatches(TestKey, TestSalt, check.AsSpan(1)));

        byte[] otherSalt = FileCipher.NewSalt();
        var otherCheck = new byte[FileCipher.KeyCheckSize];
        FileCipher.ComputeKeyCheck(TestKey, otherSalt, otherCheck);
        Assert.NotEqual(check, otherCheck);
        Assert.False(FileCipher.KeyCheckMatches(TestKey, otherSalt, check));
    }

    [Fact]
    public void SaltsAndRandomNoncesDoNotRepeat()
    {
        var salts = new HashSet<string>();
        for (int i = 0; i < 2_000; i++)
        {
            byte[] salt = FileCipher.NewSalt();
            Assert.Equal(FileCipher.SaltSize, salt.Length);
            Assert.True(salts.Add(Convert.ToHexString(salt)));
        }

        var nonces = new HashSet<string>();
        var nonce = new byte[FileCipher.NonceSize];
        for (int i = 0; i < 20_000; i++)
        {
            FileCipher.RandomNonce(nonce);
            Assert.True(nonces.Add(Convert.ToHexString(nonce)));
        }
    }

    [Fact]
    public void CounterNonces_AreDistinctAcrossDomainsAndCounters()
    {
        var nonces = new HashSet<string>();
        var nonce = new byte[FileCipher.NonceSize];
        foreach (uint domain in new uint[] { 1, 2, 3, uint.MaxValue })
        {
            foreach (ulong counter in new ulong[] { 0, 1, 2, 255, 256, uint.MaxValue, (ulong)uint.MaxValue + 1, ulong.MaxValue })
            {
                FileCipher.CounterNonce(domain, counter, nonce);
                Assert.True(nonces.Add(Convert.ToHexString(nonce)), $"nonce ({domain}, {counter}) repeats");
            }
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(16)]
    [InlineData(31)]
    [InlineData(33)]
    [InlineData(64)]
    public void FromKey_RejectsKeysThatAreNot32Bytes(int length)
    {
        ArgumentException error = Assert.Throws<ArgumentException>(() => FaroEncryption.FromKey(new byte[length]));
        Assert.Contains("32 bytes", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void FromKey_CopiesTheKey_AndDisposeZeroesIt()
    {
        Assert.True(FaroEncryption.IsSupported);
        byte[] source = (byte[])TestKey.Clone();
        FaroEncryption encryption = FaroEncryption.FromKey(source);
        source.AsSpan().Clear();
        Assert.Equal(TestKey, encryption.Key.ToArray());

        encryption.Dispose();
        Assert.Throws<ObjectDisposedException>(() => encryption.Key.ToArray());
        encryption.Dispose(); // idempotent
    }

    [Fact]
    public void EncryptionHeader_RoundTrips_AndVerifiesTheKey()
    {
        using FaroEncryption encryption = FaroEncryption.FromKey(TestKey);
        using FaroEncryption other = FaroEncryption.FromKey(OtherTestKey);
        EncryptionHeader header = EncryptionHeader.Create(encryption);
        Assert.Equal(FileCipher.AesGcmCipherId, header.CipherId);

        var bytes = new byte[EncryptionHeader.Size + 8];
        bytes.AsSpan().Fill(0xEE);
        header.Write(bytes);
        Assert.Equal(0, bytes[1]);
        Assert.Equal(0, bytes[3]);
        Assert.Equal(0xEE, bytes[EncryptionHeader.Size]);

        EncryptionHeader read = EncryptionHeader.Read(bytes);
        Assert.Equal(header.Salt, read.Salt);
        Assert.Equal(header.KeyCheck, read.KeyCheck);
        read.Verify(encryption, "test");

        Assert.Equal(FaroEncryptionError.KeyRequired,
            Assert.Throws<FaroEncryptionException>(() => read.Verify(null, "test")).Error);
        Assert.Equal(FaroEncryptionError.WrongKey,
            Assert.Throws<FaroEncryptionException>(() => read.Verify(other, "test")).Error);

        bytes[0] = 2;
        Assert.Equal(FaroEncryptionError.UnsupportedCipher,
            Assert.Throws<FaroEncryptionException>(() => EncryptionHeader.Read(bytes).Verify(encryption, "test")).Error);

        Assert.Throws<InvalidDataException>(() => EncryptionHeader.Read(bytes.AsSpan(0, EncryptionHeader.Size - 1)));
    }

    [Fact]
    public void EncryptionHeader_CipherRoundTripsAcrossInstances()
    {
        using FaroEncryption encryption = FaroEncryption.FromKey(TestKey);
        EncryptionHeader header = EncryptionHeader.Create(encryption);
        var nonce = new byte[FileCipher.NonceSize];
        FileCipher.RandomNonce(nonce);
        byte[] sealedData;
        using (FileCipher writer = header.CreateCipher(encryption, FilePurpose.Wal))
        {
            sealedData = writer.Seal(nonce, "payload-sentinel"u8, "ad"u8);
        }

        var bytes = new byte[EncryptionHeader.Size];
        header.Write(bytes);
        using FileCipher reader = EncryptionHeader.Read(bytes).CreateCipher(encryption, FilePurpose.Wal);
        Assert.Equal("payload-sentinel"u8.ToArray(), reader.TryOpen(nonce, sealedData, "ad"u8));

        // Two headers for the same key never share a salt, so their file keys differ.
        using FileCipher another = EncryptionHeader.Create(encryption).CreateCipher(encryption, FilePurpose.Wal);
        Assert.Null(another.TryOpen(nonce, sealedData, "ad"u8));
    }

    private static byte[] Pattern(int length)
    {
        var bytes = new byte[length];
        for (int i = 0; i < length; i++)
        {
            bytes[i] = (byte)((i * 31) + 7);
        }

        return bytes;
    }
}
