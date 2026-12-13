using System;
using System.Collections.Generic;
using Protocol;

// Client snapshot for one completed play, including retries of the same stage.
public sealed class StageSettlementData
{
    // Local sequence within this room, not a server-issued run ID.
    public int RunNumber { get; }
    public int StageNumber { get; }
    public int? StartMoney { get; }
    public int EndMoney { get; }
    // Server-confirmed earnings, independent of wallet spending or the start snapshot.
    public int EarnedMoney { get; }
    public bool IsSuccess { get; }
    public int CompletedDishCount { get; }
    public int? Goal { get; }
    public IReadOnlyList<StageTitleResult> Titles { get; }

    public StageSettlementData(int runNumber, int stageNumber, int? startMoney, int endMoney,
        int earnedMoney, bool isSuccess, int completedDishCount = 0, int? goal = null,
        IReadOnlyList<StageTitleResult> titles = null)
    {
        RunNumber = runNumber;
        StageNumber = stageNumber;
        StartMoney = startMoney;
        EndMoney = endMoney;
        EarnedMoney = earnedMoney;
        IsSuccess = isSuccess;
        CompletedDishCount = completedDishCount;
        Goal = goal;

        Titles = titles == null ? Array.Empty<StageTitleResult>() : new List<StageTitleResult>(titles).AsReadOnly();
    }
}
