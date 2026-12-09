// Copyright 2026 The Casdoor Authors. All Rights Reserved.
//
// Licensed under the Apache License, Version 2.0 (the "License");
// you may not use this file except in compliance with the License.
// You may obtain a copy of the License at
//
//     http://www.apache.org/licenses/LICENSE-2.0
//
// Unless required by applicable law or agreed to in writing, software
// distributed under the License is distributed on an "AS IS" BASIS,
// WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
// See the License for the specific language governing permissions and
// limitations under the License.

using System.Security.Cryptography;
using System.Text;
using Microsoft.IdentityModel.Tokens;
using Org.BouncyCastle.Asn1;
using Org.BouncyCastle.Asn1.X509;
using Org.BouncyCastle.Asn1.X9;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.Utilities.IO.Pem;

namespace Casdoor.Client;

/// <summary>
///     The public key of a Casdoor certificate that signs tokens with ML-DSA (RFC 9964) or composite ML-DSA
///     (draft-ietf-jose-pq-composite-sigs): ML-DSA-44, ML-DSA-65, ML-DSA-87, ML-DSA-44-ES256, ML-DSA-65-ES256,
///     ML-DSA-65-ES384, ML-DSA-87-ES384 and ML-DSA-44-Ed25519.
///     It can be used in TokenValidationParameters.IssuerSigningKeys like any other SecurityKey.
/// </summary>
public sealed class CasdoorPqcSecurityKey : SecurityKey
{
    private const string CompositePrefix = "CompositeAlgorithmSignatures2025";

    private sealed class MlDsaLevel
    {
        public MlDsaLevel(MLDsaParameters parameters, int publicKeySize, int signatureSize)
        {
            Parameters = parameters;
            PublicKeySize = publicKeySize;
            SignatureSize = signatureSize;
        }

        public MLDsaParameters Parameters { get; }
        public int PublicKeySize { get; }
        public int SignatureSize { get; }
    }

    private enum Traditional
    {
        None,
        P256,
        P384,
        Ed25519,
    }

    private sealed class AlgorithmInfo
    {
        public AlgorithmInfo(string name, string oid, MlDsaLevel mlDsa, Traditional traditional = Traditional.None,
            string? preHash = null, string? label = null)
        {
            Name = name;
            Oid = oid;
            MlDsa = mlDsa;
            Traditional = traditional;
            PreHash = preHash;
            Label = label;
        }

        public string Name { get; }
        public string Oid { get; }
        public MlDsaLevel MlDsa { get; }
        public Traditional Traditional { get; }
        public string? PreHash { get; }
        public string? Label { get; }

        public int TraditionalPublicKeySize => Traditional switch
        {
            Traditional.P256 => 65,
            Traditional.P384 => 97,
            Traditional.Ed25519 => 32,
            _ => 0,
        };
    }

    private static readonly MlDsaLevel MlDsa44 = new(MLDsaParameters.ml_dsa_44, 1312, 2420);
    private static readonly MlDsaLevel MlDsa65 = new(MLDsaParameters.ml_dsa_65, 1952, 3309);
    private static readonly MlDsaLevel MlDsa87 = new(MLDsaParameters.ml_dsa_87, 2592, 4627);

    private static readonly AlgorithmInfo[] Algorithms =
    {
        new("ML-DSA-44", "2.16.840.1.101.3.4.3.17", MlDsa44),
        new("ML-DSA-65", "2.16.840.1.101.3.4.3.18", MlDsa65),
        new("ML-DSA-87", "2.16.840.1.101.3.4.3.19", MlDsa87),
        new("ML-DSA-44-ES256", "1.3.6.1.5.5.7.6.40", MlDsa44, Traditional.P256, "SHA-256",
            "COMPSIG-MLDSA44-ECDSA-P256-SHA256"),
        new("ML-DSA-65-ES256", "1.3.6.1.5.5.7.6.45", MlDsa65, Traditional.P256, "SHA-512",
            "COMPSIG-MLDSA65-ECDSA-P256-SHA512"),
        new("ML-DSA-65-ES384", "1.3.6.1.5.5.7.6.46", MlDsa65, Traditional.P384, "SHA-512",
            "COMPSIG-MLDSA65-ECDSA-P384-SHA512"),
        new("ML-DSA-87-ES384", "1.3.6.1.5.5.7.6.49", MlDsa87, Traditional.P384, "SHA-512",
            "COMPSIG-MLDSA87-ECDSA-P384-SHA512"),
        new("ML-DSA-44-Ed25519", "1.3.6.1.5.5.7.6.39", MlDsa44, Traditional.Ed25519, "SHA-512",
            "COMPSIG-MLDSA44-Ed25519-SHA512"),
    };

    private readonly AlgorithmInfo _info;
    private readonly byte[] _publicKey;
    private readonly MLDsaPublicKeyParameters _mlDsaPublicKey;
    private readonly AsymmetricKeyParameter? _traditionalPublicKey;

    private CasdoorPqcSecurityKey(AlgorithmInfo info, byte[] publicKey)
    {
        var expectedSize = info.MlDsa.PublicKeySize + info.TraditionalPublicKeySize;
        if (publicKey.Length != expectedSize)
        {
            throw new ArgumentException($"The {info.Name} public key must be {expectedSize} bytes, got {publicKey.Length}.");
        }

        _info = info;
        _publicKey = publicKey;
        _mlDsaPublicKey = MLDsaPublicKeyParameters.FromEncoding(info.MlDsa.Parameters,
            Slice(publicKey, 0, info.MlDsa.PublicKeySize));

        var traditional = Slice(publicKey, info.MlDsa.PublicKeySize, info.TraditionalPublicKeySize);
        switch (info.Traditional)
        {
            case Traditional.P256:
            case Traditional.P384:
                if (traditional[0] != 0x04)
                {
                    throw new ArgumentException("The EC public key of a composite key must be an uncompressed point.");
                }
                var curve = ECNamedCurveTable.GetByName(info.Traditional == Traditional.P256 ? "P-256" : "P-384");
                var domain = new ECDomainParameters(curve);
                _traditionalPublicKey = new ECPublicKeyParameters(curve.Curve.DecodePoint(traditional), domain);
                break;
            case Traditional.Ed25519:
                _traditionalPublicKey = new Ed25519PublicKeyParameters(traditional, 0);
                break;
        }

        CryptoProviderFactory = new CryptoProviderFactory { CustomCryptoProvider = CasdoorPqcCryptoProvider.Instance };
    }

    /// <summary>
    ///     The JWS algorithm of this key, e.g. "ML-DSA-65" or "ML-DSA-65-ES256". Only tokens with this alg are verified.
    /// </summary>
    public string Algorithm => _info.Name;

    /// <summary>
    ///     The raw public key: the ML-DSA public key, followed by the traditional public key for composite algorithms.
    ///     This is the "pub" of the AKP JWK.
    /// </summary>
    public byte[] PublicKey => (byte[])_publicKey.Clone();

    public override int KeySize => _publicKey.Length * 8;

    public static bool IsPostQuantumAlgorithm(string? algorithm) => FindByName(algorithm) is not null;

    /// <summary>
    ///     Creates the key from a PEM or DER X.509 certificate, e.g. the certificate of a Casdoor application.
    /// </summary>
    public static CasdoorPqcSecurityKey FromCertificate(string certificate) =>
        FromCertificate(Encoding.ASCII.GetBytes(certificate));

    /// <inheritdoc cref="FromCertificate(string)" />
    public static CasdoorPqcSecurityKey FromCertificate(byte[] certificate)
    {
        var spki = ReadSubjectPublicKeyInfo(certificate);
        var oid = spki.Algorithm.Algorithm.Id;
        var info = Algorithms.FirstOrDefault(a => a.Oid == oid)
                   ?? throw new NotSupportedException($"The certificate's public key algorithm {oid} is not ML-DSA or composite ML-DSA.");
        return new CasdoorPqcSecurityKey(info, spki.PublicKey.GetOctets());
    }

    /// <summary>
    ///     Returns the key of a certificate file when the certificate holds an ML-DSA or composite ML-DSA key,
    ///     returns false for any other file (RSA or EC certificates, PFX files, ...).
    /// </summary>
    public static bool TryLoadCertificateFile(string filePath, out CasdoorPqcSecurityKey? key)
    {
        key = null;
        SubjectPublicKeyInfo spki;
        try
        {
            spki = ReadSubjectPublicKeyInfo(File.ReadAllBytes(filePath));
        }
        catch (Exception)
        {
            return false;
        }

        var oid = spki.Algorithm.Algorithm.Id;
        var info = Algorithms.FirstOrDefault(a => a.Oid == oid);
        if (info is null)
        {
            return false;
        }

        key = new CasdoorPqcSecurityKey(info, spki.PublicKey.GetOctets());
        return true;
    }

    /// <summary>
    ///     Creates the key from an AKP JSON Web Key published in Casdoor's JWKS.
    /// </summary>
    public static CasdoorPqcSecurityKey FromJsonWebKey(JsonWebKey jsonWebKey)
    {
        if (jsonWebKey.Kty != "AKP")
        {
            throw new ArgumentException($"The JWK type must be AKP, got {jsonWebKey.Kty}.");
        }
        var info = FindByName(jsonWebKey.Alg)
                   ?? throw new NotSupportedException($"The JWK algorithm {jsonWebKey.Alg} is not supported.");
        if (!jsonWebKey.AdditionalData.TryGetValue("pub", out var pub) || pub is not string pubString)
        {
            throw new ArgumentException("The AKP JWK has no \"pub\".");
        }
        return new CasdoorPqcSecurityKey(info, Base64UrlEncoder.DecodeBytes(pubString)) { KeyId = jsonWebKey.Kid };
    }

    /// <summary>
    ///     Converts the key to the AKP JSON Web Key that Casdoor publishes for it.
    /// </summary>
    public JsonWebKey ToJsonWebKey()
    {
        var jsonWebKey = new JsonWebKey
        {
            Kty = "AKP",
            Alg = _info.Name,
            Kid = KeyId,
            Use = "sig",
        };
        jsonWebKey.AdditionalData["pub"] = Base64UrlEncoder.Encode(_publicKey);
        return jsonWebKey;
    }

    /// <summary>
    ///     Verifies a JWS signature over the signing input (the ASCII bytes of "header.payload").
    /// </summary>
    public bool Verify(byte[] signingInput, byte[] signature)
    {
        try
        {
            if (_info.Traditional == Traditional.None)
            {
                return VerifyMlDsa(signingInput, signature, Array.Empty<byte>());
            }

            var mlDsaSize = _info.MlDsa.SignatureSize;
            if (signature.Length <= mlDsaSize)
            {
                return false;
            }
            var mlDsaSignature = Slice(signature, 0, mlDsaSize);
            var traditionalSignature = Slice(signature, mlDsaSize, signature.Length - mlDsaSize);

            // M' = Prefix || Label || len(ctx) = 0 || PH(M)
            var label = Encoding.ASCII.GetBytes(_info.Label!);
            var message = Concat(Encoding.ASCII.GetBytes(CompositePrefix), label, new byte[] { 0 },
                Hash(_info.PreHash!, signingInput));

            var mlDsaValid = VerifyMlDsa(message, mlDsaSignature, label);
            var traditionalValid = VerifyTraditional(message, traditionalSignature);
            return mlDsaValid && traditionalValid;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private bool VerifyMlDsa(byte[] message, byte[] signature, byte[] context)
    {
        if (signature.Length != _info.MlDsa.SignatureSize)
        {
            return false;
        }
        var signer = new MLDsaSigner(_info.MlDsa.Parameters, true);
        signer.Init(false, new ParametersWithContext(_mlDsaPublicKey, context));
        signer.BlockUpdate(message, 0, message.Length);
        return signer.VerifySignature(signature);
    }

    private bool VerifyTraditional(byte[] message, byte[] signature)
    {
        ISigner signer = _info.Traditional switch
        {
            Traditional.P256 => SignerUtilities.GetSigner("SHA-256withECDSA"),
            Traditional.P384 => SignerUtilities.GetSigner("SHA-384withECDSA"),
            Traditional.Ed25519 => new Ed25519Signer(),
            _ => throw new InvalidOperationException(),
        };
        if (_info.Traditional == Traditional.Ed25519 && signature.Length != 64)
        {
            return false;
        }
        signer.Init(false, _traditionalPublicKey);
        signer.BlockUpdate(message, 0, message.Length);
        return signer.VerifySignature(signature);
    }

    private static AlgorithmInfo? FindByName(string? algorithm) =>
        Algorithms.FirstOrDefault(a => a.Name == algorithm);

    private static SubjectPublicKeyInfo ReadSubjectPublicKeyInfo(byte[] certificate)
    {
        var der = certificate;
        var text = Encoding.ASCII.GetString(certificate);
        if (text.Contains("-----BEGIN"))
        {
            using var reader = new PemReader(new StringReader(text));
            var pem = reader.ReadPemObject() ?? throw new ArgumentException("The certificate PEM is empty.");
            der = pem.Content;
        }
        return X509CertificateStructure.GetInstance(Asn1Object.FromByteArray(der)).SubjectPublicKeyInfo;
    }

    private static byte[] Hash(string algorithm, byte[] data)
    {
        using HashAlgorithm hash = algorithm switch
        {
            "SHA-256" => SHA256.Create(),
            "SHA-512" => SHA512.Create(),
            _ => throw new NotSupportedException(algorithm),
        };
        return hash.ComputeHash(data);
    }

    private static byte[] Slice(byte[] source, int offset, int count)
    {
        var result = new byte[count];
        Buffer.BlockCopy(source, offset, result, 0, count);
        return result;
    }

    private static byte[] Concat(params byte[][] parts)
    {
        var result = new byte[parts.Sum(p => p.Length)];
        var offset = 0;
        foreach (var part in parts)
        {
            Buffer.BlockCopy(part, 0, result, offset, part.Length);
            offset += part.Length;
        }
        return result;
    }
}
