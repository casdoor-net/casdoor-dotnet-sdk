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
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Casdoor.Client.UnitTests.TokenTests;

// The vectors are tokens of a throwaway local Casdoor signed with each post-quantum algorithm (valid until 2036)
public class PqcTokenTest
{
    private static readonly JsonElement Vectors =
        JsonDocument.Parse(File.ReadAllText(Path.Combine("Examples", "PqcVectors.json"))).RootElement;

    private static readonly string Issuer = Vectors.GetProperty("issuer").GetString()!;

    public static IEnumerable<object[]> Algorithms() =>
        Vectors.GetProperty("vectors").EnumerateArray().Select(v => new object[] { v.GetProperty("alg").GetString()! });

    private static JsonElement GetVector(string alg) =>
        Vectors.GetProperty("vectors").EnumerateArray().First(v => v.GetProperty("alg").GetString() == alg);

    private static string Get(JsonElement element, string name) => element.GetProperty(name).GetString()!;

    private static CasdoorOptions CreateOptions(string clientId, string certificate)
    {
        var certFile = Path.GetTempFileName();
        File.WriteAllText(certFile, certificate);
        return new CasdoorOptions
        {
            Endpoint = Issuer,
            ClientId = clientId,
            OrganizationName = "built-in",
            ApplicationName = "app-built-in",
            ApplicationType = "webapi",
            Protocols = new CasdoorProtocolsOptions
            {
                AutoDiscovery = false,
                JwtCert = new[] { new CasdoorJwtCertOptions { FilePath = certFile } },
                TokenValidationParameters = new TokenValidationParameters
                {
                    ValidIssuer = Issuer,
                    ValidAudience = clientId,
                    ValidateIssuerSigningKey = true,
                },
            },
        };
    }

    private static CasdoorClient CreateClient(string clientId, string certificate) =>
        new(new HttpClient(), CreateOptions(clientId, certificate));

    [Theory]
    [MemberData(nameof(Algorithms))]
    public async Task TestVerifyPqcToken(string alg)
    {
        var vector = GetVector(alg);
        var clientId = Get(vector, "clientId");
        var options = CreateOptions(clientId, Get(vector, "certificate"));
        var client = new CasdoorClient(new HttpClient(), options);

        var key = Assert.IsType<CasdoorPqcSecurityKey>(Assert.Single(options.Protocols.TokenValidationParameters!.IssuerSigningKeys));
        Assert.Equal(alg, key.Algorithm);

        foreach (var tokenName in new[] { "accessToken", "idToken" })
        {
            var token = Get(vector, tokenName);
            var user = client.ParseJwtToken(token);
            Assert.NotNull(user);
            Assert.Equal("admin", user!.Name);

            var result = await new JsonWebTokenHandler().ValidateTokenAsync(token, options);
            Assert.True(result.IsValid, $"{alg} {tokenName}: {result.Exception}");
        }

        Assert.ThrowsAny<Exception>(() => client.ParseJwtToken(Get(vector, "tampered")));
        var tamperedResult = await new JsonWebTokenHandler().ValidateTokenAsync(Get(vector, "tampered"), options);
        Assert.False(tamperedResult.IsValid);
    }

    [Theory]
    [MemberData(nameof(Algorithms))]
    public async Task TestVerifyPqcTokenWithJsonWebKey(string alg)
    {
        var vector = GetVector(alg);
        var key = CasdoorPqcSecurityKey.FromJsonWebKey(new JsonWebKey(vector.GetProperty("jwk").GetRawText()));
        Assert.Equal(alg, key.Algorithm);
        Assert.Equal(Get(vector.GetProperty("jwk"), "pub"), key.ToJsonWebKey().AdditionalData["pub"]);

        var parameters = new TokenValidationParameters
        {
            ValidIssuer = Issuer, ValidAudience = Get(vector, "clientId"), IssuerSigningKey = key,
        };
        var handler = new JsonWebTokenHandler();
        Assert.True((await handler.ValidateTokenAsync(Get(vector, "accessToken"), parameters)).IsValid);
        Assert.True((await handler.ValidateTokenAsync(Get(vector, "idToken"), parameters)).IsValid);
        Assert.False((await handler.ValidateTokenAsync(Get(vector, "tampered"), parameters)).IsValid);
    }

    [Theory]
    [InlineData("ML-DSA-44", "otherMlDsa44Certificate")]
    [InlineData("ML-DSA-65-ES256", "otherMlDsa65Es256Certificate")]
    public void TestRefusePqcTokenWithOtherCertificate(string alg, string otherCertificate)
    {
        var vector = GetVector(alg);
        var client = CreateClient(Get(vector, "clientId"), Get(Vectors, otherCertificate));
        Assert.ThrowsAny<Exception>(() => client.ParseJwtToken(Get(vector, "accessToken")));
        Assert.ThrowsAny<Exception>(() => client.ParseJwtToken(Get(vector, "idToken")));
    }

    [Theory]
    [MemberData(nameof(Algorithms))]
    public void TestRefusePqcTokenWithChangedSignature(string alg)
    {
        // Changing the first byte breaks the ML-DSA signature, the last byte breaks the traditional one of a composite
        var vector = GetVector(alg);
        var client = CreateClient(Get(vector, "clientId"), Get(vector, "certificate"));
        var parts = Get(vector, "accessToken").Split('.');
        var signature = Base64UrlEncoder.DecodeBytes(parts[2]);
        foreach (var index in new[] { 0, signature.Length - 1 })
        {
            var changed = (byte[])signature.Clone();
            changed[index] ^= 0x01;
            var token = $"{parts[0]}.{parts[1]}.{Base64UrlEncoder.Encode(changed)}";
            Assert.ThrowsAny<Exception>(() => client.ParseJwtToken(token));
        }
    }

    [Fact]
    public void TestRefusePqcTokenWithOtherAlgorithm()
    {
        // A token must be verified with a key of its own algorithm
        var vector = GetVector("ML-DSA-65-ES256");
        var client = CreateClient(Get(vector, "clientId"), Get(GetVector("ML-DSA-65"), "certificate"));
        Assert.ThrowsAny<Exception>(() => client.ParseJwtToken(Get(vector, "accessToken")));
    }

    [Fact]
    public void TestVerifyRsaTokenStillWorks()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=cert-built-in", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Issuer,
            Audience = "rsa-client",
            Claims = new Dictionary<string, object> { ["name"] = "admin" },
            SigningCredentials = new SigningCredentials(new RsaSecurityKey(rsa), SecurityAlgorithms.RsaSha256),
        });

        var client = CreateClient("rsa-client", certificate.ExportCertificatePem());
        Assert.Equal("admin", client.ParseJwtToken(token)!.Name);
    }
}
