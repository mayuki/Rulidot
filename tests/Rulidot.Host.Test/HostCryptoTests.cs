using System.Security.Cryptography;
using System.Text;

namespace Rulidot.Host.Test;

/// <summary>The random bytes and the SHA-256 a start uses without OpenSSL (<see cref="HostRandom"/>, <see cref="ManagedSha256"/>).</summary>
public class HostCryptoTests
{
    [Theory]
    [InlineData("", "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855")]
    [InlineData("abc", "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad")]
    [InlineData("abcdbcdecdefdefgefghfghighijhijkijkljklmklmnlmnomnopnopq", "248d6a61d20638b8e5c026930c3e6039a33ce45964ff2167f6ecedd419db06c1")]
    public void ManagedSha256GivesTheStandardsDigests(string text, string expected)
        => Assert.Equal(expected, Convert.ToHexStringLower(ManagedSha256.HashData(Encoding.ASCII.GetBytes(text))));

    [Fact]
    public void ManagedSha256GivesThePlatformsDigestsAtEveryLengthAroundItsBlocks()
    {
        var random = new Random(1);
        var data = new byte[64 * 5 + 1];
        random.NextBytes(data);
        // Every length up to five blocks: the padding in the last block, in a block of its own, and in between
        for (int length = 0; length <= data.Length; length++)
            Assert.Equal(SHA256.HashData(data.AsSpan(0, length)), ManagedSha256.HashData(data.AsSpan(0, length)));

        var large = new byte[28 * 1024 + 13];
        random.NextBytes(large);
        Assert.Equal(SHA256.HashData(large), ManagedSha256.HashData(large));
    }

    [Fact]
    public void ManagedSha256WritesTheDigestToTheStartOfTheDestination()
    {
        var destination = new byte[40];
        destination.AsSpan().Fill(0xee);
        ManagedSha256.HashData("abc"u8, destination);
        Assert.Equal(SHA256.HashData("abc"u8), destination[..32]);
        Assert.All(destination[32..], b => Assert.Equal(0xee, b));
        Assert.Throws<ArgumentOutOfRangeException>(() => ManagedSha256.HashData("abc"u8, new byte[31]));
    }

    [Fact]
    public void HostRandomFillsEveryByte()
    {
        // A few bytes, and more than one read of the device may give
        foreach (int length in new[] { 1, 4, 32, 300, 70_000 })
        {
            var first = HostRandom.GetBytes(length);
            var second = HostRandom.GetBytes(length);
            Assert.Equal(length, first.Length);
            if (length >= 4) Assert.NotEqual(first, second);
            if (length >= 300)
            {
                // No part left as it was (zeros): one byte in 256 is zero, not one in 16
                Assert.True(first.Count(b => b == 0) < length / 16, "too many zero bytes");
            }
        }
        HostRandom.Fill([]);
    }
}
