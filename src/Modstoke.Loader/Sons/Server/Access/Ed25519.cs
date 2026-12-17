// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Numerics;
using System.Security.Cryptography;

namespace Modstoke.Sons
{
    /// <summary>Ed25519 signature checks (RFC 8032, section 5.1.7), which .NET has no API for.</summary>
    /// <remarks>Only for public data such as the network ban list: it takes no care to run in constant time, and one
    /// check costs a few milliseconds, so it belongs off the game thread.</remarks>
    internal static class Ed25519
    {
        private static readonly BigInteger P = BigInteger.Pow(2, 255) - 19;
        private static readonly BigInteger L = BigInteger.Pow(2, 252) + BigInteger.Parse("27742317777372353535851937790883648493");
        private static readonly BigInteger D = Mod(-121665 * Inverse(121666));
        private static readonly BigInteger RootOfMinusOne = BigInteger.ModPow(2, (P - 1) / 4, P);
        private static readonly Point Base = BasePoint();

        // Extended coordinates: x = X/Z, y = Y/Z, xy = T/Z.
        private readonly record struct Point(BigInteger X, BigInteger Y, BigInteger Z, BigInteger T);

        internal static bool Verify(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature)
        {
            if (publicKey.Length != 32 || signature.Length != 64) return false;
            var s = Number(signature[32..]);
            if (s >= L || !TryDecode(publicKey, out var a) || !TryDecode(signature[..32], out var r)) return false;

            var hashed = new byte[64 + message.Length];
            signature[..32].CopyTo(hashed);
            publicKey.CopyTo(hashed.AsSpan(32));
            message.CopyTo(hashed.AsSpan(64));
            var k = Number(SHA512.HashData(hashed)) % L;

            // The cofactorless check, as OpenSSL makes it: [S]B = R + [k]A.
            var left = Multiply(Base, s);
            var right = Add(r, Multiply(a, k));
            return Mod(left.X * right.Z - right.X * left.Z) == 0 && Mod(left.Y * right.Z - right.Y * left.Z) == 0;
        }

        private static bool TryDecode(ReadOnlySpan<byte> encoded, out Point point)
        {
            point = default;
            Span<byte> bytes = stackalloc byte[32];
            encoded.CopyTo(bytes);
            var sign = bytes[31] >> 7;
            bytes[31] &= 0x7f;
            var y = Number(bytes);
            if (y >= P || !TryRecoverX(y, sign, out var x)) return false;
            point = new Point(x, y, 1, Mod(x * y));
            return true;
        }

        private static bool TryRecoverX(BigInteger y, int sign, out BigInteger x)
        {
            var u = Mod(y * y - 1);
            var v = Mod(D * y * y + 1);
            var v3 = Mod(v * v * v);
            x = Mod(u * v3 * BigInteger.ModPow(Mod(u * v3 * v3 * v), (P - 5) / 8, P));
            var check = Mod(v * x * x);
            if (check != u)
            {
                if (check != Mod(-u)) return false;
                x = Mod(x * RootOfMinusOne);
            }
            if (x.IsZero && sign == 1) return false;
            if ((int)(x % 2) != sign) x = P - x;
            return true;
        }

        private static Point Add(Point a, Point b)
        {
            var aa = Mod((a.Y - a.X) * (b.Y - b.X));
            var bb = Mod((a.Y + a.X) * (b.Y + b.X));
            var cc = Mod(2 * D * a.T * b.T);
            var dd = Mod(2 * a.Z * b.Z);
            var e = bb - aa;
            var f = dd - cc;
            var g = dd + cc;
            var h = bb + aa;
            return new Point(Mod(e * f), Mod(g * h), Mod(f * g), Mod(e * h));
        }

        private static Point Multiply(Point point, BigInteger scalar)
        {
            var sum = new Point(0, 1, 1, 0);
            for (; !scalar.IsZero; scalar >>= 1)
            {
                if (!scalar.IsEven) sum = Add(sum, point);
                point = Add(point, point);
            }
            return sum;
        }

        private static Point BasePoint()
        {
            var y = Mod(4 * Inverse(5));
            TryRecoverX(y, 0, out var x);
            return new Point(x, y, 1, Mod(x * y));
        }

        private static BigInteger Number(ReadOnlySpan<byte> littleEndian) => new(littleEndian, isUnsigned: true);

        private static BigInteger Inverse(BigInteger value) => BigInteger.ModPow(value, P - 2, P);

        private static BigInteger Mod(BigInteger value)
        {
            var rest = value % P;
            return rest.Sign < 0 ? rest + P : rest;
        }
    }
}
