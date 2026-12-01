using Microsoft.Extensions.Options;
using System.Collections.Concurrent;
using TgJobAdAnalytics.Data.Messages;
using TgJobAdAnalytics.Models.Messages;
using TgJobAdAnalytics.Models.Vectors;
using TgJobAdAnalytics.Services.Vectors;

namespace TgJobAdAnalytics.Services.Messages;

/// <summary>
/// Provides duplicate filtering over advertisement entities using MinHash + LSH either in ephemeral (in-memory) mode
/// or a persistent mode backed by a vector index and store. Falls back to in-memory processing when persistence services
/// are not supplied.
/// </summary>
public sealed class SimilarityCalculator
{
    /// <summary>
    /// Initializes a new instance of the <see cref="SimilarityCalculator"/>.
    /// </summary>
    /// <param name="parallelOptions">Parallel execution configuration for signature generation and comparison.</param>
    /// <param name="vectorizationOptions">Vectorization options (shingle size, MinHash parameters, etc.).</param>
    /// <param name="vectorizer">Optional MinHash vectorizer for persistent mode; when null in-memory mode is used.</param>
    /// <param name="vectorIndex">Optional persistent LSH index for similarity candidate lookup.</param>
    /// <param name="vectorStore">Optional persistent store holding full signatures.</param>
    /// <param name="vectorizationConfig">Optional active vectorization config provider (overrides raw options version).</param>
    public SimilarityCalculator(
        IOptions<ParallelOptions> parallelOptions,
        IOptions<VectorizationOptions> vectorizationOptions,
        MinHashVectorizer? vectorizer = null,
        VectorIndex? vectorIndex = null,
        VectorStore? vectorStore = null,
        OptionVectorizationConfig? vectorizationConfig = null)
    {
        _parallelOptions = parallelOptions.Value;
        _vectorizationOptions = vectorizationOptions.Value;

        _vectorizer = vectorizer;
        _vectorIndex = vectorIndex;
        _vectorStore = vectorStore;
        _vectorizationConfig = vectorizationConfig;
    }


    /// <summary>
    /// Returns a list of distinct advertisements using transient in-memory MinHash + LSH filtering.
    /// </summary>
    /// <param name="ads">Input advertisement entities.</param>
    /// <returns>Distinct subset (order not guaranteed).</returns>
    public List<AdEntity> Distinct(List<AdEntity> ads)
    {
        if (ads.Count == 0)
            return [];

        var (shingles, vocabulary) = GetShinglesAndVocabulary(ads);

        return DistinctInternal(ads, shingles);


        static HashSet<string> GetShingles(string text, int shingleSize)
        {
            if (text.Length < shingleSize)
                return Enumerable.Empty<string>().ToHashSet();

            var shingles = new HashSet<string>();
            for (int i = 0; i <= text.Length - shingleSize; i++)
                shingles.Add(text.Substring(i, shingleSize));

            return shingles;
        }


        (Dictionary<AdEntity, HashSet<string>>, List<string>) GetShinglesAndVocabulary(List<AdEntity> ads)
        {
            var vocabulary = new HashSet<string>();
            var adShingles = new Dictionary<AdEntity, HashSet<string>>();
            foreach (var ad in ads)
            {
                var shingles = GetShingles(ad.Text, _vectorizationOptions.ShingleSize);
                adShingles.Add(ad, shingles);
                vocabulary.UnionWith(shingles);
            }

            return (adShingles, vocabulary.ToList());
        }


        List<AdEntity> DistinctInternal(List<AdEntity> ads, Dictionary<AdEntity, HashSet<string>> shingles)
        {
            var minHashCalculator = new MinHashCalculator(_vectorizationOptions, _vectorizationOptions.VocabularySize);
            var lshCalculator = new LocalitySensitiveHashCalculator(_vectorizationOptions);

            var distinctAds = new ConcurrentBag<AdEntity>();
            Parallel.ForEach(ads, _parallelOptions, ad =>
            {
                var hash = minHashCalculator.GenerateSignature(shingles[ad]);

                var similarMessages = lshCalculator.GetMatches(hash);
                if (similarMessages.Count == 0)
                {
                    lshCalculator.Add(ad.Id, hash);
                    distinctAds.Add(ad);
                }
            });

            return [.. distinctAds];
        }
    }


    /// <summary>
    /// Returns a list of distinct advertisements using persistent vector index + store when available;
    /// otherwise falls back to <see cref="Distinct(List{AdEntity})"/>.
    /// </summary>
    /// <param name="ads">Input advertisement entities.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Distinct subset (order not guaranteed).</returns>
    public async Task<List<AdEntity>> DistinctPersistent(List<AdEntity> ads, CancellationToken ct = default)
    {
        if (_vectorizer is null || _vectorIndex is null || _vectorStore is null)
            return Distinct(ads);

        if (ads.Count == 0)
            return [];

        var version = _vectorizationConfig?.GetActive().Version ?? _vectorizationOptions.CurrentVersion;
        if (ads.All(a => string.IsNullOrEmpty(a.Text)))
            return await DistinctStoredSignatures(ads, version, ct);

        var distinctAds = new ConcurrentBag<AdEntity>();

        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = _parallelOptions.MaxDegreeOfParallelism,
            TaskScheduler = _parallelOptions.TaskScheduler,
            CancellationToken = ct
        };

        await Parallel.ForEachAsync(ads, options, async (ad, token) =>
        {
            var (signature, shingleCount) = _vectorizer.GenerateMinHashSignature(ad.Text);

            var candidates = await _vectorIndex.Query(signature, token);
            bool isDuplicate = false;
            if (candidates.Count > 0)
            {
                foreach (var candidateId in candidates)
                {
                    var candidateVector = await _vectorStore.Get(candidateId, version: version, token);
                    if (candidateVector is null) continue;

                    var candidateSig = SignatureSerializer.FromBytes(candidateVector.Signature);
                    var score = SimilarityService.EstimatedJaccard(signature, candidateSig);
                    if (score >= DuplicateThreshold)
                    {
                        isDuplicate = true;
                        break;
                    }
                }
            }

            if (!isDuplicate)
            {
                await _vectorStore.Upsert(ad.Id, signature, shingleCount, ad.UpdatedAt, token);
                await _vectorIndex.Upsert(ad.Id, signature, ad.UpdatedAt, token);
                distinctAds.Add(ad);
            }
        });

        return [.. distinctAds];
    }


    private async Task<List<AdEntity>> DistinctStoredSignatures(List<AdEntity> ads, int version, CancellationToken cancellationToken)
    {
        var lshCalculator = new LocalitySensitiveHashCalculator(_vectorizationOptions);
        var result = new List<AdEntity>();
        foreach (var page in ads.Chunk(SignaturePageSize))
        {
            cancellationToken.ThrowIfCancellationRequested();
            await FilterSignaturePage(page, version, lshCalculator, result, cancellationToken);
        }

        return result;
    }


    private async Task FilterSignaturePage(AdEntity[] page, int version, LocalitySensitiveHashCalculator lshCalculator,
        List<AdEntity> result, CancellationToken cancellationToken)
    {
        var adIds = page.Select(ad => ad.Id).ToArray();
        var storedVectors = await _vectorStore!.GetBatch(adIds, version, cancellationToken);
        foreach (var ad in page)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!storedVectors.TryGetValue(ad.Id, out var storedVector))
            {
                result.Add(ad);
                continue;
            }

            var signature = SignatureSerializer.FromBytes(storedVector.Signature);
            if (lshCalculator.GetMatches(signature).Count == 0)
            {
                lshCalculator.Add(ad.Id, signature);
                result.Add(ad);
            }
        }
    }


    private const int SignaturePageSize = 900;
    private const double DuplicateThreshold = 0.92;

    private readonly ParallelOptions _parallelOptions;
    private readonly VectorizationOptions _vectorizationOptions;

    private readonly MinHashVectorizer? _vectorizer;
    private readonly VectorIndex? _vectorIndex;
    private readonly VectorStore? _vectorStore;
    private readonly OptionVectorizationConfig? _vectorizationConfig;
}
