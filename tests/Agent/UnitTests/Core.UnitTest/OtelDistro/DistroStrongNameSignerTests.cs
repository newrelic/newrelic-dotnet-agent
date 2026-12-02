// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using NUnit.Framework;
#if NETFRAMEWORK
using System.Runtime.InteropServices;
#endif

namespace NewRelic.Agent.Core.OtelDistro;

[TestFixture]
public class DistroStrongNameSignerTests
{
    private const int CheckSumOffsetInOptionalHeader = 64;
    private const int SectionHeaderSize = 40;

    // NewRelic.Api.Agent is signed by the C# compiler with build/keys/NewRelicStrongNameKey.snk, the embedded key.
    private static readonly byte[] CompilerPublicKey = typeof(global::NewRelic.Api.Agent.TraceAttribute).Assembly.GetName().GetPublicKey();
    private static readonly byte[] CompilerPublicKeyToken = typeof(global::NewRelic.Api.Agent.TraceAttribute).Assembly.GetName().GetPublicKeyToken();

    [Test]
    public void FromEmbeddedKey_PublicKeyAndToken_MatchTheCompilers()
    {
        var signer = DistroStrongNameSigner.FromEmbeddedKey();

        Assert.That(signer.PublicKey, Is.EqualTo(CompilerPublicKey));
        Assert.That(signer.PublicKeyToken, Is.EqualTo(CompilerPublicKeyToken));
        Assert.That(signer.PublicKeyToken, Has.Length.EqualTo(8));
        // PublicKeyBlob header: SigAlgID CALG_RSA_SIGN, HashAlgID CALG_SHA1, then the length of the CAPI public key blob.
        Assert.That(signer.PublicKey.Take(12), Is.EqualTo(new byte[] { 0x00, 0x24, 0x00, 0x00, 0x04, 0x80, 0x00, 0x00, 0x94, 0x00, 0x00, 0x00 }));
    }

    [Test]
    public void FromKeyBlob_RepositoryKeyFile_SameKeyAsEmbedded()
    {
        var signer = DistroStrongNameSigner.FromKeyBlob(KeyFileBytes());

        Assert.That(signer.PublicKey, Is.EqualTo(CompilerPublicKey));
        Assert.That(signer.PublicKeyToken, Is.EqualTo(CompilerPublicKeyToken));
    }

    [Test]
    public void FromKeyBlob_Null_Throws()
    {
        Assert.That(() => DistroStrongNameSigner.FromKeyBlob(null), Throws.ArgumentNullException);
    }

    private static IEnumerable<TestCaseData> MalformedBlobs()
    {
        var key = KeyFileBytes();
        yield return new TestCaseData(new byte[19], "shorter than a key blob header").SetName("FromKeyBlob_Short_Throws");
        yield return new TestCaseData(With(key, 0, 0x06), "not a version 2 PRIVATEKEYBLOB").SetName("FromKeyBlob_PublicKeyBlobType_Throws");
        yield return new TestCaseData(With(key, 1, 0x01), "not a version 2 PRIVATEKEYBLOB").SetName("FromKeyBlob_WrongVersion_Throws");
        yield return new TestCaseData(With(key, 11, (byte)'1'), "not an RSA private key").SetName("FromKeyBlob_Rsa1Magic_Throws");
        yield return new TestCaseData(WithInt(key, 12, 0), "positive multiple of 16 bits").SetName("FromKeyBlob_ZeroBitLength_Throws");
        yield return new TestCaseData(WithInt(key, 12, -1024), "positive multiple of 16 bits").SetName("FromKeyBlob_NegativeBitLength_Throws");
        yield return new TestCaseData(WithInt(key, 12, 1000), "positive multiple of 16 bits").SetName("FromKeyBlob_BitLengthNotMultipleOf16_Throws");
        yield return new TestCaseData(key.Take(key.Length - 1).ToArray(), "truncated").SetName("FromKeyBlob_Truncated_Throws");
    }

    [TestCaseSource(nameof(MalformedBlobs))]
    public void FromKeyBlob_Malformed_ThrowsArgumentException(byte[] blob, string reason)
    {
        Assert.That(() => DistroStrongNameSigner.FromKeyBlob(blob), Throws.ArgumentException.With.Message.Contains(reason).And.Property("ParamName").EqualTo("snkBlob"));
    }

    [Test]
    public void FromKeyBlob_SmallPublicExponent_RoundTripsIntoThePublicKey()
    {
        var signer = DistroStrongNameSigner.FromKeyBlob(WithInt(KeyFileBytes(), 16, 3));

        Assert.That(signer.PublicKey.Skip(28).Take(4), Is.EqualTo(new byte[] { 3, 0, 0, 0 }));
    }

    [Test]
    public void PublicKey_ReturnsACopy()
    {
        var signer = DistroStrongNameSigner.FromEmbeddedKey();

        signer.PublicKey[0] = 0xFF;
        signer.PublicKeyToken[0] = 0xFF;

        Assert.That(signer.PublicKey, Is.EqualTo(CompilerPublicKey));
        Assert.That(signer.PublicKeyToken, Is.EqualTo(CompilerPublicKeyToken));
    }

    [Test]
    public void Signer_SignatureVerifies()
    {
        var image = SignedCompanion();

        Assert.Multiple(() =>
        {
            Assert.That(VerifyIndependently(image), Is.True);
#if NETFRAMEWORK
            Assert.That(VerifyWithRuntime(image), Is.True, "mscoree StrongNameSignatureVerificationEx");
#endif
        });
    }

    [Test]
    public void Signer_TamperedImage_FailsVerification()
    {
        var image = SignedCompanion();
        using (var reader = new PEReader(new MemoryStream(image)))
        {
            // The last metadata byte: hashed, and outside the signature.
            reader.PEHeaders.TryGetDirectoryOffset(reader.PEHeaders.CorHeader.MetadataDirectory, out var metadataOffset);
            var target = metadataOffset + reader.PEHeaders.CorHeader.MetadataDirectory.Size - 1;
            image[target] ^= 0xFF;
        }

        Assert.That(VerifyIndependently(image), Is.False);
#if NETFRAMEWORK
        Assert.That(VerifyWithRuntime(image), Is.False, "mscoree StrongNameSignatureVerificationEx");
#endif
    }

    private static byte[] KeyFileBytes() => File.ReadAllBytes(DistroCompanionStandIn.RepositoryKeyFile());

    private static byte[] With(byte[] blob, int offset, byte value)
    {
        var copy = (byte[])blob.Clone();
        copy[offset] = value;
        return copy;
    }

    private static byte[] WithInt(byte[] blob, int offset, int value)
    {
        var copy = (byte[])blob.Clone();
        BitConverter.GetBytes(value).CopyTo(copy, offset);
        return copy;
    }

    private static byte[] SignedCompanion() =>
        DistroCompanionWriter.Write(
            "NewRelic.OtelDistro.Attr._0123456789ABCDEF_1",
            new[] { new DistroCompanionType("NewRelic.OtelDistro.Attr.NrAttr_0000000000000001", 2, 4), new DistroCompanionType("NewRelic.OtelDistro.Attr.NrAttr_0000000000000002", 0, 5) },
            new DistroCallTargetReference("NewRelic.OtelDistro.Plugin, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null", "NewRelic.OtelDistro.Plugin.DistroCallTarget"),
            "OpenTelemetry.AutoInstrumentation, Version=1.0.0.0, Culture=neutral, PublicKeyToken=c0c5d7ab8fe2b5d4",
            DistroStrongNameSigner.FromEmbeddedKey());

    /// <summary>
    /// Recomputes the strong-name hash the way the .NET Framework runtime checks it (and the C# compiler's signer computes
    /// it): the PE headers through the section table, without their alignment padding, with the PE checksum taken as zero
    /// (it is written after signing) and the certificate table entry included; then every section's raw data, leaving out
    /// the signature itself. Then RSA-verifies the little-endian signature with the compiler-produced public key.
    /// (ECMA-335 II.6.2.1.3 says the checksum and the certificate entry are skipped; S.R.Metadata's ManagedPEBuilder.Sign
    /// hashes them, the checksum as zero, and the runtime check on .NET Framework accepts that.)
    /// </summary>
    private static bool VerifyIndependently(byte[] image)
    {
        using var reader = new PEReader(new MemoryStream(image));
        var headers = reader.PEHeaders;
        Assert.That(headers.TryGetDirectoryOffset(headers.CorHeader.StrongNameSignatureDirectory, out var signatureOffset), Is.True);
        var signatureSize = headers.CorHeader.StrongNameSignatureDirectory.Size;

        var content = (byte[])image.Clone();
        Array.Clear(content, headers.PEHeaderStartOffset + CheckSumOffsetInOptionalHeader, 4);

        var hashed = new List<(int Start, int Length)>
        {
            (0, headers.PEHeaderStartOffset + headers.CoffHeader.SizeOfOptionalHeader + headers.CoffHeader.NumberOfSections * SectionHeaderSize),
        };
        hashed.AddRange(headers.SectionHeaders.Select(s => (s.PointerToRawData, s.SizeOfRawData)));

        using var sha1 = SHA1.Create();
        foreach (var (start, length) in hashed)
        {
            for (var i = start; i < start + length; i++)
            {
                if (i < signatureOffset || i >= signatureOffset + signatureSize)
                {
                    sha1.TransformBlock(content, i, 1, null, 0);
                }
            }
        }

        sha1.TransformFinalBlock(Array.Empty<byte>(), 0, 0);

        var signature = image.Skip(signatureOffset).Take(signatureSize).Reverse().ToArray();
        using var rsa = RSA.Create();
        rsa.ImportParameters(PublicParameters(CompilerPublicKey));
        return rsa.VerifyHash(sha1.Hash, signature, HashAlgorithmName.SHA1, RSASignaturePadding.Pkcs1);
    }

    // PublicKeyBlob (12 bytes) + BLOBHEADER (8) + RSAPUBKEY { magic, bitlen, pubexp } (12) + little-endian modulus.
    private static RSAParameters PublicParameters(byte[] publicKey)
    {
        var bitLength = BitConverter.ToInt32(publicKey, 24);
        var exponent = Enumerable.Reverse(BitConverter.GetBytes(BitConverter.ToUInt32(publicKey, 28))).SkipWhile(b => b == 0).ToArray();
        var modulus = publicKey.Skip(32).Take(bitLength / 8).Reverse().ToArray();
        return new RSAParameters { Modulus = modulus, Exponent = exponent };
    }

#if NETFRAMEWORK
    private static bool VerifyWithRuntime(byte[] image)
    {
        var directory = Path.Combine(Path.GetTempPath(), "DistroStrongNameSignerTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "Companion.dll");
        try
        {
            File.WriteAllBytes(path, image);
            return StrongNameSignatureVerificationEx(path, fForceVerification: true, out _);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [DllImport("mscoree.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool StrongNameSignatureVerificationEx(
        string wszFilePath,
        [MarshalAs(UnmanagedType.U1)] bool fForceVerification,
        [MarshalAs(UnmanagedType.U1)] out bool pfWasVerified);
#endif
}
