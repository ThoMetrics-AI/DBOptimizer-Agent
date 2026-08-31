using System.IO.Hashing;
using DbOptimizer.Agent.Crawling;

namespace DbOptimizer.Agent.Tests;

public class ExecutionValidationTests
{
    private static readonly IReadOnlyList<(string Name, string TypeName)> IntSchema =
        [("Id", "int"), ("Value", "int")];

    /// <summary>
    /// Two result sets with the same rows in a different order.
    /// Must be reported as UnstableRowOrder, NOT as a correctness failure.
    /// </summary>
    [Fact]
    public void SameRows_DifferentOrder_ReportsUnstableRowOrder()
    {
        // Rows: (1, 100), (2, 200) — same content, different positional order.
        var original = MakeMetrics(
            positionalHash: HashRows([(1, 100), (2, 200)]),
            orderIndependentHash: SortedHash([(1, 100), (2, 200)]),
            rows: 2);

        var optimized = MakeMetrics(
            positionalHash: HashRows([(2, 200), (1, 100)]),
            orderIndependentHash: SortedHash([(2, 200), (1, 100)]),
            rows: 2);

        Assert.NotEqual(original.ResultHash, optimized.ResultHash); // positional differs
        Assert.Equal(original.OrderIndependentHash, optimized.OrderIndependentHash); // multiset matches

        var result = ExecutionValidation.Compare(original, optimized, isDeterministic: true);

        Assert.False(result.ChecksumMatch);
        Assert.True(result.ValidationSkipped);
        Assert.Equal("UnstableRowOrder", result.SkipReason);
    }

    /// <summary>
    /// Two result sets with the same row count and schema but DIFFERENT values.
    /// Must NOT be skipped as UnstableRowOrder — this is a genuine correctness failure.
    /// </summary>
    [Fact]
    public void SameCount_DifferentValues_NotSkippedAsUnstableRowOrder()
    {
        // Original: (1, 100), (2, 200). Optimized: (1, 100), (2, 999) — one value differs.
        var original = MakeMetrics(
            positionalHash: HashRows([(1, 100), (2, 200)]),
            orderIndependentHash: SortedHash([(1, 100), (2, 200)]),
            rows: 2);

        var optimized = MakeMetrics(
            positionalHash: HashRows([(1, 100), (2, 999)]),
            orderIndependentHash: SortedHash([(1, 100), (2, 999)]),
            rows: 2);

        Assert.NotEqual(original.ResultHash, optimized.ResultHash);
        Assert.NotEqual(original.OrderIndependentHash, optimized.OrderIndependentHash);

        var result = ExecutionValidation.Compare(original, optimized, isDeterministic: true);

        Assert.False(result.ChecksumMatch);
        Assert.Null(result.ValidationSkipped); // NOT skipped
        Assert.Null(result.SkipReason);        // No skip reason — genuine mismatch
    }

    /// <summary>
    /// When order-independent hash is unavailable (row cap exceeded), report RowHashCapExceeded
    /// rather than a false mismatch or a false UnstableRowOrder.
    /// </summary>
    [Fact]
    public void RowHashCapExceeded_ReportsDistinctReason()
    {
        var original = MakeMetrics(positionalHash: 111, orderIndependentHash: null, rows: 2,
            rowHashCapExceeded: true);
        var optimized = MakeMetrics(positionalHash: 222, orderIndependentHash: null, rows: 2,
            rowHashCapExceeded: true);

        var result = ExecutionValidation.Compare(original, optimized, isDeterministic: true);

        Assert.False(result.ChecksumMatch);
        Assert.True(result.ValidationSkipped);
        Assert.Equal("RowHashCapExceeded", result.SkipReason);
    }

    /// <summary>
    /// Identical result sets — checksums match, no skip needed.
    /// </summary>
    [Fact]
    public void IdenticalResults_ChecksumMatches()
    {
        var hash = HashRows([(1, 100), (2, 200)]);
        var oiHash = SortedHash([(1, 100), (2, 200)]);
        var metrics = MakeMetrics(positionalHash: hash, orderIndependentHash: oiHash, rows: 2);

        var result = ExecutionValidation.Compare(metrics, metrics, isDeterministic: true);

        Assert.True(result.ChecksumMatch);
        Assert.Null(result.ValidationSkipped);
    }

    // ── Helpers ──────────────────────────────────────────────────────────

    private static CapturedMetrics MakeMetrics(
        ulong? positionalHash,
        ulong? orderIndependentHash,
        int rows,
        bool rowHashCapExceeded = false)
    {
        return new CapturedMetrics(
            ExecutionMs: 10,
            LogicalReads: 100,
            CpuTimeMs: 5,
            RowsReturned: rows,
            ExecutionPlanXml: null,
            MissingIndexSuggestions: [],
            ColumnSchema: IntSchema,
            ResultHash: positionalHash,
            OrderIndependentHash: orderIndependentHash,
            ChecksumExcludedImpreciseColumns: false,
            ChecksumThresholdExceeded: false,
            RowHashCapExceeded: rowHashCapExceeded,
            FloatColumnSample: null);
    }

    private static ulong HashRows(params (int Id, int Value)[] rows)
    {
        var hasher = new XxHash64();
        foreach (var (id, val) in rows)
        {
            hasher.Append(BitConverter.GetBytes(id));
            hasher.Append(BitConverter.GetBytes(val));
            hasher.Append([0xFE, 0x02]); // row separator
        }
        return hasher.GetCurrentHashAsUInt64();
    }

    private static ulong SortedHash(params (int Id, int Value)[] rows)
    {
        var perRow = rows.Select(r =>
        {
            var h = new XxHash64();
            h.Append(BitConverter.GetBytes(r.Id));
            h.Append(BitConverter.GetBytes(r.Value));
            return h.GetCurrentHashAsUInt64();
        }).OrderBy(x => x).ToList();

        var sorted = new XxHash64();
        foreach (var rh in perRow)
            sorted.Append(BitConverter.GetBytes(rh));
        return sorted.GetCurrentHashAsUInt64();
    }
}
