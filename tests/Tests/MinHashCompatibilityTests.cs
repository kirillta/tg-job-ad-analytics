using Microsoft.Extensions.Options;
using TgJobAdAnalytics.Models.Messages;
using TgJobAdAnalytics.Models.Vectors;
using TgJobAdAnalytics.Services.Vectors;

namespace Tests;

public class MinHashCompatibilityTests
{
    [Theory]
    [InlineData(0, "")]
    [InlineData(1, "aaaaabaaaaabaaaaab")]
    [InlineData(2, "Senior Backend Engineer in Berlin")]
    [InlineData(3, "Вакансия разработчика C# — España 🚀")]
    [InlineData(4, "abc\ud800def\udc00ghi🚀jkl")]
    [InlineData(5, "a")]
    public void MatchesStoredSignatures(int id, string text)
    {
        var config = new OptionVectorizationConfig(Options.Create(new VectorizationOptions
        {
            HashFunctionCount = 10,
            LshBandCount = 2,
            ShingleSize = 5,
            MinHashSeed = 1234,
            VocabularySize = 1000000,
            CurrentVersion = 1
        }));
        var vectorizer = new MinHashVectorizer(config);
        var (signature, count) = vectorizer.GenerateMinHashSignature(text);
        var expectedCounts = new[] { 0, 6, 29, 32, 16, 0 };
        var expectedHashes = new[]
        {
            "6ecd0f0bd7cf53c56d2129820911a26f815949eee418ca46b4f3d7a80cd969a7",
            "adfe19796048b35ed5c37152658b92f5dec2bb43ace8db48ed04037ffd534cee",
            "b28f0ba42314c18060b4b31ed24d3e275dc7316f27dbd9fdab1a870fe0d0a627",
            "32589174db710b708e615414a588c6f7468d2623e442db93cece515e1b1bc35d",
            "c219ead37d78d2c854e77dabcffbdb899a50d51e95570e88c9a2ac3471749c62",
            "6ecd0f0bd7cf53c56d2129820911a26f815949eee418ca46b4f3d7a80cd969a7"
        };
        Assert.Equal(expectedCounts[id], count);
        Assert.Equal(expectedHashes[id], SignatureSerializer.Sha256Hex(SignatureSerializer.ToBytes(signature)));

        Parallel.For(0, 20, _ =>
        {
            var concurrent = vectorizer.GenerateMinHashSignature(text);
            Assert.Equal(signature, concurrent.Signature);
            Assert.Equal(count, concurrent.ShingleCount);
            Assert.NotSame(signature, concurrent.Signature);
        });
    }


    [Fact]
    public void ChangedHashParametersUseMatchingCalculator()
    {
        var options = new VectorizationOptions { HashFunctionCount = 10, LshBandCount = 2, MinHashSeed = 1234 };
        var config = new OptionVectorizationConfig(Options.Create(options));
        var vectorizer = new MinHashVectorizer(config);
        var original = vectorizer.GenerateMinHashSignature("Senior Backend Engineer in Berlin");
        options.HashFunctionCount = 20;
        options.MinHashSeed = 5678;
        options.VocabularySize = 100000;
        var changed = vectorizer.GenerateMinHashSignature("Senior Backend Engineer in Berlin");
        var expected = new MinHashVectorizer(config).GenerateMinHashSignature("Senior Backend Engineer in Berlin");
        Assert.Equal(20, changed.Signature.Length);
        Assert.Equal(expected.Signature, changed.Signature);
        Assert.NotEqual(original.Signature, changed.Signature);
    }
}
