using TgJobAdAnalytics.Models.Vectors;
using TgJobAdAnalytics.Services.Messages;
using System.Collections.Concurrent;
using TgJobAdAnalytics.Models.Messages;

namespace TgJobAdAnalytics.Services.Vectors;

/// <summary>
/// Computes MinHash signatures over deterministic shingles using the active model params.
/// </summary>
public sealed class MinHashVectorizer
{
    /// <summary>
    /// Initializes a vectorizer that reuses calculators for matching hash parameters.
    /// </summary>
    public MinHashVectorizer(OptionVectorizationConfig config)
    {
        _vectorizationConfig = config;
    }


    /// <summary>
    /// Generates a MinHash signature and shingle count for the specified text using the current vectorization
    /// configuration.
    /// </summary>
    /// <remarks>The method normalizes the input text and computes its MinHash signature based on the active
    /// vectorization parameters. The shingle count reflects the number of unique text fragments used in the signature
    /// calculation. This method is thread-safe.</remarks>
    /// <param name="text">The input text to be normalized and processed for signature generation. Cannot be null.</param>
    /// <returns>A tuple containing an array of unsigned integers representing the MinHash signature and an integer indicating
    /// the number of shingles generated from the input text.</returns>
    public (uint[] Signature, int ShingleCount) GenerateMinHashSignature(string text)
    {
        var p = _vectorizationConfig.GetActive();
        var normalized = TextNormalizer.NormalizeAdText(text);
        var shingles = GetShingles(normalized, p.ShingleSize);

        var calc = GetCalculator(p);
        var sig = calc.GenerateSignature(shingles);
        return (sig, shingles.Count);
    }


    private MinHashCalculator GetCalculator(VectorizationModelParams parameters)
        => _calculators.GetOrAdd((parameters.HashFunctionCount, parameters.MinHashSeed, parameters.VocabularySize),
            static key => new MinHashCalculator(
                vectorizationOptions: new VectorizationOptions { HashFunctionCount = key.HashCount, MinHashSeed = key.Seed },
                vocabularySize: key.VocabularySize));


    private static HashSet<string> GetShingles(string text, int size)
    {
        if (size <= 0 || text.Length < size)
        {
            return [];
        }

        var set = new HashSet<string>(StringComparer.Ordinal);
        var lookup = set.GetAlternateLookup<ReadOnlySpan<char>>();
        for (int i = 0; i <= text.Length - size; i++)
            lookup.Add(text.AsSpan(i, size));

        return set;
    }


    private readonly OptionVectorizationConfig _vectorizationConfig;
    private readonly ConcurrentDictionary<(int HashCount, int Seed, int VocabularySize), MinHashCalculator> _calculators = new();
}
