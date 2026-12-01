using System.Diagnostics;
using System.Text;
using System.Buffers;
using TgJobAdAnalytics.Models.Messages;

namespace TgJobAdAnalytics.Services.Messages;

/// <summary>
/// Computes MinHash signatures for sets of shingles (n-grams) enabling fast Jaccard similarity approximation
/// and downstream locality sensitive hashing (LSH) for near-duplicate detection of job advertisement messages.
/// </summary>
public sealed class MinHashCalculator
{
    /// <summary>
    /// Initializes a new instance of the <see cref="MinHashCalculator"/> generating the configured family of hash functions.
    /// </summary>
    /// <param name="vectorizationOptions">Vectorization options providing hash function count and seed.</param>
    /// <param name="vocabularySize">Size of the token universe (affects bit-width of produced hash values).</param>
    public MinHashCalculator(VectorizationOptions vectorizationOptions, int vocabularySize)
    {
        Debug.Assert(vectorizationOptions.HashFunctionCount > 0, "Hash function count must be positive");
        Debug.Assert(vocabularySize > 0, "Vocabulary size must be positive");

        var universeBitSize = BitsForUniverse(vocabularySize);
        _hashFunctions = GenerateHashFunctions(vectorizationOptions.HashFunctionCount, universeBitSize, vectorizationOptions.MinHashSeed);
    }


    /// <summary>
    /// Generates a MinHash signature for the supplied set of shingles.
    /// </summary>
    /// <param name="shingles">Distinct set of textual shingles (n-grams) representing a document.</param>
    /// <returns>A new array of hash minima across hash functions, owned by the caller.</returns>
    public uint[] GenerateSignature(HashSet<string> shingles)
    {
        var signature = new uint[HashFunctionCount];
        Array.Fill(signature, uint.MaxValue);

        foreach (string shingle in shingles)
        {
            var shingleHash = StableHash32(shingle);
            for (int i = 0; i < HashFunctionCount; i++)
            {
                var hashValue = _hashFunctions[i](shingleHash);
                if (hashValue < signature[i])
                    signature[i] = hashValue;
            }
        }

        return signature;
    }


    /// <summary>
    /// Gets the number of hash functions used to compute the MinHash signature.
    /// </summary>
    public int HashFunctionCount 
        => _hashFunctions.Count;


    private static int BitsForUniverse(int universeSize)
        => (int)Math.Truncate(Math.Log(universeSize, 2.0)) + 1;


    private static List<Func<int, uint>> GenerateHashFunctions(int numHashFunctions, int universeBitSize, int seed)
    {
        var hashFunctions = new List<Func<int, uint>>(numHashFunctions);
        var rand = new Random(seed);

        for (int i = 0; i < numHashFunctions; i++)
        {
            uint a = 0;
            while (a % 2 == 0 || a <= 0)
                a = (uint)rand.Next();

            var bMax = 1 << 32 - universeBitSize;
            uint b = 0;
            while (b <= 0)
                b = (uint)rand.Next(bMax);

            hashFunctions.Add(x => ComputeFnv1aHash(x, a, b, universeBitSize));
        }

        return hashFunctions;
    }


    private static uint ComputeFnv1aHash(int value, uint a, uint b, int universeBitSize)
    {
        uint hash = FNV_OFFSET;
        hash ^= (uint)value;
        hash *= FNV_PRIME;
        hash ^= a;
        hash *= FNV_PRIME;
        hash ^= b;

        return hash >> 32 - universeBitSize;
    }


    private static int StableHash32(string value)
    {
        var capacity = Encoding.UTF8.GetMaxByteCount(value.Length);
        byte[]? rented = null;
        Span<byte> bytes = stackalloc byte[256];
        if (capacity > bytes.Length)
        {
            rented = ArrayPool<byte>.Shared.Rent(capacity);
            bytes = rented;
        }

        try
        {
            var count = Encoding.UTF8.GetBytes(value.AsSpan(), bytes);
            return HashBytes(bytes[..count]);
        }
        finally
        {
            if (rented is not null)
                ArrayPool<byte>.Shared.Return(rented);
        }
    }


    private static int HashBytes(ReadOnlySpan<byte> bytes)
    {
        uint hash = FNV_OFFSET;
        foreach (var value in bytes)
        {
            hash ^= value;
            hash *= FNV_PRIME;
        }

        return unchecked((int)hash);
    }


    private const uint FNV_OFFSET = 2166136261;
    private const uint FNV_PRIME = 16777619;

    private readonly List<Func<int, uint>> _hashFunctions;
}
