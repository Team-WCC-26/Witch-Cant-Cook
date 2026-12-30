using System;
using System.Threading;
using System.Threading.Tasks;

namespace Wcc.P2P
{
    /// <summary>로컬 세이브와 Steam Cloud 파일의 내용이 다를 때의 충돌 해결 정책.</summary>
    public enum SteamCloudConflictPolicy
    {
        /// <summary>UTC 수정 시각이 더 최신인 쪽을 우선한다 (기본값).</summary>
        NewestWins = 0,
        /// <summary>항상 Steam Cloud 파일을 우선하여 로컬에 덮어쓴다.</summary>
        CloudWins = 1,
        /// <summary>항상 로컬 파일을 우선하여 Steam Cloud에 덮어쓴다.</summary>
        LocalWins = 2,
        /// <summary>콜백에 결정을 위임하고, 콜백이 없거나 Defer면 Conflict로 보류한다.</summary>
        Ask = 3,
    }

    /// <summary>충돌 해결 콜백 또는 <see cref="SteamCloudSaveManager.ResolveConflict"/> 선택지.</summary>
    public enum SteamCloudConflictChoice
    {
        Defer = 0,
        UseLocal = 1,
        UseCloud = 2,
        Skip = 3,
    }

    /// <summary>Steam Cloud 작업 결과 상태 코드.</summary>
    public enum SteamCloudSyncStatus
    {
        Success = 0,
        Conflict = 1,
        Unavailable = 2,
        FileNotFound = 3,
        IoError = 4,
        Timeout = 5,
        Canceled = 6,
        MainThreadRequired = 7,
    }

    /// <summary>동기화/전송 작업에서 실제로 수행된 동작.</summary>
    public enum SteamCloudSyncAction
    {
        None = 0,
        Uploaded = 1,
        Downloaded = 2,
        Deleted = 3,
        UpToDate = 4,
        Skipped = 5,
        ConflictPending = 6,
    }

    /// <summary>동기 충돌 해결 콜백.</summary>
    public delegate SteamCloudConflictChoice SteamCloudConflictResolver(SteamCloudFileSnapshot snapshot);

    /// <summary>비동기 충돌 해결 콜백(예: 확인 팝업 UI 대기).</summary>
    public delegate Task<SteamCloudConflictChoice> SteamCloudAsyncConflictResolver(
        SteamCloudFileSnapshot snapshot,
        CancellationToken ct);

    /// <summary>로컬과 Steam Cloud 세이브 파일의 양측 메타데이터 스냅샷.</summary>
    public sealed class SteamCloudFileSnapshot
    {
        public bool LocalExists { get; set; }
        public long LocalSizeBytes { get; set; }
        public DateTimeOffset? LocalTimestampUtc { get; set; }

        /// <summary>Steam Cloud에 활성 파일로 존재하는지 여부(FileExists &amp;&amp; FilePersisted).</summary>
        public bool CloudExists { get; set; }
        public int CloudSizeBytes { get; set; }
        public DateTimeOffset? CloudTimestampUtc { get; set; }

        /// <summary>바이트 비교를 수행한 경우 동일 여부. 미수행 시 null.</summary>
        public bool? IsContentIdentical { get; set; }
    }

    /// <summary>Sync / SyncAsync 호출 시 충돌 해결 정책 및 콜백 옵션.</summary>
    public sealed class SteamCloudSyncOptions
    {
        public SteamCloudConflictPolicy ConflictPolicy { get; set; } = SteamCloudConflictPolicy.NewestWins;
        public SteamCloudConflictResolver ConflictResolver { get; set; }
        public SteamCloudAsyncConflictResolver AsyncConflictResolver { get; set; }
    }

    /// <summary>단일 세이브 파일 Steam Cloud 작업 결과.</summary>
    public sealed class SteamCloudSyncResult
    {
        public bool IsSuccess => Status == SteamCloudSyncStatus.Success;
        public bool IsConflict => Status == SteamCloudSyncStatus.Conflict;

        public SteamCloudSyncStatus Status { get; set; }
        public SteamCloudSyncAction Action { get; set; }
        public string Message { get; set; } = string.Empty;
        public SteamCloudFileSnapshot Snapshot { get; set; }

        internal static SteamCloudSyncResult Ok(
            SteamCloudSyncAction action,
            string message,
            SteamCloudFileSnapshot snapshot = null)
        {
            return new SteamCloudSyncResult
            {
                Status = SteamCloudSyncStatus.Success,
                Action = action,
                Message = message ?? string.Empty,
                Snapshot = snapshot,
            };
        }

        internal static SteamCloudSyncResult Fail(
            SteamCloudSyncStatus status,
            string message,
            SteamCloudSyncAction action = SteamCloudSyncAction.None,
            SteamCloudFileSnapshot snapshot = null)
        {
            return new SteamCloudSyncResult
            {
                Status = status,
                Action = action,
                Message = message ?? string.Empty,
                Snapshot = snapshot,
            };
        }
    }
}
