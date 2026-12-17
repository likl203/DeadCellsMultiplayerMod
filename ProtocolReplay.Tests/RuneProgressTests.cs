using DeadCellsMultiplayerMod.AdvancedCoop;
using Xunit;

namespace DeadCellsMultiplayerMod.ProtocolReplay.Tests;

public class RuneProgressTests
{
    [Fact]
    public void ExistingClientRunesAndHostSnapshotAreNeverReported()
    {
        var progress = new RuneProgress();
        Assert.Null(progress.ObserveLocal(["ExploKey", "TeleportKey"], 16));
        progress.ObserveSnapshot("TeleportKey", added: false);
        progress.ObserveSnapshot("BossRune5", added: true);
        progress.ObserveSnapshot("BossRune5", added: false);
        Assert.False(progress.IsBorrowed("TeleportKey"));
        Assert.True(progress.IsBorrowed("BossRune5"));
        Assert.Null(progress.ObserveLocal(["ExploKey", "TeleportKey", "BossRune5"], 16));
    }

    [Fact]
    public void PersonalJournalPromotesBorrowedRuneEvenAfterReplay()
    {
        var progress = new RuneProgress();
        progress.ObserveSnapshot("LadderKey", added: true);
        Assert.True(progress.HasBorrowed);
        progress.RestoreLocal("LadderKey");
        progress.ObserveSnapshot("LadderKey", added: false);
        Assert.False(progress.HasBorrowed);
        Assert.Null(progress.ObserveLocal(["LadderKey"], 16));
        Assert.Null(progress.ObserveLocal(["LadderKey"], 16));
    }

    [Fact]
    public void OnlyNewPickupsLeaveTheLoadedSaveAndOverflowIsRetried()
    {
        var progress = new RuneProgress();
        Assert.Null(progress.ObserveLocal(["ExploKey", "BossRune1"], 1));
        progress.RestoreLocal("WallJumpKey");
        string[] all = ["ExploKey", "BossRune1", "WallJumpKey", "LadderKey", "TeleportKey"];
        Assert.Equal(["LadderKey"], progress.ObserveLocal(all, 1));
        Assert.Equal(["TeleportKey"], progress.ObserveLocal(all, 1));
        Assert.Null(progress.ObserveLocal(all, 1));
        Assert.False(progress.HasBorrowed);
    }

    [Fact]
    public void CellUnlockedUpgradesAreReportedAsLocalGains()
    {
        var progress = new RuneProgress();
        // Baseline: what the save already owns when the run starts.
        Assert.Null(progress.ObserveLocal(["LadderKey", "Flask1"], 16));
        // A flask bought with cells, a recycling upgrade and a blueprint unlock in the same run.
        string[] after = ["LadderKey", "Flask1", "Flask2", "Recycling2", "ShopRerolls", "BackpackUnlock", "StunMace"];
        Assert.Equal(["Flask2", "Recycling2", "ShopRerolls", "BackpackUnlock", "StunMace"], progress.ObserveLocal(after, 16));
        Assert.Null(progress.ObserveLocal(after, 16));
    }

    [Fact]
    public void BorrowedRunesAreNeverJournaledAsLocalGains()
    {
        var progress = new RuneProgress();
        Assert.Null(progress.ObserveLocal(["Flask1"], 16));
        progress.ObserveSnapshot("BossRune5", added: true);
        progress.ObserveSnapshot("TeleportKey", added: true);
        Assert.Null(progress.ObserveLocal(["Flask1", "BossRune5", "TeleportKey"], 16));
        // Only an explicitly restored/earned item is promoted to local.
        progress.RestoreLocal("BossRune5");
        Assert.False(progress.IsBorrowed("BossRune5"));
        Assert.Null(progress.ObserveLocal(["Flask1", "BossRune5", "TeleportKey"], 16));
    }

    [Fact]
    public void CollectorProgressTracksNewBlueprintsInvestedCellsAndUnlocks()
    {
        var progress = new RuneProgress();
        var baseline = new Dictionary<string, ItemProgressSnapshot>
        {
            ["OldBlueprint"] = new("OldBlueprint", 5, false),
            ["DoneBlueprint"] = new("DoneBlueprint", 10, true)
        };
        Assert.Null(progress.ObserveLocalProgress(baseline, 16));

        var after = new Dictionary<string, ItemProgressSnapshot>
        {
            ["OldBlueprint"] = new("OldBlueprint", 7, false),          // cells invested
            ["DoneBlueprint"] = new("DoneBlueprint", 10, true),        // unchanged
            ["NewBlueprint"] = new("NewBlueprint", 0, false),          // blueprint found
            ["UnlockedBlueprint"] = new("UnlockedBlueprint", 10, true) // completed
        };
        var gains = progress.ObserveLocalProgress(after, 16);
        Assert.NotNull(gains);
        Assert.Contains(gains!, g => g == new ItemProgressSnapshot("OldBlueprint", 7, false));
        Assert.Contains(gains!, g => g == new ItemProgressSnapshot("NewBlueprint", 0, false));
        Assert.Contains(gains!, g => g == new ItemProgressSnapshot("UnlockedBlueprint", 10, true));
        Assert.DoesNotContain(gains!, g => g.ItemId == "DoneBlueprint");
        Assert.Null(progress.ObserveLocalProgress(after, 16));
    }
}
