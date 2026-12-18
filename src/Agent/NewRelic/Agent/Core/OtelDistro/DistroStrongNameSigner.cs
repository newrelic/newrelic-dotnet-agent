// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection.Metadata;
using System.Security.Cryptography;

namespace NewRelic.Agent.Core.OtelDistro;

/// <summary>
/// Strong-name signs the .NET Framework companion assemblies <see cref="DistroCompanionWriter"/> writes, with the agent's
/// own key (<c>build/keys/NewRelicStrongNameKey.snk</c>, embedded in Core). That key file, private key included, is
/// already public in this repository; a strong name is an identity, not a security boundary. A .NET Framework
/// companion must be strong-named so its definitions can carry a full name with a public key token.
/// </summary>
/// <remarks>
/// No CryptoAPI (CSP) is involved: the <c>.snk</c> is parsed here rather than with <c>ImportCspBlob</c>, and signing and
/// hashing use ephemeral CNG objects (<c>RSACng</c>/<c>SHA1Cng</c> on .NET Framework, where <c>RSA.Create()</c> would be
/// CSP-backed; <c>RSA.Create()</c>/<c>SHA1.Create()</c> on .NET, which are never CSP-backed). CSP key containers need a
/// user profile and fail in IIS app pools with <c>LoadUserProfile=false</c>; an ephemeral CNG key needs neither.
/// </remarks>
public sealed class DistroStrongNameSigner
{
    private const string KeyResourceName = "NewRelic.Agent.Core.OtelDistro.CompanionKey.snk";
    private const uint SignatureAlgorithmRsaSign = 0x00002400; // CALG_RSA_SIGN
    private const uint HashAlgorithmSha1 = 0x00008004; // CALG_SHA1
    private const byte PrivateKeyBlobType = 0x07; // PRIVATEKEYBLOB
    private const byte PublicKeyBlobType = 0x06; // PUBLICKEYBLOB
    private const byte BlobVersion = 0x02;
    private const uint Rsa1Magic = 0x31415352; // "RSA1", public key
    private const uint Rsa2Magic = 0x32415352; // "RSA2", private key
    private const int BlobHeaderSize = 8; // BLOBHEADER { bType, bVersion, reserved, aiKeyAlg }
    private const int RsaPubKeySize = 12; // RSAPUBKEY { magic, bitlen, pubexp }
    private const int PublicKeyTokenLength = 8;

    private readonly RSAParameters _key;
    private readonly byte[] _publicKey;
    private readonly byte[] _publicKeyToken;

    private DistroStrongNameSigner(RSAParameters key)
    {
        _key = key;
        _publicKey = BuildPublicKey(key);
        _publicKeyToken = BuildPublicKeyToken(_publicKey);
        SignatureSize = key.Modulus.Length;
    }

    /// <summary>The assembly public key (a <c>PublicKeyBlob</c>), as stored in a signed assembly's definition. A copy.</summary>
    public byte[] PublicKey => (byte[])_publicKey.Clone();

    /// <summary>The 8-byte public key token of <see cref="PublicKey"/>. A copy.</summary>
    public byte[] PublicKeyToken => (byte[])_publicKeyToken.Clone();

    /// <summary>The size of a signature in bytes (the RSA modulus size), which the PE image reserves.</summary>
    internal int SignatureSize { get; }

    /// <summary>
    /// Loads the key embedded in Core. The resource is added by <c>Core.csproj</c>, so it is present in every build (no
    /// missing-resource path is handled; a build without it would not be a Core build).
    /// </summary>
    public static DistroStrongNameSigner FromEmbeddedKey()
    {
        using var stream = typeof(DistroStrongNameSigner).Assembly.GetManifestResourceStream(KeyResourceName);
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return FromKeyBlob(buffer.ToArray());
    }

    /// <summary>
    /// Loads an RSA key from the bytes of an <c>.snk</c> file: a CryptoAPI <c>PRIVATEKEYBLOB</c> (BLOBHEADER, RSAPUBKEY
    /// with magic <c>RSA2</c>, then the little-endian modulus, prime1, prime2, exponent1, exponent2, coefficient and
    /// private exponent).
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="snkBlob"/> is null.</exception>
    /// <exception cref="ArgumentException">The bytes are not an RSA private key blob, or are truncated.</exception>
    public static DistroStrongNameSigner FromKeyBlob(byte[] snkBlob)
    {
        if (snkBlob == null)
        {
            throw new ArgumentNullException(nameof(snkBlob));
        }

        if (snkBlob.Length < BlobHeaderSize + RsaPubKeySize)
        {
            throw InvalidKey("it is shorter than a key blob header");
        }

        if (snkBlob[0] != PrivateKeyBlobType || snkBlob[1] != BlobVersion)
        {
            throw InvalidKey("it is not a version 2 PRIVATEKEYBLOB");
        }

        if (BitConverter.ToUInt32(snkBlob, BlobHeaderSize) != Rsa2Magic)
        {
            throw InvalidKey("it is not an RSA private key");
        }

        var bitLength = BitConverter.ToInt32(snkBlob, BlobHeaderSize + 4);
        if (bitLength <= 0 || bitLength % 16 != 0)
        {
            throw InvalidKey("its key length is not a positive multiple of 16 bits");
        }

        var full = bitLength / 8;
        var half = bitLength / 16;
        if (snkBlob.Length < BlobHeaderSize + RsaPubKeySize + 2 * full + 5 * half)
        {
            throw InvalidKey("it is truncated");
        }

        var exponent = BitConverter.ToUInt32(snkBlob, BlobHeaderSize + 8);
        var offset = BlobHeaderSize + RsaPubKeySize;
        return new DistroStrongNameSigner(new RSAParameters
        {
            Exponent = BigEndianMinimal(exponent),
            Modulus = ReadBigEndian(snkBlob, ref offset, full),
            P = ReadBigEndian(snkBlob, ref offset, half),
            Q = ReadBigEndian(snkBlob, ref offset, half),
            DP = ReadBigEndian(snkBlob, ref offset, half),
            DQ = ReadBigEndian(snkBlob, ref offset, half),
            InverseQ = ReadBigEndian(snkBlob, ref offset, half),
            D = ReadBigEndian(snkBlob, ref offset, full),
        });
    }

    /// <summary>
    /// The strong-name signature over the content <c>ManagedPEBuilder.Sign</c> hands over: SHA-1, RSA PKCS#1 v1.5, then
    /// reversed, because a strong-name signature is stored little-endian.
    /// </summary>
    internal byte[] Sign(IEnumerable<Blob> content)
    {
        byte[] hash;
        using (var sha1 = CreateSha1())
        {
            foreach (var blob in content)
            {
                var segment = blob.GetBytes();
                sha1.TransformBlock(segment.Array, segment.Offset, segment.Count, null, 0);
            }

            sha1.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            hash = sha1.Hash;
        }

        using var rsa = CreateRsa();
        rsa.ImportParameters(_key);
        var signature = rsa.SignHash(hash, HashAlgorithmName.SHA1, RSASignaturePadding.Pkcs1);
        Array.Reverse(signature);
        return signature;
    }

#if NETFRAMEWORK
    private static RSA CreateRsa() => new RSACng();

    private static HashAlgorithm CreateSha1() => new SHA1Cng();
#else
    private static RSA CreateRsa() => RSA.Create();

    private static HashAlgorithm CreateSha1() => SHA1.Create();
#endif

    private static ArgumentException InvalidKey(string reason) =>
        new ArgumentException("The strong-name key is not valid: " + reason + ".", "snkBlob");

    private static byte[] ReadBigEndian(byte[] blob, ref int offset, int length)
    {
        var value = new byte[length];
        for (var i = 0; i < length; i++)
        {
            value[i] = blob[offset + length - 1 - i];
        }

        offset += length;
        return value;
    }

    private static byte[] BigEndianMinimal(uint value)
    {
        var bytes = new[] { (byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value };
        var start = 0;
        while (start < bytes.Length - 1 && bytes[start] == 0)
        {
            start++;
        }

        var result = new byte[bytes.Length - start];
        Array.Copy(bytes, start, result, 0, result.Length);
        return result;
    }

    /// <summary>
    /// <c>PublicKeyBlob</c> { SigAlgID, HashAlgID, cbPublicKey } followed by the CAPI <c>PUBLICKEYBLOB</c>: BLOBHEADER,
    /// RSAPUBKEY { "RSA1", bit length, public exponent } and the modulus, all little-endian.
    /// </summary>
    private static byte[] BuildPublicKey(RSAParameters key)
    {
        var modulus = key.Modulus;
        uint exponent = 0;
        foreach (var b in key.Exponent)
        {
            exponent = (exponent << 8) | b;
        }

        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(SignatureAlgorithmRsaSign);
        writer.Write(HashAlgorithmSha1);
        writer.Write(BlobHeaderSize + RsaPubKeySize + modulus.Length);
        writer.Write(PublicKeyBlobType);
        writer.Write(BlobVersion);
        writer.Write((ushort)0);
        writer.Write(SignatureAlgorithmRsaSign);
        writer.Write(Rsa1Magic);
        writer.Write(modulus.Length * 8);
        writer.Write(exponent);
        for (var i = modulus.Length - 1; i >= 0; i--)
        {
            writer.Write(modulus[i]);
        }

        writer.Flush();
        return stream.ToArray();
    }

    /// <summary>The last 8 bytes of the SHA-1 of the public key, reversed.</summary>
    private static byte[] BuildPublicKeyToken(byte[] publicKey)
    {
        using var sha1 = CreateSha1();
        var hash = sha1.ComputeHash(publicKey);
        var token = new byte[PublicKeyTokenLength];
        for (var i = 0; i < PublicKeyTokenLength; i++)
        {
            token[i] = hash[hash.Length - 1 - i];
        }

        return token;
    }
}
