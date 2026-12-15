using App_API.Models;
using App_API.Utilities;
using Xunit;

namespace App_API.Tests;

public class StagePositionCalculatorTests
{
    private static StageResultEntity Result(string entrantId, int seq, double? time, string type = "stage") => new()
    {
        PartitionKey = "rally1",
        RowKey = $"{entrantId}_{seq:D3}_{type}",
        StageSequence = seq.ToString("D3"),
        TimeSeconds = time,
        Status = time.HasValue ? "Finished" : "DNF"
    };

    private static EventEntryTableEntity Entry(string entrantId, string? rallyClass) => new()
    {
        PartitionKey = "rally1",
        RowKey = entrantId,
        Class = rallyClass
    };

    private static Dictionary<string, EventEntryTableEntity> Entries(params (string id, string? cls)[] list)
        => list.ToDictionary(e => e.id, e => Entry(e.id, e.cls));

    [Fact]
    public void Ranks_fastest_first_and_orders_by_time()
    {
        var entries = Entries(("b", "N4"), ("a", "N4"));
        var results = new List<StageResultEntity>
        {
            Result("a", 1, 120.5), Result("b", 1, 100.0)
        };

        var ranked = StagePositionCalculator.Rank(results, entries);

        Assert.Equal("b", ranked[0].EntrantId);
        Assert.Equal(1, ranked[0].OverallPosition);
        Assert.Equal("a", ranked[1].EntrantId);
        Assert.Equal(2, ranked[1].OverallPosition);
    }

    [Fact]
    public void Tied_times_share_position_dense_ranking()
    {
        var entries = Entries(("a", "N4"), ("b", "N4"), ("c", "N4"));
        var results = new List<StageResultEntity>
        {
            Result("c", 2, 100.0), Result("a", 2, 100.0), Result("b", 2, 90.0)
        };

        var ranked = StagePositionCalculator.Rank(results, entries);

        Assert.Equal(1, ranked[0].OverallPosition); // b 90.0
        Assert.Equal(2, ranked[1].OverallPosition); // tie
        Assert.Equal(2, ranked[2].OverallPosition); // tie
    }

    [Fact]
    public void Untimed_rows_rank_after_all_timed_rows()
    {
        var entries = Entries(("a", "N4"), ("b", "N4"), ("c", "N4"));
        var results = new List<StageResultEntity>
        {
            Result("c", 1, 110.0), Result("b", 1, 100.0), Result("a", 1, null)
        };

        var ranked = StagePositionCalculator.Rank(results, entries);

        Assert.Equal(1, ranked[0].OverallPosition); // b
        Assert.Equal(2, ranked[1].OverallPosition); // c
        Assert.Equal(3, ranked[2].OverallPosition); // a untimed, after timed
        var untimed = ranked.Single(r => r.EntrantId == "a");
        Assert.Null(untimed.Result.TimeSeconds);
    }

    [Fact]
    public void Class_positions_computed_within_class_only()
    {
        var entries = Entries(("a", "N4"), ("b", "N4"), ("c", "Historic"));
        var results = new List<StageResultEntity>
        {
            Result("a", 1, 105.0), Result("b", 1, 101.0), Result("c", 1, 200.0)
        };

        var ranked = StagePositionCalculator.Rank(results, entries);
        var byId = ranked.ToDictionary(r => r.EntrantId);

        Assert.Equal(2, byId["a"].OverallPosition); // b 101.0 is fastest overall
        Assert.Equal(2, byId["a"].ClassPosition); // second in N4 behind b
        Assert.Equal(1, byId["b"].ClassPosition); // first in N4
        Assert.Equal(1, byId["c"].ClassPosition); // only Historic entry
    }

    [Fact]
    public void Class_ties_broken_by_rowkey_order()
    {
        var entries = Entries(("a", "N4"), ("b", "N4"));
        var results = new List<StageResultEntity>
        {
            Result("a", 1, 100.0), Result("b", 1, 100.0)
        };

        var ranked = StagePositionCalculator.Rank(results, entries);
        var byId = ranked.ToDictionary(r => r.EntrantId);

        Assert.Equal(1, byId["a"].OverallPosition);
        Assert.Equal(1, byId["a"].ClassPosition); // RowKey "a_001_stage" < "b_001_stage"
        Assert.Equal(1, byId["b"].OverallPosition);
        Assert.Equal(2, byId["b"].ClassPosition);
    }

    [Fact]
    public void Entrants_without_entry_are_excluded()
    {
        var entries = Entries(("a", "N4"));
        var results = new List<StageResultEntity>
        {
            Result("a", 1, 100.0), Result("zz", 1, 50.0)
        };

        var ranked = StagePositionCalculator.Rank(results, entries);

        Assert.Single(ranked);
        Assert.Equal("a", ranked[0].EntrantId);
        Assert.Equal(1, ranked[0].OverallPosition);
    }

    [Fact]
    public void Null_class_yields_null_class_position()
    {
        var entries = Entries(("a", null));
        var results = new List<StageResultEntity> { Result("a", 1, 100.0) };

        var ranked = StagePositionCalculator.Rank(results, entries);

        Assert.Null(ranked[0].ClassPosition);
        Assert.Equal(1, ranked[0].OverallPosition);
    }
}
