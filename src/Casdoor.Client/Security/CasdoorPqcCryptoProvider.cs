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

using Microsoft.IdentityModel.Tokens;

namespace Casdoor.Client;

/// <summary>
///     Lets Microsoft.IdentityModel verify ML-DSA and composite ML-DSA signatures with a CasdoorPqcSecurityKey.
///     A key only verifies tokens whose alg is the key's own algorithm.
/// </summary>
internal sealed class CasdoorPqcCryptoProvider : ICryptoProvider
{
    public static readonly CasdoorPqcCryptoProvider Instance = new();

    public bool IsSupportedAlgorithm(string algorithm, params object[] args)
    {
        if (args.Length == 0 || args[0] is not CasdoorPqcSecurityKey key || key.Algorithm != algorithm)
        {
            return false;
        }
        // Only verification is supported
        return args.Length < 2 || args[1] is not true;
    }

    public object Create(string algorithm, params object[] args)
    {
        if (!IsSupportedAlgorithm(algorithm, args))
        {
            throw new NotSupportedException($"The algorithm {algorithm} is not supported by this key.");
        }
        return new CasdoorPqcSignatureProvider((CasdoorPqcSecurityKey)args[0], algorithm);
    }

    public void Release(object cryptoInstance)
    {
        if (cryptoInstance is IDisposable disposable)
        {
            disposable.Dispose();
        }
    }
}

internal sealed class CasdoorPqcSignatureProvider : SignatureProvider
{
    private readonly CasdoorPqcSecurityKey _key;

    public CasdoorPqcSignatureProvider(CasdoorPqcSecurityKey key, string algorithm) : base(key, algorithm)
    {
        _key = key;
    }

    public override byte[] Sign(byte[] input) =>
        throw new NotSupportedException("Casdoor post-quantum keys can only verify signatures.");

    public override bool Verify(byte[] input, byte[] signature) => _key.Verify(input, signature);

    public override bool Verify(byte[] input, int inputOffset, int inputLength, byte[] signature,
        int signatureOffset, int signatureLength)
    {
        var inputBytes = new byte[inputLength];
        Buffer.BlockCopy(input, inputOffset, inputBytes, 0, inputLength);
        var signatureBytes = new byte[signatureLength];
        Buffer.BlockCopy(signature, signatureOffset, signatureBytes, 0, signatureLength);
        return _key.Verify(inputBytes, signatureBytes);
    }

    protected override void Dispose(bool disposing)
    {
    }
}
