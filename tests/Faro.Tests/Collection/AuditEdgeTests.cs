using Faro.Filtering;
using Faro.Hybrid;
using Faro.Internal;
using Faro.Payload;
using Faro.Tests.Shared;
using Xunit;

namespace Faro.Tests.Collection;

public sealed class AuditEdgeTests
{
    [Theory]
    [InlineData(float.MaxValue)]
    [InlineData(float.Epsilon)]
    public void CosineAndNormalizationAreInvariantToFiniteMagnitude(float magnitude)
    {
        // SPEC §1: one-axis nonzero vectors have cosine similarity +1 or -1.
        float[] positive = [magnitude, 0];
        Assert.Equal(0f, Distances.Cosine(positive, [1, 0]));
        Assert.Equal(2f, Distances.Cosine(positive, [-1, 0]));
        Span<float> copy = stackalloc float[2];
        Distances.CopyNormalized(positive, copy);
        Assert.Equal(new float[] { 1, 0 }, copy.ToArray());
        Assert.Equal(magnitude, Distances.Norm(positive));
        Assert.Equal(magnitude, Distances.Normalize(positive));
        Assert.Equal(new float[] { 1, 0 }, positive);
    }

    [Fact]
    public void MaximumBitDimensionRoundsUpWithoutOverflow()
    {
        // SPEC §3: 2^31 - 1 sign bits occupy exactly 2^25 words of 64 bits.
        Assert.Equal(1 << 25, BitVectors.WordsFor(int.MaxValue));
        Assert.Throws<ArgumentOutOfRangeException>(() => BitVectors.WordsFor(-1));
    }

    [Fact]
    public void DotRetainsFiniteResultAfterCancellationOfLargeProducts()
    {
        // Over the reals the first two terms cancel exactly. The third contributes 1.
        var a = new float[16];
        var b = new float[16];
        (a[0], a[1], a[2]) = (float.MaxValue, float.MaxValue, 1);
        (b[0], b[1], b[2]) = (2, -2, 1);
        Assert.Equal(1f, Distances.Dot(a, b));
        Assert.Equal(1f, VectorKernels.DotV128(a, b));
        Assert.Equal(1f, VectorKernels.DotV256(a, b));
        Assert.Equal(1f, VectorKernels.DotV512(a, b));
    }

    [Fact]
    public void HybridParametersAvoidUndefinedAndOverflowedScores()
    {
        // Robertson/Zaragoza BM25: N=df=1, tf=2, b=0. At maximum finite k1 the tf
        // factor is 2 to double precision, because 1/k1 and 2/k1 round away when added to 1.
        var index = new Bm25Index(double.MaxValue, 0);
        index.AddOrReplace(1, "vector vector", Tokenizer.Default);
        Assert.Equal(2 * Math.Log(4.0 / 3), index.Score("vector", Tokenizer.Default, 1), 12);
        Assert.Throws<ArgumentOutOfRangeException>(() => new Bm25Index(double.PositiveInfinity));
        Assert.Throws<ArgumentOutOfRangeException>(() => Fusion.Weighted(1, double.PositiveInfinity));
    }

    [Fact]
    public void RrfAcceptsMaximumRankConstant()
    {
        // Cormack et al. (2009), https://cormack.uwaterloo.ca/cormack/cormacksigir09-rrf.pdf
        HybridResult hit = Assert.Single(Fusion.Rrf(int.MaxValue).Fuse([new(3, 0)], [], true, 1));
        Assert.Equal(1f / 2147483648f, hit.Score);
        Assert.Throws<ArgumentOutOfRangeException>(() => Fusion.Rrf(0));
    }

    [Fact]
    public void TokenizerLowercasesSupplementaryLettersWithoutSplittingThem()
    {
        // Unicode capital U+10400 maps to lowercase U+10428. U+1F642 is punctuation for Faro.
        // https://www.unicode.org/charts/nameslist/n_10400.html
        var tokenizer = new Tokenizer(Stopwords.None);
        Assert.Equal(new[] { "a\U00010428", "b" }, tokenizer.Tokenize("A\U00010400\U0001F642B"));
    }

    [Fact]
    public void AdaptiveBeamHonorsConfiguredCapEvenWhenBaseExceedsIt()
    {
        // SPEC §4 and docs/architecture.md: min(MaxEf, ceil(baseEf / selectivity)).
        var planner = new SearchPlanner(0.1, 16);
        Assert.Equal(16, planner.Plan(2, 4, 32).EffectiveEf);
        Assert.Equal(8, planner.Plan(2, 4, 4).EffectiveEf);
    }

    [Fact]
    public void SearchBeamMayExceedTheNumberOfAvailableNodes()
    {
        // SPEC §2: ef bounds candidates retained. With two live nodes, widening beyond two
        // cannot affect the exact one-hot ranking or require more candidate slots.
        var index = new HnswIndex(new HnswOptions { Dimensions = 2, Seed = 42, EfConstruction = int.MaxValue });
        index.Add([1, 0]);
        index.Add([0, 1]);
        Assert.Equal(new[] { 0, 1 }, index.Search([1, 0], 2, efSearch: int.MaxValue).Select(x => x.Id));
        Assert.Equal(1, Assert.Single(index.SearchFiltered([1, 0], 2, id => id == 1, int.MaxValue)).Id);
    }

    [Fact]
    public void Int8ScoresAccumulateBeyondInt32Range()
    {
        // SPEC §3: 40,000 differences of 254 give 40,000 × 254² = 2,580,640,000.
        const int Dimensions = 40_000;
        var quantizer = ScalarQuantizer.Train([new float[Dimensions]], Dimensions, Distance.Euclidean);
        var a = new byte[Dimensions];
        var b = new byte[Dimensions];
        Array.Fill(a, (byte)127);
        Array.Fill(b, unchecked((byte)-127));
        Assert.Equal(2_580_640_000f, quantizer.Distance(a, b));
    }

    [Fact]
    public void Int8CanRepresentTinyTrainingExtrema()
    {
        // SPEC §3: with scale epsilon/127, the two training extrema encode to ±127 and zero to zero.
        var quantizer = ScalarQuantizer.Train([[float.Epsilon], [-float.Epsilon]], 1, Distance.Euclidean);
        byte[] code = new byte[1];
        quantizer.Encode([float.Epsilon], code);
        Assert.Equal((byte)127, code[0]);
        float[] decoded = new float[1];
        quantizer.Decode(code, decoded);
        Assert.Equal(float.Epsilon, decoded[0]);
    }

    [Theory]
    [InlineData("present")]
    [InlineData("absent")]
    public void FilteredSearchValidatesQueryRegardlessOfCandidateSet(string tenant)
    {
        // SPEC §4 uses the same metric and dimensionality for indexed candidate search.
        var docs = new FaroCollection<Doc>(TestFixtures.Schema(), TestFixtures.Serializer(),
            new HnswOptions { Dimensions = 2 })
        { Planner = new SearchPlanner(1, 64) };
        Assert.Equal(0, docs.Add([1, 0], new Doc { Tenant = "present", Text = "vector" }));
        Filter filter = Filter.Eq("tenant", tenant);
        Assert.Throws<ArgumentException>("query", () => docs.Search([1], 1, filter));
        Assert.Throws<ArgumentException>("query", () => docs.Search([float.NaN, 0], 1, filter));
        Assert.Throws<ArgumentException>("query", () => docs.HybridSearch([1], "vector", 1, filter: filter));
        Assert.Equal(tenant == "present" ? [0] : Array.Empty<int>(), docs.Search([1, 0], 1, filter).Select(x => x.Id));
    }

    [Fact]
    public void RejectedPayloadLeavesNoOrphanedVector()
    {
        // A failed selector never supplies the required value, so the insert cannot commit.
        var schema = new PayloadSchema<Doc>().Keyword("tenant", doc => doc.Active
            ? doc.Tenant : throw new InvalidOperationException("inactive fixture"));
        var docs = new FaroCollection<Doc>(schema, TestFixtures.Serializer(), new HnswOptions { Dimensions = 2 });
        Assert.Throws<InvalidOperationException>(() => docs.Add([1, 0], new Doc()));
        Assert.Equal(0, docs.Count);
        Assert.Empty(docs.Search([1, 0], 1));
        Assert.Equal(0, docs.Add([1, 0], new Doc { Active = true, Tenant = "valid" }));
        Assert.Equal(0, Assert.Single(docs.Search([1, 0], 1)).Id);
    }
}
